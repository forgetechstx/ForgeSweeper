using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace OSCleaner.Core;

public static class PathSafety
{
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    // Root validity depends only on the process environment, not on the filesystem,
    // so the answer can be cached per normalized path.
    private static readonly ConcurrentDictionary<string, bool> RootValidity = new(Comparer);

    // Resolving these calls repeatedly dominated per-file revalidation. The set is
    // fixed for the process lifetime, so compute it once.
    private static readonly Lazy<string[]> ForbiddenRoots = new(() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
    }.Select(NormalizeIfPossible).Where(p => p.Length > 0).ToArray());

    // A cleanup root may sit inside AppData (that is where caches and browser profiles
    // live) but never inside a folder that holds the user's own documents or media.
    private static readonly Lazy<string[]> PersonalFolders = new(() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetEnvironmentVariable("OneDrive") ?? "",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
    }.Select(NormalizeIfPossible).Where(p => p.Length > 0).ToArray());

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute filesystem path is required.", nameof(path));
        // Device paths, network locations and alternate streams are never cleanup targets.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new ArgumentException("Network, device and alternate-stream paths are not supported.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool TryNormalize(string? path, out string normalized)
    {
        try
        {
            normalized = Normalize(path ?? "");
            return true;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = "";
            return false;
        }
    }

    public static bool IsWithin(string path, string directory)
    {
        var normalizedPath = Normalize(path);
        var normalizedDirectory = Normalize(directory);
        var prefix = Path.EndsInDirectorySeparator(normalizedDirectory)
            ? normalizedDirectory : normalizedDirectory + Path.DirectorySeparatorChar;
        return Comparer.Equals(normalizedPath, normalizedDirectory) ||
            normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="path"/> is a personal folder or lives inside one.</summary>
    public static bool IsInsidePersonalFolder(string path)
    {
        var fullPath = Normalize(path);
        return PersonalFolders.Value.Any(p => IsWithin(fullPath, p));
    }

    public static bool IsValidCleanupRoot(string path)
    {
        if (!TryNormalize(path, out var fullPath)) return false;
        if (RootValidity.TryGetValue(fullPath, out var cached)) return cached;
        var result = EvaluateCleanupRoot(fullPath);
        if (RootValidity.Count < 4096) RootValidity[fullPath] = result;
        return result;
    }

    private static bool EvaluateCleanupRoot(string fullPath)
    {
        try
        {
            if (Comparer.Equals(fullPath, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(fullPath)!))) return false;
            // Never accept a broad parent of a personal or system directory,
            var broadParent = ForbiddenRoots.Value.Any(p => IsWithin(p, fullPath));
            if (broadParent) return false;
            // and never accept a location that is itself inside the user's own content.
            // A redirected TEMP therefore cannot turn the default category into a
            // recursive delete of Documents, Desktop, Pictures, Music, Videos or Downloads.
            return !IsInsidePersonalFolder(fullPath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public static void EnsureSafeDirectory(string path)
    {
        path = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) EnsureSafeDirectory(parent);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Directory.CreateDirectory(path);
            attributes = File.GetAttributes(path);
        }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("A portable directory is linked or is not a directory: " + path);
    }

    public static bool HasReparseAncestor(string path)
    {
        var current = Normalize(path);
        while (!string.IsNullOrEmpty(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    /// <summary>
    /// Expands 8.3 short names and normalises separators/casing for the existing path.
    /// The path must exist; a missing path is rejected so a mistyped exclusion cannot
    /// silently protect nothing.
    /// </summary>
    public static string GetExistingCanonicalPath(string path)
    {
        var fullPath = Normalize(path);
        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
            throw new DirectoryNotFoundException("The exclusion path does not exist: " + fullPath);
        var buffer = new StringBuilder(32768);
        var length = GetLongPathName(fullPath, buffer, (uint)buffer.Capacity);
        if (length == 0)
            throw new IOException("The exclusion path could not be resolved: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        if (length >= buffer.Capacity)
            throw new PathTooLongException("The exclusion path is too long to resolve.");
        return Normalize(buffer.ToString());
    }

    internal static ExclusionSet BuildExclusions(IReadOnlyList<string> userExclusions)
    {
        var result = userExclusions.Select(Normalize).ToList();
        // A portable copy launched from a network share cannot normalize its own
        // base directory. Skip it instead of failing every scan and cleanup.
        if (TryNormalize(AppContext.BaseDirectory, out var appDirectory)) result.Add(appDirectory);
        if (TryNormalize(Path.Combine(Path.GetTempPath(), ".net"), out var tempExtraction)) result.Add(tempExtraction);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local) && TryNormalize(Path.Combine(local, ".net"), out var localExtraction))
            result.Add(localExtraction);
        return new ExclusionSet(result);
    }

    internal sealed class ExclusionSet(IEnumerable<string> normalizedPaths)
    {
        private readonly (string Path, string Prefix)[] _paths = normalizedPaths.Distinct(Comparer)
            .Select(path => (path, Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar)).ToArray();

        internal bool Contains(string path)
        {
            var normalized = Normalize(path);
            foreach (var entry in _paths)
                if (Comparer.Equals(normalized, entry.Path) || normalized.StartsWith(entry.Prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    private static string NormalizeIfPossible(string path) => TryNormalize(path, out var normalized) ? normalized : "";

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);
}
