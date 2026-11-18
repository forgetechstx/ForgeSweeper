using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

/// <summary>
/// Holds the main database and every directory component against rename/deletion.
/// SQLite owns sidecar creation, locking and deletion; sidecar probes reject static
/// links but do not promise protection against a hostile concurrent file replacement.
/// Dispose the SQLite connection before disposing this guard.
/// </summary>
public sealed class BrowserDatabaseGuard : IDisposable
{
    private const uint ReadAttributes = 0x80, ReadDataOrListDirectory = 1, ShareReadWrite = 3, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private readonly BrowserProfile _profile;
    private readonly BrowserDataKind _kind;
    private readonly IReadOnlyList<string> _exclusions;
    private readonly List<SafeFileHandle> _directories = [];
    private SafeFileHandle? _database;
    private bool _disposed;

    private BrowserDatabaseGuard(BrowserProfile profile, BrowserDataKind kind, IReadOnlyList<string> excludedPaths)
    {
        _profile = profile with { ProcessNames = profile.ProcessNames.ToArray() };
        _kind = kind;
        _exclusions = PathSafety.BuildExclusions(excludedPaths);
        DatabasePath = PathSafety.Normalize(BrowserProfileCatalog.GetDatabasePath(_profile, kind));
    }

    public string DatabasePath { get; }

    public static BrowserDatabaseGuard Acquire(BrowserProfile profile, BrowserDataKind kind,
        IReadOnlyList<string> excludedPaths, bool forWrite)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(excludedPaths);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Browser cleanup is supported on Windows only.");
        if (profile.ProcessNames is null || profile.ProcessNames.Length == 0 ||
            profile.ProcessNames.Any(name => string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\\', '/', ':']) >= 0))
            throw new ArgumentException("Browser process identity is required.", nameof(profile));
        // Both operations require the same guards. The flag documents the caller's intent;
        // it never relaxes link, exclusion, browser-state or identity validation for scans.
        _ = forWrite;
        var guard = new BrowserDatabaseGuard(profile, kind, excludedPaths);
        try
        {
            guard.AssertBrowserClosed();
            var ancestors = new Stack<string>();
            for (var current = Path.GetDirectoryName(guard.DatabasePath); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                ancestors.Push(current);
            foreach (var ancestor in ancestors)
            {
                var directory = Open(ancestor, BackupSemantics | OpenReparsePoint, holdLocation: true);
                guard._directories.Add(directory);
                var info = ReadInfo(directory);
                if ((info.Attributes & (uint)FileAttributes.Directory) == 0 || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Browser locations containing symbolic links or junctions are skipped.");
                AssertFinalPath(directory, ancestor);
            }
            guard._database = Open(guard.DatabasePath, OpenReparsePoint, holdLocation: true);
            AssertRegularSingleLink(guard._database);
            AssertFinalPath(guard._database, guard.DatabasePath);
            guard.AssertSafeFiles();
            guard.AssertBrowserClosed();
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    /// <summary>Recheck before SQLite open, after acquiring its write lock and before commit.</summary>
    public void AssertSafeFiles()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_database is null) throw new InvalidOperationException("The browser database has not been acquired.");
        var root = PathSafety.Normalize(_profile.RootPath);
        if (!PathSafety.IsValidCleanupRoot(root) || !PathSafety.IsWithin(DatabasePath, root) ||
            !PathSafety.Comparer.Equals(DatabasePath, PathSafety.Normalize(BrowserProfileCatalog.GetDatabasePath(_profile, _kind))))
            throw new InvalidOperationException("The browser database location changed. Scan again.");
        AssertRegularSingleLink(_database);
        AssertFinalPath(_database, DatabasePath);
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm", DatabasePath + "-journal" })
        {
            if (PathSafety.IsExcluded(path, _exclusions))
                throw new InvalidOperationException("This browser database or one of its journal files is excluded.");
            if (PathSafety.Comparer.Equals(path, DatabasePath)) continue;
            try
            {
                using var sidecar = Open(path, OpenReparsePoint);
                AssertRegularSingleLink(sidecar);
                AssertFinalPath(sidecar, path);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public void AssertBrowserClosed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var name in _profile.ProcessNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            { throw new InvalidOperationException("The browser's running state could not be verified. No browser data was changed.", ex); }
            var running = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
            if (running) throw new InvalidOperationException($"Close {_profile.BrowserName}, including its background processes, then scan again.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _database?.Dispose();
        for (var i = _directories.Count - 1; i >= 0; --i) _directories[i].Dispose();
        _directories.Clear();
    }

    private static SafeFileHandle Open(string path, uint flags, bool holdLocation = false)
    {
        // Metadata-only handles do not enforce a deny-delete share. Request read
        // data (or list-directory) access on held handles so rename and removal
        // cannot replace the database or any ancestor while SQLite is using it.
        var access = ReadAttributes | (holdLocation ? ReadDataOrListDirectory : 0);
        var handle = CreateFile(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        ThrowError(error);
        throw new IOException("The browser database could not be opened.");
    }

    private static void AssertRegularSingleLink(SafeFileHandle handle)
    {
        var info = ReadInfo(handle);
        if ((info.Attributes & ((uint)FileAttributes.Directory | (uint)FileAttributes.ReparsePoint)) != 0 || info.NumberOfLinks != 1)
            throw new InvalidOperationException("Browser databases and journal files must be regular files without symbolic links or hard links.");
    }
    private static ByHandleFileInformation ReadInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) ThrowError(Marshal.GetLastWin32Error());
        return info;
    }
    private static void AssertFinalPath(SafeFileHandle handle, string expected)
    {
        var resolved = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0) ThrowError(Marshal.GetLastWin32Error());
        if (length >= resolved.Capacity) throw new IOException("The browser path is too long to verify.");
        var path = resolved.ToString();
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (!PathSafety.Comparer.Equals(PathSafety.Normalize(path), PathSafety.Normalize(expected)))
            throw new InvalidOperationException("The browser file's resolved location differs from its selected path.");
    }
    private static void ThrowError(int error)
    {
        var message = new Win32Exception(error).Message;
        if (error == 2) throw new FileNotFoundException(message);
        if (error == 3) throw new DirectoryNotFoundException(message);
        if (error == 5) throw new UnauthorizedAccessException(message);
        throw new IOException(message, new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
