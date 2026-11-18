namespace OSCleaner.Core;

public sealed record CleanupTarget(string Id, string Name, string Description, string Group,
    IReadOnlyList<string> Roots, bool SelectedByDefault = true, string[]? ProcessNames = null,
    string SearchPattern = "*", bool Recursive = true, int MinimumAgeHours = 24,
    string[]? FileNames = null);

public sealed record ScanOptions(IReadOnlyList<CleanupTarget> Targets, IReadOnlyList<string> ExcludedPaths,
    int MinimumAgeHours = 24, int MaximumFiles = 250_000, int MaximumEntries = 1_000_000);

/// <summary>Windows volume serial and the complete opaque 128-bit file identifier.</summary>
public sealed record CleanupFileIdentity(ulong VolumeSerialNumber, ulong FileIdLow, ulong FileIdHigh);

public sealed record FileCandidate(string TargetId, string Category, string FullPath, string RootPath,
    long SizeBytes, DateTime LastWriteUtc, DateTime CreationUtc, CleanupFileIdentity? Identity = null);

public sealed record ScanNotice(string Category, string Message);

public sealed record ScanProgress(string Category, int FileCount, long TotalBytes);

public sealed record ScanResult(IReadOnlyList<FileCandidate> Files, IReadOnlyList<ScanNotice> Notices,
    DateTime StartedUtc, DateTime CompletedUtc)
{
    public long TotalBytes => Files.Sum(f => f.SizeBytes);
}

public sealed record CleanupItemResult(string Path, long SizeBytes, string Status, string? Detail = null);

public sealed record CleanupResult(IReadOnlyList<CleanupItemResult> Items, DateTime StartedUtc,
    DateTime CompletedUtc, bool Cancelled = false)
{
    public int DeletedCount => Items.Count(i => i.Status == "Deleted");
    public long DeletedBytes => Items.Where(i => i.Status == "Deleted").Sum(i => i.SizeBytes);
    public int SkippedCount => Items.Count - DeletedCount;
}
