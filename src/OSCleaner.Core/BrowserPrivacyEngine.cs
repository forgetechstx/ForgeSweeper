using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace OSCleaner.Core;

/// <summary>
/// Previews closed-browser databases and edits selected categories in atomic SQLite
/// transactions. It never deletes database/WAL files or opens password stores.
/// Plans are bound to this instance and to the exact database contents previewed.
/// </summary>
public sealed class BrowserPrivacyEngine
{
    private const long MaximumDatabaseBytes = 512L * 1024 * 1024;
    private readonly ConditionalWeakTable<BrowserPrivacyScan, Preview> _previews = new();
    private static readonly Lazy<string> RuntimeVersion = new(InitializeSqlite);

    public static string SqliteVersion => RuntimeVersion.Value;

    public BrowserPrivacyScan Scan(IReadOnlyList<BrowserPrivacyRequest> requests,
        IReadOnlyList<string> excludedPaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(excludedPaths);
        _ = SqliteVersion;
        var exclusions = excludedPaths.Select(PathSafety.Normalize).ToArray();
        var frozenRequests = requests.Select(r => new BrowserPrivacyRequest(Freeze(r.Profile), r.Kind, CookieKeepList.Normalize(r.KeepDomains))).ToArray();
        foreach (var group in frozenRequests.Where(r => r.Kind == BrowserDataKind.Cookies)
                     .GroupBy(r => BrowserProfileCatalog.GetDatabasePath(r.Profile, r.Kind), PathSafety.Comparer))
            if (group.Any(r => !new HashSet<string>(group.First().KeepDomains!, StringComparer.Ordinal).SetEquals(r.KeepDomains!)))
                throw new ArgumentException("Conflicting keep lists target the same cookie database. Select each profile once and preview again.");
        var started = DateTime.UtcNow;
        var candidates = new List<BrowserPrivacyCandidate>();
        var notices = new List<BrowserPrivacyNotice>();
        var stored = new Dictionary<string, PlannedDatabase>(StringComparer.Ordinal);
        var seen = new HashSet<string>(PathSafety.Comparer);
        foreach (var request in frozenRequests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var guard = BrowserDatabaseGuard.Acquire(request.Profile, request.Kind, exclusions, forWrite: false);
                if (!seen.Add(guard.DatabasePath)) continue;
                var before = Fingerprint(guard.DatabasePath, cancellationToken);
                SqlInspection inspection;
                using (var connection = Open(guard.DatabasePath, readOnly: true))
                using (var interrupt = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle)))
                using (var transaction = connection.BeginTransaction(deferred: true))
                {
                    CheckIntegrity(connection, transaction);
                    inspection = BrowserPrivacySql.Inspect(connection, request.Kind, request.Profile.Family, transaction, request.KeepDomains);
                    cancellationToken.ThrowIfCancellationRequested();
                    transaction.Commit();
                }
                guard.AssertSafeFiles();
                guard.AssertBrowserClosed();
                var after = Fingerprint(guard.DatabasePath, cancellationToken);
                if (before != after) throw new InvalidOperationException("The browser database changed during preview. Close the browser and scan again.");
                var candidate = new BrowserPrivacyCandidate(Guid.NewGuid().ToString("N"), Freeze(request.Profile),
                    request.Kind, guard.DatabasePath, inspection.Records, inspection.SchemaVersion, inspection.KeptRecords, Array.AsReadOnly(request.KeepDomains!.ToArray()));
                candidates.Add(candidate);
                stored.Add(candidate.Id, new(candidate with { Profile = Freeze(candidate.Profile) }, after, inspection.SchemaFingerprint));
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                notices.Add(new(request.Profile.BrowserName, request.Profile.ProfileName, request.Kind.ToString(), FriendlyError(ex)));
            }
        }
        var result = new BrowserPrivacyScan(candidates.ToArray(), notices.ToArray(), started, DateTime.UtcNow);
        _previews.Add(result, new(stored, exclusions));
        return result;
    }

    public BrowserPrivacyResult Clean(BrowserPrivacyScan scan, IReadOnlyCollection<string> selectedCandidateIds,
        IReadOnlyList<string> excludedPaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(selectedCandidateIds);
        ArgumentNullException.ThrowIfNull(excludedPaths);
        _ = SqliteVersion;
        if (!_previews.TryGetValue(scan, out var preview))
            throw new InvalidOperationException("This browser preview is no longer valid. Scan again before cleaning.");
        var selected = selectedCandidateIds.ToHashSet(StringComparer.Ordinal);
        if (selected.Any(id => !preview.Databases.ContainsKey(id)))
            throw new InvalidOperationException("The selection does not match the browser preview. Scan again.");
        var exclusions = preview.Exclusions.Concat(excludedPaths.Select(PathSafety.Normalize)).Distinct(PathSafety.Comparer).ToArray();
        // Only one caller may consume a plan, even if multiple callers validated it.
        if (!_previews.Remove(scan))
            throw new InvalidOperationException("This browser preview was already used. Scan again before cleaning.");
        var started = DateTime.UtcNow;
        var items = new List<BrowserPrivacyItemResult>();
        var cancelled = false;
        var selectedPlans = preview.Databases.Values.Where(p => selected.Contains(p.Candidate.Id)).ToArray();
        for (var index = 0; index < selectedPlans.Length; index++)
        {
            var planned = selectedPlans[index];
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                AddNotAttempted(items, selectedPlans, index);
                break;
            }
            var candidate = planned.Candidate;
            try
            {
                using var guard = BrowserDatabaseGuard.Acquire(candidate.Profile, candidate.Kind, exclusions, forWrite: true);
                if (!PathSafety.Comparer.Equals(guard.DatabasePath, candidate.DatabasePath) ||
                    Fingerprint(guard.DatabasePath, cancellationToken) != planned.Fingerprint)
                    throw new InvalidOperationException("The database changed after preview. No data was cleaned; scan again.");
                using var connection = Open(guard.DatabasePath, readOnly: false);
                using var interrupt = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
                Execute(connection, null, "PRAGMA locking_mode=EXCLUSIVE;");
                Execute(connection, null, "PRAGMA secure_delete=ON;");
                using var transaction = connection.BeginTransaction(deferred: false);
                // Revalidate after SQLite has reserved its writer lock. Sidecar lifecycle
                // remains entirely managed by SQLite; no journal is manually removed.
                guard.AssertSafeFiles();
                guard.AssertBrowserClosed();
                if (Fingerprint(guard.DatabasePath, cancellationToken) != planned.Fingerprint)
                    throw new InvalidOperationException("The database changed while it was being locked. Scan again.");
                CheckIntegrity(connection, transaction);
                var inspection = BrowserPrivacySql.Inspect(connection, candidate.Kind, candidate.Profile.Family, transaction, candidate.KeepDomains);
                if (inspection.SchemaFingerprint != planned.SchemaFingerprint || inspection.Records != candidate.Records)
                    throw new InvalidOperationException("The browser data or schema changed. Scan again.");
                var removed = BrowserPrivacySql.Clean(connection, transaction, candidate.Kind, candidate.Profile.Family, cancellationToken, candidate.KeepDomains);
                CheckIntegrity(connection, transaction);
                var remaining = BrowserPrivacySql.Inspect(connection, candidate.Kind, candidate.Profile.Family, transaction, candidate.KeepDomains);
                if (remaining.Records != 0) throw new InvalidOperationException("The requested records were not completely removed. Changes were rolled back.");
                cancellationToken.ThrowIfCancellationRequested();
                guard.AssertSafeFiles();
                guard.AssertBrowserClosed();
                // Build the report item before committing, so a failure after the
                // commit cannot be reported as "Skipped".
                var detail = candidate.Kind == BrowserDataKind.Cookies
                    ? "Unprotected cookie records removed; kept-site cookies preserved. Saved passwords were not opened or changed."
                    : candidate.Profile.Family == BrowserFamily.Firefox
                        ? "History removed, including unbookmarked download-list entries. Bookmarks, passwords and downloaded files were preserved."
                        : "History visits and supported history metadata removed. Bookmarks, passwords, download records and downloaded files were preserved.";
                var item = new BrowserPrivacyItemResult(candidate.Profile.BrowserName, candidate.Profile.ProfileName,
                    candidate.Kind.ToString(), removed, "Cleaned", detail);
                transaction.Commit();
                items.Add(item);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                items.Add(new(candidate.Profile.BrowserName, candidate.Profile.ProfileName, candidate.Kind.ToString(), 0,
                    "Cancelled", "The active database transaction was rolled back. Previously completed categories remain cleaned."));
                AddNotAttempted(items, selectedPlans, index + 1);
                break;
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    items.Add(new(candidate.Profile.BrowserName, candidate.Profile.ProfileName, candidate.Kind.ToString(), 0,
                        "Cancelled", "The active database transaction was rolled back. Previously completed categories remain cleaned."));
                    AddNotAttempted(items, selectedPlans, index + 1);
                    break;
                }
                items.Add(new(candidate.Profile.BrowserName, candidate.Profile.ProfileName, candidate.Kind.ToString(), 0, "Skipped", FriendlyError(ex)));
            }
        }
        return new(items.ToArray(), started, DateTime.UtcNow, cancelled);
    }

    private static void AddNotAttempted(List<BrowserPrivacyItemResult> items, PlannedDatabase[] plans, int start)
    {
        for (var index = start; index < plans.Length; index++)
        {
            var candidate = plans[index].Candidate;
            items.Add(new(candidate.Profile.BrowserName, candidate.Profile.ProfileName, candidate.Kind.ToString(), 0,
                "Cancelled", "Not attempted; the cleanup was cancelled before this database was opened."));
        }
    }

    private static SqliteConnection Open(string databasePath, bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 2,
            ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            connection.EnableExtensions(false);
            Execute(connection, null, "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;");
            if (readOnly) Execute(connection, null, "PRAGMA query_only=ON;");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void CheckIntegrity(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA quick_check;";
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read())
                throw new InvalidOperationException("SQLite reported a damaged database. It was left unchanged.");
        }
        command.CommandText = "PRAGMA foreign_key_check;";
        using var foreignKeys = command.ExecuteReader();
        if (foreignKeys.Read()) throw new InvalidOperationException("Database references failed validation. The browser data was left unchanged.");
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Fingerprint(string database, CancellationToken token)
    {
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        foreach (var path in new[] { database, database + "-wal" })
        {
            token.ThrowIfCancellationRequested();
            // Empty and absent WALs contain no committed pages and are equivalent.
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                if (path == database) throw new InvalidOperationException("The browser database is empty or missing.");
                combined.AppendData(Encoding.UTF8.GetBytes("empty-wal"));
                continue;
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            total += file.Length;
            if (total > MaximumDatabaseBytes)
                throw new InvalidOperationException("This database exceeds the 512 MB safety limit. Use the browser's own privacy controls.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = file.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
            combined.AppendData(hash.GetHashAndReset());
            combined.AppendData(BitConverter.GetBytes(file.Length));
            // Include creation identity so replacement with an otherwise identical
            // file does not silently re-use a previous cleanup authorization.
            combined.AppendData(BitConverter.GetBytes(File.GetCreationTimeUtc(path).Ticks));
        }
        return Convert.ToHexString(combined.GetHashAndReset());
    }

    private static BrowserProfile Freeze(BrowserProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(profile.ProcessNames);
        return profile with { RootPath = PathSafety.Normalize(profile.RootPath), ProcessNames = profile.ProcessNames.ToArray() };
    }

    private static string InitializeSqlite()
    {
        SQLitePCL.Batteries_V2.Init();
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        var version = connection.ServerVersion;
        if (!Version.TryParse(version, out var parsed) || parsed < new Version(3, 51, 3))
            throw new PlatformNotSupportedException("The bundled SQLite runtime is too old for safe WAL handling. Rebuild with SQLite 3.51.3 or newer.");
        return version;
    }

    private static bool IsExpectedFailure(Exception ex) => ex is SqliteException or IOException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception;

    private static string FriendlyError(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No database was found for this category.",
        UnauthorizedAccessException => "Access denied. Browser data was left unchanged.",
        SqliteException { SqliteErrorCode: 5 or 6 } => "The database is locked or in use. Close the browser and scan again.",
        SqliteException => "SQLite could not safely read or update this database. Any pending changes were rolled back: " + ex.Message,
        _ => ex.Message
    };

    private sealed record PlannedDatabase(BrowserPrivacyCandidate Candidate, string Fingerprint, string SchemaFingerprint);
    private sealed record Preview(IReadOnlyDictionary<string, PlannedDatabase> Databases, string[] Exclusions);
}
