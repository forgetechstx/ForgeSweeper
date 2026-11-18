using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace OSCleaner.Core;

public sealed record DriveSummary(string Name, long TotalBytes, long FreeBytes);
public sealed record StartupEntry(string Name, string Command, string Source);
public sealed record InstalledApplication(string Name, string Version, string Publisher);
public sealed record LargeFile(string FullPath, long SizeBytes, DateTime LastWriteUtc);
public sealed record DiskAnalysis(IReadOnlyList<LargeFile> Files, long TotalBytes, int FileCount,
    int SkippedCount, bool Truncated);
public sealed record DuplicateGroup(string Hash, long SizeBytes, IReadOnlyList<string> Paths);
public sealed record DuplicateAnalysis(IReadOnlyList<DuplicateGroup> Groups, int ScannedFiles,
    int SkippedCount, bool Truncated);

/// <summary>Read-only inventories. These methods never launch applications or modify files or registry keys.</summary>
public static class SystemTools
{
    private const int MaxEntries = 250_000;
    private const int MaxDuplicateFiles = 100_000;
    private const long MaxHashBytes = 20L * 1024 * 1024 * 1024;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static IReadOnlyList<DriveSummary> GetDrives()
    {
        var drives = new List<DriveSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                // Network volumes can block indefinitely; the portable app reports local storage only.
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                drives.Add(new DriveSummary(drive.Name, drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
        return drives;
    }

    public static IReadOnlyList<StartupEntry> GetStartupEntries()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<StartupEntry>();
        return ReadStartupEntries();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<StartupEntry> ReadStartupEntries()
    {
        var entries = new List<StartupEntry>();
        foreach (var (hive, view, label) in RegistryLocations())
        {
            foreach (var keyName in new[] { "Run", "RunOnce" })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\" + keyName, false);
                    if (key is null) continue;
                    foreach (var name in key.GetValueNames())
                    {
                        var command = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (!string.IsNullOrWhiteSpace(command))
                            entries.Add(new StartupEntry(string.IsNullOrEmpty(name) ? "(Default)" : name,
                                command, $"{label} / {keyName}"));
                    }
                }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }
        foreach (var (folder, label) in new[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Startup folder / current user"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Startup folder / all users")
        })
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || HasReparseAncestor(folder)) continue;
                foreach (var path in Directory.EnumerateFiles(folder))
                {
                    if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                        HasReparseAncestor(path)) continue;
                    entries.Add(new StartupEntry(Path.GetFileNameWithoutExtension(path), path, label));
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
        return entries.Distinct().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<InstalledApplication> GetInstalledApplications()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<InstalledApplication>();
        return ReadInstalledApplications();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<InstalledApplication> ReadInstalledApplications()
    {
        var applications = new List<InstalledApplication>();
        foreach (var (hive, view, _) in RegistryLocations())
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", false);
                if (uninstall is null) continue;
                foreach (var subkeyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(subkeyName, false);
                        if (entry is null || Convert.ToString(entry.GetValue("SystemComponent")) == "1") continue;
                        var name = entry.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        applications.Add(new InstalledApplication(name.Trim(),
                            entry.GetValue("DisplayVersion") as string ?? "",
                            entry.GetValue("Publisher") as string ?? ""));
                    }
                    catch (Exception ex) when (IsFileError(ex)) { }
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
        return applications.Distinct().OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(RegistryHive Hive, RegistryView View, string Label)> RegistryLocations()
    {
        yield return (RegistryHive.CurrentUser, RegistryView.Default, "Current user");
        if (Environment.Is64BitOperatingSystem)
            yield return (RegistryHive.LocalMachine, RegistryView.Registry64, "All users (64-bit)");
        yield return (RegistryHive.LocalMachine, RegistryView.Registry32, "All users (32-bit)");
    }

    /// <summary>Reports the largest 200 files. Stops after 250,000 directory entries.</summary>
    public static DiskAnalysis AnalyzeFolder(string folder, CancellationToken token)
    {
        var state = new WalkState();
        var largest = new PriorityQueue<LargeFile, long>();
        long total = 0;
        var count = 0;
        foreach (var file in WalkFiles(folder, state, token))
        {
            token.ThrowIfCancellationRequested();
            count++;
            total += file.SizeBytes;
            largest.Enqueue(file, file.SizeBytes);
            if (largest.Count > 200) largest.Dequeue();
        }
        return new DiskAnalysis(largest.UnorderedItems.Select(i => i.Element)
            .OrderByDescending(f => f.SizeBytes).ThenBy(f => f.FullPath, PathComparer).ToArray(),
            total, count, state.Skipped, state.Truncated);
    }

    /// <summary>Finds same-length files with equal SHA-256 hashes. Results never trigger deletion.</summary>
    public static DuplicateAnalysis FindDuplicates(string folder, CancellationToken token)
    {
        var state = new WalkState();
        var files = new List<LargeFile>();
        var count = 0;
        foreach (var file in WalkFiles(folder, state, token))
        {
            count++;
            // Empty files offer no reclaimable storage and are not useful duplicate candidates.
            if (file.SizeBytes > 0) files.Add(file);
            if (files.Count >= MaxDuplicateFiles)
            {
                state.Truncated = true;
                break;
            }
        }

        var groups = new List<DuplicateGroup>();
        var buffer = new byte[128 * 1024];
        long bytesHashed = 0;
        foreach (var sameSize in files.GroupBy(f => f.SizeBytes).Where(g => g.Skip(1).Any()))
        {
            var hashes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var file in sameSize)
            {
                token.ThrowIfCancellationRequested();
                if (file.SizeBytes > MaxHashBytes - bytesHashed)
                {
                    state.Truncated = true;
                    state.Skipped++;
                    continue;
                }
                try
                {
                    if (HasReparseAncestor(file.FullPath)) { state.Skipped++; continue; }
                    var before = new FileInfo(file.FullPath);
                    if (!before.Exists || before.Length != file.SizeBytes || before.LastWriteTimeUtc != file.LastWriteUtc)
                    { state.Skipped++; continue; }

                    using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        buffer.Length, FileOptions.SequentialScan);
                    if (input.Length != file.SizeBytes) { state.Skipped++; continue; }
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long actualBytes = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, read);
                        actualBytes += read;
                    }
                    bytesHashed += actualBytes;
                    before.Refresh();
                    if (actualBytes != file.SizeBytes || !before.Exists || before.Length != file.SizeBytes ||
                        before.LastWriteTimeUtc != file.LastWriteUtc || HasReparseAncestor(file.FullPath))
                    { state.Skipped++; continue; }
                    var digest = Convert.ToHexString(hash.GetHashAndReset());
                    if (!hashes.TryGetValue(digest, out var matches)) hashes[digest] = matches = new List<string>();
                    matches.Add(file.FullPath);
                }
                catch (Exception ex) when (IsFileError(ex)) { state.Skipped++; }
            }
            foreach (var (hash, paths) in hashes.Where(p => p.Value.Count > 1))
                groups.Add(new DuplicateGroup(hash, sameSize.Key, paths.Order(PathComparer).ToArray()));
        }
        return new DuplicateAnalysis(groups.OrderByDescending(g => g.SizeBytes * (g.Paths.Count - 1)).ToArray(),
            count, state.Skipped, state.Truncated);
    }

    private sealed class WalkState
    {
        public int Skipped;
        public bool Truncated;
    }

    private static IEnumerable<LargeFile> WalkFiles(string folder, WalkState state, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The selected folder does not exist.");
        if (HasReparseAncestor(root)) throw new IOException("Choose a folder that is not a symbolic link or junction.");

        var pending = new Stack<string>();
        var seen = new HashSet<string>(PathComparer);
        pending.Push(root);
        var entriesSeen = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(directory)) continue;
            IEnumerator<string>? entries = null;
            try
            {
                if (HasReparseAncestor(directory)) { state.Skipped++; continue; }
                entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            }
            catch (Exception ex) when (IsFileError(ex)) { state.Skipped++; }
            if (entries is null) continue;
            using (entries)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    string path;
                    try
                    {
                        if (!entries.MoveNext()) break;
                        path = entries.Current;
                    }
                    catch (Exception ex) when (IsFileError(ex)) { state.Skipped++; break; }
                    if (++entriesSeen > MaxEntries) { state.Truncated = true; yield break; }

                    LargeFile? candidate = null;
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { state.Skipped++; continue; }
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                        else
                        {
                            var info = new FileInfo(path);
                            if (!HasReparseAncestor(path)) candidate = new LargeFile(info.FullName, info.Length, info.LastWriteTimeUtc);
                            else state.Skipped++;
                        }
                    }
                    catch (Exception ex) when (IsFileError(ex)) { state.Skipped++; }
                    if (candidate is not null) yield return candidate;
                }
            }
        }
    }

    private static bool HasReparseAncestor(string path)
    {
        // Checking the root and every ancestor also rejects a normal child reached through a junction.
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            var parent = Path.GetDirectoryName(current);
            if (parent is null || PathComparer.Equals(parent, current)) break;
        }
        return false;
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;
}
