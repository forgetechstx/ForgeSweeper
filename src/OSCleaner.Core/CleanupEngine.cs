using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

namespace OSCleaner.Core;

public sealed class CleanupEngine
{
    private sealed record ScanSnapshot(FileCandidate[] Files, IReadOnlyDictionary<string, CleanupTarget> Targets);
    private readonly ConditionalWeakTable<ScanResult, ScanSnapshot> _snapshots = new();

    public ScanResult Scan(ScanOptions options, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        options = FreezeOptions(options);
        var started = DateTime.UtcNow;
        var exclusions = PathSafety.BuildExclusions(options.ExcludedPaths);
        var files = new List<FileCandidate>();
        var notices = new List<ScanNotice>();
        var seen = new HashSet<string>(PathSafety.Comparer);
        long bytes = 0;
        var visited = 0;
        foreach (var target in options.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cutoff = started.AddHours(-Math.Max(options.MinimumAgeHours, target.MinimumAgeHours));
            if (IsRunning(new HashSet<string>(target.ProcessNames ?? [], StringComparer.OrdinalIgnoreCase)))
            {
                notices.Add(new(target.Name, "Skipped because the application is running. Close it and scan again."));
                continue;
            }
            foreach (var rawRoot in target.Roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PathSafety.IsValidCleanupRoot(rawRoot))
                {
                    notices.Add(new(target.Name, "Skipped an unsafe or overly broad cleanup location."));
                    continue;
                }
                var root = PathSafety.Normalize(rawRoot);
                if (exclusions.Contains(root)) continue;
                if (!Directory.Exists(root)) continue;
                try
                {
                    if (PathSafety.HasReparseAncestor(root))
                    {
                        notices.Add(new(target.Name, "Skipped a location containing a symbolic link or junction."));
                        continue;
                    }
                    var pending = new Stack<string>();
                    pending.Push(root);
                    while (pending.TryPop(out var directory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        IEnumerable<string> entries;
                        try
                        {
                            // A directory can disappear or become unreadable between being
                            // queued and visited. Skip only that directory, never the rest
                            // of the root's queued work.
                            if (exclusions.Contains(directory) || PathSafety.HasReparseAncestor(directory)) continue;
                            entries = EnumerateEntries(directory, target.Name, notices);
                        }
                        catch (Exception e) when (IsFilesystemFailure(e))
                        {
                            AddNotice(notices, target.Name, "Some folders could not be read and were skipped.");
                            continue;
                        }
                        foreach (var entry in entries)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (++visited > options.MaximumEntries)
                            {
                                notices.Add(new("Scan limit", "Traversal entry limit reached. Review this partial batch before cleaning."));
                                return CompleteScan(files, notices, started, options);
                            }
                            if (exclusions.Contains(entry)) continue;
                            try
                            {
                                var attributes = File.GetAttributes(entry);
                                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                                if ((attributes & FileAttributes.Directory) != 0)
                                {
                                    if (target.Recursive) pending.Push(entry);
                                    continue;
                                }
                                if (!Matches(target, entry) || seen.Contains(entry)) continue;
                                var info = new FileInfo(entry);
                                if (info.LastWriteTimeUtc > cutoff || info.CreationTimeUtc > cutoff) continue;
                                if (PathSafety.HasReparseAncestor(entry)) continue;
                                var candidate = WindowsFileDeletion.CaptureCandidate(target.Id, target.Name, entry, root);
                                cancellationToken.ThrowIfCancellationRequested();
                                if (candidate is null)
                                {
                                    AddNotice(notices, target.Name, "Files with multiple hard links were excluded from eligible space.");
                                    continue;
                                }
                                // The preliminary path metadata is just a fast age filter. A replacement
                                // between that lookup and opening the file must pass the held-handle age check.
                                if (candidate.LastWriteUtc > cutoff || candidate.CreationUtc > cutoff) continue;
                                seen.Add(entry);
                                files.Add(candidate);
                                bytes += candidate.SizeBytes;
                                if (files.Count % 200 == 0) progress?.Report(new(target.Name, files.Count, bytes));
                                if (files.Count >= options.MaximumFiles)
                                {
                                    notices.Add(new("Scan limit", $"Stopped at {options.MaximumFiles:N0} files. Clean this batch, then scan again."));
                                    progress?.Report(new(target.Name, files.Count, bytes));
                                    return CompleteScan(files, notices, started, options);
                                }
                            }
                            catch (Exception e) when (IsFilesystemFailure(e))
                            {
                                AddNotice(notices, target.Name, "Some files could not be read and were skipped.");
                            }
                        }
                    }
                }
                catch (Exception e) when (IsFilesystemFailure(e))
                {
                    AddNotice(notices, target.Name, "Some locations could not be read and were skipped.");
                }
            }
            progress?.Report(new(target.Name, files.Count, bytes));
        }
        return CompleteScan(files, notices, started, options);
    }

    public CleanupResult Clean(ScanResult scan, IReadOnlyCollection<string> selectedPaths, ScanOptions options,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ValidateOptions(options);
        options = FreezeOptions(options);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(selectedPaths);
        var started = DateTime.UtcNow;
        var exclusions = PathSafety.BuildExclusions(options.ExcludedPaths);
        var selected = new HashSet<string>(selectedPaths, PathSafety.Comparer);
        if (!_snapshots.TryGetValue(scan, out var snapshot))
            return new(selected.Select(path => new CleanupItemResult(path, 0, "Skipped", "This scan was not created by this cleanup session. Scan again.")).ToArray(), started, DateTime.UtcNow);
        // Portable copies share one session-wide deletion lease. The second copy reports
        // every selected path as skipped instead of racing the first copy's deletes.
        var acquired = CrossProcessMutex.TryAcquire(@"Local\OSCleaner.Cleanup.v1", out var cleanupMutex);
        using var cleanupLease = acquired ? cleanupMutex : null;
        if (!acquired)
        {
            cleanupMutex?.Dispose();
            return new(selected.Select(path => new CleanupItemResult(path, 0, "Skipped", "Another ForgeSweeper copy is already cleaning files.")).ToArray(), started, DateTime.UtcNow);
        }
        var targets = options.Targets.ToDictionary(t => t.Id, StringComparer.Ordinal);
        // Merge the scan-time and clean-time process identities once per category
        // instead of rebuilding the union for every candidate.
        var processNames = targets.ToDictionary(
            pair => pair.Key,
            pair => new HashSet<string>((pair.Value.ProcessNames ?? []).Concat(
                snapshot.Targets.TryGetValue(pair.Key, out var original) ? original.ProcessNames ?? [] : []),
                StringComparer.OrdinalIgnoreCase),
            StringComparer.Ordinal);
        var items = new List<CleanupItemResult>();
        var processed = new HashSet<string>(PathSafety.Comparer);
        long deletedBytes = 0;
        foreach (var candidate in snapshot.Files)
        {
            if (cancellationToken.IsCancellationRequested) return new(items.ToArray(), started, DateTime.UtcNow, true);
            if (!selected.Contains(candidate.FullPath) || !processed.Add(candidate.FullPath)) continue;
            try
            {
                string? reason = null;
                var originalTarget = snapshot.Targets[candidate.TargetId];
                if (!targets.TryGetValue(candidate.TargetId, out var target)) reason = "This category is no longer selected.";
                else if (!IsValidCandidate(candidate, target, exclusions) || !IsValidCandidate(candidate, originalTarget, exclusions)) reason = "The file is outside the approved cleanup locations or is excluded.";
                else if (IsRunning(processNames[candidate.TargetId])) reason = "The application is running. Close it and scan again.";
                else if (IsTooRecent(candidate, started, Math.Max(options.MinimumAgeHours, Math.Max(target.MinimumAgeHours, originalTarget.MinimumAgeHours)))) reason = "The file is too recent.";
                if (reason is not null)
                {
                    items.Add(new(candidate.FullPath, candidate.SizeBytes, "Skipped", reason));
                    continue;
                }
                // Revalidate resolved path, native identity and metadata on the held deletion handle.
                WindowsFileDeletion.DeleteUnchanged(candidate);
                items.Add(new(candidate.FullPath, candidate.SizeBytes, "Deleted"));
                deletedBytes += candidate.SizeBytes;
            }
            catch (Exception e) when (IsFilesystemFailure(e) || e is InvalidOperationException or PlatformNotSupportedException)
            {
                items.Add(new(candidate.FullPath, candidate.SizeBytes, "Skipped", FriendlyError(e)));
            }
            if (items.Count % 50 == 0) progress?.Report(new(candidate.Category, items.Count, deletedBytes));
        }
        progress?.Report(new("Finished", items.Count, deletedBytes));
        return new(items.ToArray(), started, DateTime.UtcNow);
    }

    private ScanResult CompleteScan(List<FileCandidate> files, List<ScanNotice> notices, DateTime started, ScanOptions options)
    {
        var result = new ScanResult(files.ToArray(), notices.ToArray(), started, DateTime.UtcNow);
        var targetSnapshot = options.Targets.ToDictionary(t => t.Id, t => t with
        {
            Roots = t.Roots.ToArray(), ProcessNames = t.ProcessNames?.ToArray(), FileNames = t.FileNames?.ToArray()
        }, StringComparer.Ordinal);
        _snapshots.Add(result, new(files.ToArray(), targetSnapshot));
        return result;
    }

    private static ScanOptions FreezeOptions(ScanOptions options) => options with
    {
        Targets = options.Targets.Select(t => t with
        {
            Roots = t.Roots.ToArray(), ProcessNames = t.ProcessNames?.ToArray(), FileNames = t.FileNames?.ToArray()
        }).ToArray(),
        ExcludedPaths = options.ExcludedPaths.ToArray()
    };

    private static bool IsTooRecent(FileCandidate file, DateTime now, int ageHours)
    {
        var cutoff = now.AddHours(-ageHours);
        return file.LastWriteUtc > cutoff || file.CreationUtc > cutoff;
    }

    private static bool IsValidCandidate(FileCandidate candidate, CleanupTarget target, PathSafety.ExclusionSet exclusions)
    {
        if (!PathSafety.IsValidCleanupRoot(candidate.RootPath) ||
            !target.Roots.Any(r => PathSafety.Comparer.Equals(PathSafety.Normalize(r), PathSafety.Normalize(candidate.RootPath))) ||
            !PathSafety.IsWithin(candidate.FullPath, candidate.RootPath) ||
            PathSafety.Comparer.Equals(PathSafety.Normalize(candidate.FullPath), PathSafety.Normalize(candidate.RootPath)) ||
            exclusions.Contains(candidate.FullPath) || !Matches(target, candidate.FullPath)) return false;
        if (!target.Recursive && !PathSafety.Comparer.Equals(Path.GetDirectoryName(PathSafety.Normalize(candidate.FullPath)), PathSafety.Normalize(candidate.RootPath))) return false;
        return !PathSafety.HasReparseAncestor(candidate.FullPath);
    }

    private static bool Matches(CleanupTarget target, string file) => target.FileNames is not null
        ? target.FileNames.Contains(Path.GetFileName(file), PathSafety.Comparer)
        : FileSystemName.MatchesSimpleExpression(target.SearchPattern, Path.GetFileName(file), true);

    private static IEnumerable<string> EnumerateEntries(string directory, string category, List<ScanNotice> notices)
    {
        using var iterator = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
        while (true)
        {
            bool more;
            try { more = iterator.MoveNext(); }
            catch (Exception error) when (IsFilesystemFailure(error))
            {
                AddNotice(notices, category, "Some folders could not be read and were skipped.");
                break;
            }
            if (!more) break;
            yield return iterator.Current;
        }
    }

    private static bool IsRunning(HashSet<string> names)
    {
        if (names.Count == 0) return false;
        // Keep the action-time process check fresh, while reusing the category's membership set.
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try { if (names.Contains(process.ProcessName)) return true; }
                catch (InvalidOperationException) { /* The process exited while being inspected. */ }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static void ValidateOptions(ScanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MinimumAgeHours is < 0 or > 876_000) throw new ArgumentOutOfRangeException(nameof(options), "The file age must be between 0 and 876,000 hours.");
        if (options.MaximumEntries < 1) throw new ArgumentOutOfRangeException(nameof(options), "The traversal limit must be positive.");
        if (options.MaximumFiles < 1) throw new ArgumentOutOfRangeException(nameof(options), "The file limit must be positive.");
        if (options.Targets.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != options.Targets.Count)
            throw new ArgumentException("Cleanup category IDs must be unique.", nameof(options));
    }

    private static void AddNotice(List<ScanNotice> notices, string category, string message)
    {
        if (!notices.Any(n => n.Category == category && n.Message == message)) notices.Add(new(category, message));
    }

    private static bool IsFilesystemFailure(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static string FriendlyError(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => "The file no longer exists.",
        UnauthorizedAccessException => "Access denied. The file was left in place.",
        InvalidOperationException => e.Message,
        IOException => "The file is in use, has changed, or could not be accessed.",
        _ => e.Message
    };
}
