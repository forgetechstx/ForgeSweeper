using System.Text.Json;

namespace OSCleaner.Core;

public sealed record ActivityRecord(string Id, DateTime StartedUtc, DateTime? CompletedUtc,
    string Activity, string Trigger, string Outcome, string Summary, string? ReportFile = null);
public sealed record ActivitySnapshot(IReadOnlyList<ActivityRecord> Records, int Unreadable, bool Limited);

/// <summary>One atomic JSON record per activity. GUID names permit concurrent portable instances.</summary>
public sealed class ActivityHistory(string directory)
{
    /// <summary>Memory limit for callers that request a report as a string. File exports stream.</summary>
    public const long MaximumDetailedReportBytes = 64L * 1024 * 1024;
    private const int MaximumScannedFiles = 100_000;
    private readonly string _directory = Path.GetFullPath(directory);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public ActivityRecord Start(string activity, string trigger)
    {
        var record = new ActivityRecord(Guid.NewGuid().ToString("N"), DateTime.UtcNow, null,
            activity, trigger, "Started", "Outcome not yet recorded; the operation may be running or interrupted.");
        Write(record);
        return record;
    }

    public ActivityRecord Complete(ActivityRecord started, string outcome, string summary, string? reportFile = null)
    {
        var record = started with { CompletedUtc = DateTime.UtcNow, Outcome = outcome, Summary = summary, ReportFile = reportFile };
        Write(record);
        return record;
    }

    private void Write(ActivityRecord record)
    {
        if (!Guid.TryParseExact(record.Id, "N", out _)) throw new ArgumentException("Invalid activity identity.");
        PathSafety.EnsureSafeDirectory(_directory);
        AssertSafe();
        var path = Path.Combine(_directory, record.Id + ".json");
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, record, Json);
            AssertSafe();
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private void AssertSafe()
    {
        if (PathSafety.HasReparseAncestor(_directory)) throw new IOException("Activity history paths cannot contain junctions or symbolic links.");
    }

    public ActivitySnapshot Read(int maximum = 1000)
    {
        if (maximum is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(maximum));
        if (!Directory.Exists(_directory)) return new([], 0, false);
        AssertSafe();
        var records = new List<ActivityRecord>(); var unreadable = 0;
        // Keep the newest entries regardless of directory enumeration order. A plain
        // Take(n) before ordering can omit operations performed a moment ago.
        var newest = new PriorityQueue<string, DateTime>();
        var scanned = 0;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            if (++scanned > MaximumScannedFiles) break;
            try
            {
                newest.Enqueue(path, File.GetLastWriteTimeUtc(path));
                if (newest.Count > maximum + 1) newest.Dequeue();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; }
        }
        var count = 0;
        foreach (var path in newest.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element))
        {
            if (++count > maximum) break;
            try
            {
                if (PathSafety.HasReparseAncestor(path) || new FileInfo(path).Length > 64 * 1024)
                    throw new InvalidDataException("Unsupported activity file.");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length > 64 * 1024) throw new InvalidDataException("Unsupported activity file.");
                var record = JsonSerializer.Deserialize<ActivityRecord>(stream);
                if (record is null || record.Id != Path.GetFileNameWithoutExtension(path) ||
                    !Guid.TryParseExact(record.Id, "N", out _) || string.IsNullOrWhiteSpace(record.Activity) ||
                    string.IsNullOrWhiteSpace(record.Outcome) || record.Summary is null)
                    throw new InvalidDataException("Invalid activity record.");
                records.Add(record);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            { unreadable++; }
        }
        return new(records.OrderByDescending(r => r.StartedUtc).ToArray(), unreadable, count > maximum || scanned > MaximumScannedFiles);
    }

    public static string Export(ActivitySnapshot snapshot) => JsonSerializer.Serialize(new
    {
        FormatVersion = 1, ExportedUtc = DateTime.UtcNow, snapshot.Limited, snapshot.Unreadable,
        Note = "Activity summaries only. Started entries have no recorded final outcome. Detailed operation reports are separate in Data/Reports.",
        snapshot.Records
    }, Json);

    public static string ReadDetailedReport(string reportsDirectory, ActivityRecord record)
    {
        using var stream = OpenDetailedReport(reportsDirectory, record);
        if (stream.Length > MaximumDetailedReportBytes)
            throw new InvalidDataException("Use file export for reports larger than the in-memory limit.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static FileStream OpenDetailedReport(string reportsDirectory, ActivityRecord record)
    {
        var name = record.ReportFile;
        if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || name.Contains(':') ||
            name.Contains('\\') || name.Contains('/') || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("No valid detailed report is associated with this activity.");
        var path = Path.Combine(Path.GetFullPath(reportsDirectory), name);
        if (PathSafety.HasReparseAncestor(path))
            throw new InvalidDataException("Detailed reports cannot be read through a linked path.");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        try
        {
            if (PathSafety.HasReparseAncestor(path))
                throw new InvalidDataException("The detailed report path changed.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
