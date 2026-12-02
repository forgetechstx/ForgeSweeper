using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using OSCleaner.Core;

if (!OperatingSystem.IsWindows()) { Console.WriteLine("SKIP browser-privacy guards require Windows."); return 0; }
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/browser-privacy-tests"));
if (args.Length == 3 && args[0] == "--wal-writer")
{
    if (!PathSafety.IsWithin(args[1], root) || !PathSafety.IsWithin(args[2], root)) throw new InvalidOperationException("WAL fixture paths must remain in the workspace test directory.");
    using var writer = BrowserFixture.Open(args[1]);
    BrowserFixture.Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; INSERT INTO moz_cookies(id,originAttributes,name,value,host,path,expiry) VALUES(3,'','wal-only','private','.wal.invalid','/',999999999);");
    File.WriteAllText(args[2], "committed");
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return 0;
}
var suite = Path.Combine(root, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(suite);
var tests = 0; var assertions = 0; var failures = 0;

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    assertions++;
}
void Test(string name, Action<string> run)
{
    tests++;
    var folder = Path.Combine(suite, name.Replace(' ', '-'));
    Directory.CreateDirectory(folder);
    try { run(folder); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error); }
}
BrowserPrivacyCandidate Candidate(BrowserPrivacyScan scan)
{
    Assert(scan.Candidates.Count == 1, "Expected one candidate: " + string.Join(" | ", scan.Notices.Select(n => n.Message)));
    return scan.Candidates[0];
}
BrowserPrivacyScan Scan(BrowserPrivacyEngine engine, BrowserFixture fixture) => engine.Scan([fixture.Request], []);
BrowserPrivacyResult Clean(BrowserPrivacyEngine engine, BrowserPrivacyScan scan) => engine.Clean(scan, scan.Candidates.Select(c => c.Id).ToArray(), []);
void UnchangedFiles(Dictionary<string, string> expected)
{
    foreach (var item in expected) Assert(File.Exists(item.Key) && BrowserFixture.HashFile(item.Key) == item.Value, "Protected file changed: " + Path.GetFileName(item.Key));
}
void Integrity(BrowserFixture fixture)
{
    using var connection = fixture.Open();
    Assert(BrowserFixture.QuerySnapshot(connection, "PRAGMA quick_check") == "[[\"ok\"]]", "Database integrity check failed");
    Assert(BrowserFixture.Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check") == 0, "Foreign key consistency changed");
}

foreach (var family in Enum.GetValues<BrowserFamily>())
foreach (var kind in Enum.GetValues<BrowserDataKind>())
{
    Test($"{family} {kind} preview is read only", folder =>
    {
        var fixture = new BrowserFixture(folder, family, kind);
        var hashes = fixture.FileHashes();
        var engine = new BrowserPrivacyEngine();
        var candidate = Candidate(Scan(engine, fixture));
        Assert(candidate.Records == fixture.InitialRecords, "Wrong preview record count");
        Assert(candidate.DatabasePath == fixture.DatabasePath, "Wrong preview database");
        UnchangedFiles(hashes);
        Assert(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length == hashes.Count, "Preview created a sidecar or backup");
    });
}

Test("Chromium cookies clears rows preserves settings passwords bookmarks", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var protectedFiles = fixture.ProtectedFileHashes();
    string meta; using (var before = fixture.Open()) meta = BrowserFixture.QuerySnapshot(before, "SELECT * FROM meta ORDER BY key");
    var engine = new BrowserPrivacyEngine(); var result = Clean(engine, Scan(engine, fixture));
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 2, "Cookie cleanup did not report two removed rows");
    Assert(fixture.Count() == 0, "Cookies remain after cleanup");
    using var connection = fixture.Open();
    Assert(BrowserFixture.QuerySnapshot(connection, "SELECT * FROM meta ORDER BY key") == meta, "Cookie browser metadata changed");
    UnchangedFiles(protectedFiles); Integrity(fixture);
});

Test("Chromium history preserves downloads passwords bookmarks", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.History);
    var protectedFiles = fixture.ProtectedFileHashes();
    string[] protectedQueries = ["SELECT * FROM meta ORDER BY key", "SELECT * FROM downloads ORDER BY id", "SELECT * FROM downloads_url_chains ORDER BY id", "SELECT * FROM downloads_slices ORDER BY download_id"];
    string[] protectedBefore; using (var connection = fixture.Open()) protectedBefore = protectedQueries.Select(q => BrowserFixture.QuerySnapshot(connection, q)).ToArray();
    var engine = new BrowserPrivacyEngine(); var result = Clean(engine, Scan(engine, fixture));
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 2, "History cleanup record accounting failed");
    using var after = fixture.Open();
    foreach (var table in new[] { "urls", "visits", "visit_source", "keyword_search_terms", "segments", "segment_usage", "content_annotations", "context_annotations", "clusters", "clusters_and_visits", "cluster_keywords", "cluster_visit_duplicates", "visited_links", "history_sync_metadata", "typed_url_sync_metadata" })
        Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM " + table) == 0, "History data remains in " + table);
    for (var i = 0; i < protectedQueries.Length; ++i) Assert(BrowserFixture.QuerySnapshot(after, protectedQueries[i]) == protectedBefore[i], "Download or metadata rows changed");
    UnchangedFiles(protectedFiles); Integrity(fixture);
});

Test("Firefox cookies clears every container preserves login files", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var protectedFiles = fixture.ProtectedFileHashes();
    var engine = new BrowserPrivacyEngine(); var result = Clean(engine, Scan(engine, fixture));
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 2 && fixture.Count() == 0, "Firefox cookies were not cleared");
    using var after = fixture.Open(); Assert(BrowserFixture.Scalar(after, "PRAGMA user_version") == 17, "Cookie schema version changed");
    UnchangedFiles(protectedFiles); Integrity(fixture);
});

Test("Firefox history preserves bookmark keyword and annotation relationships", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.History);
    var protectedFiles = fixture.ProtectedFileHashes();
    string[] protectedQueries = ["SELECT * FROM moz_bookmarks ORDER BY id", "SELECT * FROM moz_keywords ORDER BY id", "SELECT * FROM moz_items_annos ORDER BY id", "SELECT * FROM moz_anno_attributes ORDER BY id", "SELECT * FROM moz_bookmarks_deleted ORDER BY guid", "SELECT * FROM moz_previews_tombstones ORDER BY hash", "SELECT id,url,title,hidden,guid,foreign_count,origin_id,description FROM moz_places WHERE id IN (1,3,4) ORDER BY id", "SELECT * FROM moz_annos WHERE place_id=1 ORDER BY id", "SELECT * FROM moz_places_extra WHERE place_id=1", "SELECT * FROM moz_meta WHERE key='bookmark_setting'"];
    string[] protectedBefore; using (var connection = fixture.Open()) protectedBefore = protectedQueries.Select(q => BrowserFixture.QuerySnapshot(connection, q)).ToArray();
    var engine = new BrowserPrivacyEngine(); var result = Clean(engine, Scan(engine, fixture));
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 4, "Firefox history record accounting failed");
    using var after = fixture.Open();
    foreach (var table in new[] { "moz_historyvisits", "moz_historyvisits_extra", "moz_inputhistory", "moz_places_metadata", "moz_places_metadata_search_queries", "moz_newtab_story_click", "moz_newtab_story_impression", "moz_newtab_shortcuts_interaction" })
        Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM " + table) == 0, "Firefox history remains in " + table);
    Assert(BrowserFixture.QuerySnapshot(after, "SELECT id FROM moz_places ORDER BY id") == "[[1],[3],[4]]", "Bookmark/keyword/foreign-referenced pages not retained correctly");
    Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM moz_places WHERE visit_count != 0 OR typed != 0 OR last_visit_date IS NOT NULL OR frecency != -1 OR recalc_frecency != 1 OR alt_frecency IS NOT NULL OR recalc_alt_frecency != 1") == 0, "Retained place history metrics not reset");
    Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM moz_annos WHERE place_id=2") == 0, "Orphan history annotation remains");
    Assert(BrowserFixture.QuerySnapshot(after, "SELECT id FROM moz_origins ORDER BY id") == "[[1],[3],[4]]", "Origin relationships not pruned correctly");
    for (var i = 0; i < protectedQueries.Length; ++i) Assert(BrowserFixture.QuerySnapshot(after, protectedQueries[i]) == protectedBefore[i], "Protected Firefox relationship changed: " + protectedQueries[i]);
    UnchangedFiles(protectedFiles); Integrity(fixture);
});

Test("WAL records included in preview and transactional cleanup", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var ready = Path.Combine(folder, "writer.ready");
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
    start.ArgumentList.Add("--wal-writer"); start.ArgumentList.Add(fixture.DatabasePath); start.ArgumentList.Add(ready);
    using (var child = Process.Start(start)!)
    {
        try
        {
            var wait = Stopwatch.StartNew();
            while (!File.Exists(ready) && !child.HasExited && wait.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
            Assert(File.Exists(ready) && !child.HasExited, "WAL fixture writer did not commit");
        }
        finally { if (!child.HasExited) child.Kill(); child.WaitForExit(5000); }
    }
    Assert(File.Exists(fixture.DatabasePath + "-wal"), "Fixture did not create WAL content");
    var beforeMain = fixture.DatabaseHash(); var beforeWal = BrowserFixture.HashFile(fixture.DatabasePath + "-wal");
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture);
    Assert(Candidate(scan).Records == 3, "Preview ignored committed WAL records");
    Assert(fixture.DatabaseHash() == beforeMain && BrowserFixture.HashFile(fixture.DatabasePath + "-wal") == beforeWal, "Preview changed committed WAL/main content");
    var result = Clean(engine, scan);
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 3, "WAL cleanup did not commit");
    Assert(fixture.Count() == 0, "WAL-backed rows remain");
});

Test("forged scan cannot authorize cleanup", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var real = Scan(engine, fixture); Candidate(real);
    var forged = new BrowserPrivacyScan(real.Candidates, real.Notices, real.StartedUtc, real.CompletedUtc);
    var before = fixture.DatabaseHash();
    try { Assert(Clean(engine, forged).CleanedDatabases == 0, "Forged scan authorized a write"); }
    catch (InvalidOperationException) { assertions++; }
    Assert(fixture.DatabaseHash() == before && fixture.Count() == 2, "Forged scan changed database");
});

Test("mutated preview cannot redirect private authorized snapshot", folder =>
{
    var approved = new BrowserFixture(Path.Combine(folder, "approved"), BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var other = new BrowserFixture(Path.Combine(folder, "other"), BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, approved); var candidate = Candidate(scan);
    var otherHash = other.DatabaseHash();
    if (scan.Candidates is IList<BrowserPrivacyCandidate> list && !list.IsReadOnly)
        list[0] = candidate with { Profile = other.Profile, DatabasePath = other.DatabasePath, Records = 1000 };
    else if (scan.Candidates is BrowserPrivacyCandidate[] array)
        array[0] = candidate with { Profile = other.Profile, DatabasePath = other.DatabasePath, Records = 1000 };
    var result = engine.Clean(scan, [candidate.Id], []);
    Assert(other.DatabaseHash() == otherHash && other.Count() == 2, "Mutated preview redirected cleanup to another profile");
    Assert(result.RemovedRecords <= 2, "Mutable preview forged record accounting");
});

Test("only selected database is cleaned", folder =>
{
    var first = new BrowserFixture(Path.Combine(folder, "first"), BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var second = new BrowserFixture(Path.Combine(folder, "second"), BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = engine.Scan([first.Request, second.Request], []);
    Assert(scan.Candidates.Count == 2, "Expected both fixture previews");
    var selected = scan.Candidates.Single(c => c.Profile.Id == first.Profile.Id); var otherHash = second.DatabaseHash();
    try { engine.Clean(scan, [selected.Id, "unknown-id"], []); throw new Exception("Unknown candidate ID was accepted"); }
    catch (InvalidOperationException) { assertions++; }
    Assert(first.Count() == 2 && second.DatabaseHash() == otherHash, "Invalid selection partially changed data");
    var result = engine.Clean(scan, [selected.Id], []);
    Assert(result.CleanedDatabases == 1 && first.Count() == 0, "Selected database not cleaned");
    Assert(second.DatabaseHash() == otherHash && second.Count() == 2, "Unselected database changed");
});

Test("exclusions protect database and sidecars at preview and cleanup", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine();
    Assert(engine.Scan([fixture.Request], [folder]).Candidates.Count == 0, "Excluded profile entered preview");
    Assert(engine.Scan([fixture.Request], [fixture.DatabasePath + "-wal"]).Candidates.Count == 0, "Excluded absent WAL did not protect database");
    var scan = Scan(engine, fixture); var candidate = Candidate(scan); var before = fixture.DatabaseHash();
    var result = engine.Clean(scan, [candidate.Id], [fixture.DatabasePath]);
    Assert(result.CleanedDatabases == 0 && fixture.DatabaseHash() == before, "New exclusion did not prevent write");
});

Test("database changed since preview is skipped", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); Candidate(scan);
    using (var connection = fixture.Open()) BrowserFixture.Execute(connection, "UPDATE moz_cookies SET value='changed since preview' WHERE id=1;");
    var changedHash = fixture.DatabaseHash(); var result = Clean(engine, scan);
    Assert(result.CleanedDatabases == 0 && fixture.DatabaseHash() == changedHash && fixture.Count() == 2, "Changed browser database was cleaned");
});

Test("committed WAL change since preview is skipped", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    using var keeper = fixture.Open(); BrowserFixture.Execute(keeper, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); Candidate(scan);
    BrowserFixture.Execute(keeper, "UPDATE moz_cookies SET value='new WAL content' WHERE id=1;");
    var main = fixture.DatabaseHash(); var wal = BrowserFixture.HashFile(fixture.DatabasePath + "-wal");
    var result = Clean(engine, scan);
    Assert(result.CleanedDatabases == 0 && fixture.DatabaseHash() == main && BrowserFixture.HashFile(fixture.DatabasePath + "-wal") == wal, "Changed WAL was cleaned");
    Assert(BrowserFixture.Scalar(keeper, "SELECT COUNT(*) FROM moz_cookies") == 2, "WAL rejection removed rows");
});

Test("running browser identity blocks preview", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var request = fixture.Request with { Profile = fixture.Profile with { ProcessNames = [Process.GetCurrentProcess().ProcessName] } };
    var before = fixture.DatabaseHash(); var scan = new BrowserPrivacyEngine().Scan([request], []);
    Assert(scan.Candidates.Count == 0 && scan.Notices.Count > 0, "Running process entered privacy preview");
    Assert(fixture.DatabaseHash() == before, "Running-browser check changed data");
});

Test("SQLite writer lock prevents cleanup without data loss", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); Candidate(scan);
    using var writer = fixture.Open(); using var transaction = writer.BeginTransaction(deferred: false);
    var result = Clean(engine, scan);
    Assert(result.CleanedDatabases == 0, "Cleanup ignored another SQLite writer");
    Assert(BrowserFixture.Scalar(writer, "SELECT COUNT(*) FROM cookies", transaction) == 2, "Locked writer lost rows");
    transaction.Rollback(); Assert(fixture.Count() == 2, "Locked database changed after writer rollback");
});

Test("cancelled engine cleanup does not mutate databases", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.History);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); var candidate = Candidate(scan); var before = fixture.DatabaseHash();
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { var result = engine.Clean(scan, [candidate.Id], [], cancelled.Token); Assert(result.Cancelled && result.CleanedDatabases == 0, "Cancelled cleanup reported success"); }
    catch (OperationCanceledException) { assertions++; }
    Assert(fixture.DatabaseHash() == before && fixture.Count() == 4, "Cancellation changed database");
});

Test("cancellation after an actual SQL delete rolls back every table", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.History);
    var beforeHash = fixture.DatabaseHash();
    using var cancelled = new CancellationTokenSource();
    var observedMutation = false; var observedCancellation = false;
    using (var connection = fixture.Open())
    {
        var baseline = SQLitePCL.raw.sqlite3_total_changes(connection.Handle);
        SQLitePCL.delegate_progress progress = _ =>
        {
            // Cancel only once SQLite reports a completed mutation on this new
            // connection. No user data and no product test hooks are involved.
            if (SQLitePCL.raw.sqlite3_total_changes(connection.Handle) > baseline)
            {
                observedMutation = true;
                cancelled.Cancel();
            }
            return 0;
        };
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 1, progress, null);
            try { BrowserPrivacySql.Clean(connection, transaction, BrowserDataKind.History, BrowserFamily.Chromium, cancelled.Token); }
            catch (OperationCanceledException) { observedCancellation = true; }
            finally { SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 0, null, null); }
            // Deliberately never commit; this is the same disposal rollback used
            // by the engine when cancellation escapes the SQL cleanup routine.
        }
    }
    Assert(observedMutation && observedCancellation, "Cancellation did not occur after a real database mutation");
    Assert(fixture.DatabaseHash() == beforeHash && fixture.Count() == 2, "Mid-clean cancellation did not restore all database bytes/visits");
    using var after = fixture.Open();
    Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM cluster_visit_duplicates") == 1, "First deleted history table was not rolled back");
    Assert(BrowserFixture.Scalar(after, "SELECT COUNT(*) FROM downloads") == 1, "Protected download lost during cancellation");
    Integrity(fixture);
});

foreach (var kind in Enum.GetValues<BrowserDataKind>())
{
    Test("Firefox " + kind + " future schema is rejected", folder =>
    {
        var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, kind);
        using (var connection = fixture.Open()) BrowserFixture.Execute(connection, "PRAGMA user_version=99999;");
        var before = fixture.DatabaseHash(); var scan = new BrowserPrivacyEngine().Scan([fixture.Request], []);
        Assert(scan.Candidates.Count == 0 && scan.Notices.Count > 0, "Future Firefox schema entered cleanup preview");
        Assert(fixture.DatabaseHash() == before, "Unsupported Firefox schema changed");
    });
}

foreach (var variant in new[] { "unknown table", "trigger", "view", "future version", "missing required column" })
{
    Test("reject " + variant, folder =>
    {
        var fixture = new BrowserFixture(folder, BrowserFamily.Chromium, BrowserDataKind.Cookies);
        using (var connection = fixture.Open()) BrowserFixture.Execute(connection, variant switch
        {
            "unknown table" => "CREATE TABLE unknown_private_data(id INTEGER PRIMARY KEY,value TEXT); INSERT INTO unknown_private_data VALUES(1,'keep');",
            "trigger" => "CREATE TRIGGER custom_delete AFTER DELETE ON cookies BEGIN DELETE FROM meta; END;",
            "view" => "CREATE VIEW custom_cookies AS SELECT host_key FROM cookies;",
            "future version" => "UPDATE meta SET value='99999' WHERE key='version';",
            _ => "ALTER TABLE cookies RENAME COLUMN host_key TO unexpected_host;"
        });
        var before = fixture.DatabaseHash(); var scan = new BrowserPrivacyEngine().Scan([fixture.Request], []);
        Assert(scan.Candidates.Count == 0 && scan.Notices.Count > 0, "Unsupported schema was accepted");
        Assert(fixture.DatabaseHash() == before && fixture.Count() == 2, "Schema rejection changed data");
    });
}

Test("successful cleanup consumes its preview", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); Candidate(scan);
    Assert(Clean(engine, scan).CleanedDatabases == 1, "Initial cleanup failed");
    var before = fixture.DatabaseHash();
    try { Clean(engine, scan); throw new Exception("Consumed preview was accepted twice"); }
    catch (InvalidOperationException) { assertions++; }
    Assert(fixture.DatabaseHash() == before, "Consumed preview changed the database");
    Assert(!Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Any(p => p.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".backup", StringComparison.OrdinalIgnoreCase)), "Cleanup retained a privacy backup");
});

Test("simultaneous cleanup attempts consume one preview exactly once", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var engine = new BrowserPrivacyEngine(); var scan = Scan(engine, fixture); Candidate(scan);
    using var ready = new CountdownEvent(3); using var start = new ManualResetEventSlim(false);
    var results = new BrowserPrivacyResult?[3]; var errors = new Exception?[3];
    var workers = Enumerable.Range(0, 3).Select(index => new Thread(() =>
    {
        ready.Signal(); start.Wait();
        try { results[index] = Clean(engine, scan); }
        catch (Exception error) { errors[index] = error; }
    }) { IsBackground = true }).ToArray();
    foreach (var worker in workers) worker.Start();
    try { Assert(ready.Wait(TimeSpan.FromSeconds(5)), "Concurrent fixture workers did not start"); }
    finally { start.Set(); }
    foreach (var worker in workers) Assert(worker.Join(TimeSpan.FromSeconds(10)), "Concurrent cleanup did not finish");
    Assert(results.Count(r => r is not null) == 1, "Multiple callers acquired the same private preview");
    Assert(results.Single(r => r is not null)!.CleanedDatabases == 1, "The one authorized cleanup failed");
    Assert(errors.Count(e => e is InvalidOperationException) == 2, "Repeated concurrent callers were not rejected");
    Assert(fixture.Count() == 0, "The authorized cleanup did not remove cookies");
    Integrity(fixture);
});

Test("duplicate cookie requests cannot discard a preservation policy", folder =>
{
    var fixture = new BrowserFixture(folder, BrowserFamily.Firefox, BrowserDataKind.Cookies);
    var hash = fixture.DatabaseHash();
    var rejected = false;
    try { new BrowserPrivacyEngine().Scan([fixture.Request, fixture.Request with { KeepDomains = ["fixture.invalid"] }], []); }
    catch (ArgumentException) { rejected = true; }
    Assert(rejected && fixture.DatabaseHash() == hash, "Conflicting duplicate keep policy was accepted or changed data");
});

Test("portable keep settings survive reload and isolate profiles", folder =>
{
    var path = Path.Combine(folder, "Data", "cookie-keep-lists.json");
    CookieKeepListStore.Save(path, "profile-a", ["EXAMPLE.com"]);
    CookieKeepListStore.Save(path, "profile-b", ["other.invalid"]);
    var loaded = CookieKeepListStore.Load(path);
    Assert(loaded["profile-a"].SequenceEqual(["example.com"]) && loaded["profile-b"].SequenceEqual(["other.invalid"]), "Profile settings lost on reload");
    CookieKeepListStore.Save(path, "profile-a", []);
    Assert(CookieKeepListStore.Load(path)["profile-b"].Length == 1, "Clearing one profile changed another");
    File.WriteAllText(path, "invalid-json");
    try { CookieKeepListStore.Save(path, "profile-a", ["example.com"]); throw new Exception("Unreadable settings were overwritten"); }
    catch (System.Text.Json.JsonException) { }
    Assert(File.ReadAllText(path) == "invalid-json", "Corrupt settings silently replaced");
});

Test("keep lists migrate from legacy keys and name the bad entry", folder =>
{
    var path = Path.Combine(folder, "Data", "cookie-keep-lists.json");
    CookieKeepListStore.Save(path, "firefox:LEGACYHASH", ["example.com"]);
    CookieKeepListStore.Save(path, "firefox:Default", ["other.invalid"], "firefox:LEGACYHASH");
    var loaded = CookieKeepListStore.Load(path);
    Assert(!loaded.ContainsKey("firefox:LEGACYHASH") && loaded["firefox:Default"].SequenceEqual(["other.invalid"]),
        "Legacy keep-list key was not migrated");
    File.WriteAllText(path, "{\"firefox:Default\":[\"bad..com\"]}");
    try { CookieKeepListStore.Load(path); throw new Exception("Malformed keep list was accepted"); }
    catch (InvalidDataException error) { Assert(error.Message.Contains("firefox:Default", StringComparison.Ordinal), "Error did not name the offending profile"); }
});

Test("keep domains normalize safely and respect label boundaries", folder =>
{
    var domains = CookieKeepList.Normalize([" .ExAmPle.com. ", "example.com", "bücher.de", "localhost", "127.0.0.1"]);
    Assert(domains.Length == 4 && domains.Contains("xn--bcher-kva.de") && domains.Contains("localhost") && domains.Contains("127.0.0.1"), "Normalization failed");
    foreach (var host in new[] { ".example.com", "login.example.com", "EXAMPLE.COM" })
        Assert(CookieKeepList.Matches(host, domains), "Kept host did not match");
    foreach (var host in new[] { "notexample.com", "example.com.evil.invalid", "other.invalid" })
        Assert(!CookieKeepList.Matches(host, domains), "Unrelated host matched");
    // Exact-only hosts must not match siblings or subdomains.
    Assert(CookieKeepList.Matches("localhost", domains) && !CookieKeepList.Matches("sub.localhost", domains), "Single-label keep matched too broadly");
    Assert(CookieKeepList.Matches("127.0.0.1", domains) && !CookieKeepList.Matches("127.0.0.2", domains), "IP keep matched too broadly");
    var ipv6 = CookieKeepList.Normalize(["2001:0db8:0:0:0:0:0:1", "[2001:db8::1]"]);
    Assert(ipv6.Single() == "2001:db8::1" && CookieKeepList.Matches("[2001:DB8::1]", ipv6) &&
        !CookieKeepList.Matches("[2001:db8::2]", ipv6), "Equivalent IPv6 hosts must match exactly.");
    foreach (var invalid in new[] { "https://example.com", "*.example.com", "example.com:443", "bad..com", "example.com/' OR 1=1", "[::zz]" })
    {
        var refused = false;
        try { CookieKeepList.Normalize([invalid]); } catch (ArgumentException) { refused = true; }
        Assert(refused, "Unsafe domain accepted");
    }
    // A moved profile keeps its policy because the key is the browser + directory name.
    var profile = new BrowserProfile("firefox:Default", "Firefox", "Default", BrowserFamily.Firefox,
        Path.Combine(folder, "Profiles", "Default"), ["firefox"]);
    Assert(BrowserProfileCatalog.LegacyId(profile).StartsWith("firefox:", StringComparison.Ordinal) &&
        BrowserProfileCatalog.LegacyId(profile) != profile.Id, "Legacy profile key was not distinct");
});
foreach (var family in new[] { BrowserFamily.Chromium, BrowserFamily.Firefox })
Test("kept cookies and partition data survive " + family, folder =>
{
    var fixture = new BrowserFixture(folder, family, BrowserDataKind.Cookies);
    var protectedFiles = fixture.ProtectedFileHashes();
    var table = fixture.PrimaryTable;
    var hostColumn = family == BrowserFamily.Chromium ? "host_key" : "host";
    string before;
    using (var db = fixture.Open())
    {
        if (family == BrowserFamily.Firefox)
            BrowserFixture.Execute(db, "INSERT INTO moz_cookies(id,host,name,value,path,originAttributes) VALUES(3,'.other.invalid','tracking','remove','/','')");
        else
            BrowserFixture.Execute(db, "INSERT INTO cookies(creation_utc,host_key,name,value,encrypted_value,path,expires_utc,is_secure,is_httponly,last_access_utc,top_frame_site_key) VALUES(5,'login.fixture.invalid','partition','',X'112233','/',999999999,1,1,2,'https://partition.invalid')");
        BrowserFixture.Execute(db, $"UPDATE {table} SET {hostColumn}='[2001:db8::1]' WHERE {hostColumn}='.fixture.invalid'");
        before = BrowserFixture.QuerySnapshot(db, $"SELECT * FROM {table} WHERE {hostColumn} != '.other.invalid' ORDER BY {hostColumn},name");
    }
    var keep = new[] { "fixture.invalid", "2001:0db8:0:0:0:0:0:1" };
    var engine = new BrowserPrivacyEngine();
    var scan = engine.Scan([fixture.Request with { KeepDomains = keep }], []);
    var candidate = Candidate(scan);
    Assert(candidate.Records == 1 && candidate.KeptRecords == 2, "Preview counts did not distinguish kept cookies");
    keep[0] = "other.invalid"; // Private preview evidence must not follow caller mutations.
    var result = Clean(engine, scan);
    Assert(result.CleanedDatabases == 1 && result.RemovedRecords == 1, "Selective cleanup failed: " + string.Join(" | ", result.Items.Select(i => i.Detail)));
    using (var db = fixture.Open())
    {
        Assert(BrowserFixture.QuerySnapshot(db, $"SELECT * FROM {table} ORDER BY {hostColumn},name") == before, "Kept cookie bytes or partition metadata changed");
    }
    foreach (var file in protectedFiles) Assert(BrowserFixture.HashFile(file.Key) == file.Value, "Password/bookmark file changed");
    var allKept = engine.Scan([fixture.Request with { KeepDomains = ["fixture.invalid", "2001:db8::1"] }], []);
    Assert(Candidate(allKept).Records == 0 && Candidate(allKept).KeptRecords == 2, "All-kept preview incorrect");
    Assert(Clean(engine, allKept).RemovedRecords == 0, "All-kept cleanup removed records");
    var emptyKeep = Scan(engine, fixture);
    Assert(Candidate(emptyKeep).Records == 2, "Keep list leaked to next preview");
    Assert(Clean(engine, emptyKeep).RemovedRecords == 2, "Empty list no longer clears cookies");
});

Console.WriteLine($"Browser privacy: {tests - failures}/{tests} scenarios passed; {assertions} assertions; fixtures only: {suite}");
return failures == 0 ? 0 : 1;
