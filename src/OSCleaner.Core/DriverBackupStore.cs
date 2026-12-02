using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

/// <summary>Exports recovery material only. This class never installs or removes a driver.</summary>
public static class DriverBackupStore
{
    private const int MaximumFiles = 8192, MaximumEntries = 16384, MaximumDepth = 32;
    private const long MaximumBytes = 4L * 1024 * 1024 * 1024;
    private const int MaximumManifestBytes = 4 * 1024 * 1024;
    private const string ManifestName = "OSCleaner-driver-backup.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex OemInf = new(@"\Aoem[0-9]+\.inf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static DriverBackup Export(DriverDevice device, string backupRoot)
    {
        ArgumentNullException.ThrowIfNull(device);
        WindowsDriverDevices.AssertMutationEnvironment();
        ValidateInfName(device.InfName);
        var reason = DriverUpdatePolicy.GetRollbackBlockReason(device);
        if (reason is not null) throw new InvalidOperationException(reason);
        AssertCurrentDevice(device);
        var root = NormalizeBackupDirectory(backupRoot);
        using var rootLease = DirectoryLease.Acquire(root, create: true);
        var destination = Path.Combine(root, Guid.NewGuid().ToString("N"));
        using var destinationLease = DirectoryLease.Acquire(destination, create: true, exclusiveFinal: true);
        var system = GetSystemDirectoryPath();
        using var systemLease = DirectoryLease.Acquire(system, create: false);
        var originalInf = ResolveOriginalInf(device.InfName, system);
        var executable = Path.Combine(system, "pnputil.exe");
        if (!File.Exists(executable) || PathSafety.HasReparseAncestor(executable))
            throw new IOException("The trusted Windows PnPUtil executable is unavailable.");
        var info = new ProcessStartInfo
        {
            FileName = executable, WorkingDirectory = system, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("/export-driver");
        info.ArgumentList.Add(device.InfName);
        info.ArgumentList.Add(destination);
        AssertCurrentDevice(device);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new IOException("Windows did not start the driver-package export.");
        var stdout = DrainAsync(process.StandardOutput.BaseStream);
        var stderr = DrainAsync(process.StandardError.BaseStream);
        // A started Windows operation is never killed, cancelled, or timed out.
        try { process.WaitForExit(); }
        catch { WaitForCompletion(process.SafeHandle); }
        var output = stdout.GetAwaiter().GetResult();
        var error = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new IOException($"Windows could not export the installed driver package (exit code {process.ExitCode}). " +
                WindowsSystemRepairHost.DecodeOutput(error.Length == 0 ? output : error, false, (int)GetOEMCP()).Trim());
        AssertCurrentDevice(device);
        // Capture establishes the snapshot. Both mutation paths independently verify it
        // before they authorize Windows to start the requested operation.
        return CaptureExport(destination, device.InfName, originalInf);
    }

    public static bool Verify(DriverBackup backup)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || backup is null || backup.Files is null || backup.Files.Count is < 1 or > MaximumFiles) return false;
            ValidateInfName(backup.InfName);
            var directory = NormalizeBackupDirectory(backup.DirectoryPath);
            var expected = new Dictionary<string, DriverBackupFile>(StringComparer.OrdinalIgnoreCase);
            var allowedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { directory };
            long total = 0;
            foreach (var file in backup.Files)
            {
                if (file is null || file.Length < 0 || file.Length > MaximumBytes || file.Sha256 is null || file.Sha256.Length != 64 ||
                    !file.Sha256.All(Uri.IsHexDigit)) return false;
                var path = ResolveRelative(directory, file.RelativePath);
                if (string.Equals(file.RelativePath, ManifestName, StringComparison.OrdinalIgnoreCase) || !expected.TryAdd(file.RelativePath, file)) return false;
                total = checked(total + file.Length);
                if (total > MaximumBytes) return false;
                for (var parent = Path.GetDirectoryName(path); parent is not null && !PathSafety.Comparer.Equals(parent, directory); parent = Path.GetDirectoryName(parent))
                    allowedDirectories.Add(parent);
            }
            if (!ContainsReviewedInf(backup.Files, backup.InfName, backup.OriginalInf)) return false;
            using var lease = DirectoryLease.Acquire(directory, create: false);
            var actual = CaptureFiles(directory, skipManifest: true, allowedDirectories);
            if (actual.Count != expected.Count) return false;
            foreach (var file in actual)
                if (!expected.TryGetValue(file.RelativePath, out var prior) || file.Length != prior.Length ||
                    !string.Equals(file.Sha256, prior.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            var expectedManifest = ManifestBytes(backup);
            using var manifest = OpenReadChecked(Path.Combine(directory, ManifestName));
            if (manifest.Length != expectedManifest.Length) return false;
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(manifest), SHA256.HashData(expectedManifest));
        }
        catch { return false; }
    }

    /// <summary>Fixture seam: hashes a generated package tree without invoking PnPUtil.</summary>
    internal static DriverBackup CaptureExport(string directory, string infName, DriverInfIdentity originalInf)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Driver recovery packages require Windows file guards.");
        ValidateInfName(infName);
        directory = NormalizeBackupDirectory(directory);
        using var lease = DirectoryLease.Acquire(directory, create: false);
        var files = CaptureFiles(directory, skipManifest: false, allowedDirectories: null);
        ArgumentNullException.ThrowIfNull(originalInf);
        if (!ContainsReviewedInf(files, infName, originalInf))
            throw new IOException("The exported package does not match the original driver-store INF for " + infName + ".");
        if (files.Any(file => string.Equals(file.RelativePath, ManifestName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The export already contains a recovery manifest.");
        var backup = new DriverBackup(directory, infName, files, DateTime.UtcNow) { OriginalInf = originalInf };
        var bytes = ManifestBytes(backup);
        // CreateNew will not overwrite an existing file, reparse point, or link.
        using var manifest = new FileStream(Path.Combine(directory, ManifestName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        manifest.Write(bytes);
        manifest.Flush(flushToDisk: true);
        return backup;
    }

    private static IReadOnlyList<DriverBackupFile> CaptureFiles(string root, bool skipManifest, HashSet<string>? allowedDirectories)
    {
        using var directories = DirectoryLease.Acquire(root, create: false);
        var heldFiles = new List<FileStream>();
        try
        {
            var files = new List<DriverBackupFile>();
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((root, 0));
            var entries = 0;
            long total = 0;
            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++entries > MaximumEntries) throw new IOException("The recovery package contains too many entries.");
                    var path = PathSafety.Normalize(entry);
                    var relative = Path.GetRelativePath(root, path);
                    _ = ResolveRelative(root, relative);
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked files and directories are not valid recovery material.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (depth >= MaximumDepth || (allowedDirectories is not null && !allowedDirectories.Contains(path)))
                            throw new IOException("The recovery package contains an unexpected or excessively deep directory.");
                        directories.AddExisting(path);
                        pending.Push((path, depth + 1));
                        continue;
                    }
                    if (skipManifest && string.Equals(relative, ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (files.Count >= MaximumFiles) throw new IOException("The recovery package contains too many files.");
                    var stream = OpenReadChecked(path);
                    heldFiles.Add(stream); // Deny writes/deletion until the whole tree has been captured.
                    var length = stream.Length;
                    total = checked(total + length);
                    if (total > MaximumBytes) throw new IOException("The recovery package exceeds the 4 GiB safety limit.");
                    var hash = Convert.ToHexString(SHA256.HashData(stream));
                    AssertFile(stream.SafeFileHandle, path);
                    if (stream.Length != length) throw new IOException("A recovery file changed during verification.");
                    files.Add(new(relative, length, hash));
                }
            }
            return Array.AsReadOnly(files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally { foreach (var file in heldFiles) file.Dispose(); }
    }

    private static byte[] ManifestBytes(DriverBackup backup)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(backup, JsonOptions);
        if (bytes.Length > MaximumManifestBytes) throw new IOException("The recovery manifest exceeds its safety limit.");
        return bytes;
    }

    private static bool ContainsReviewedInf(IEnumerable<DriverBackupFile> files, string publishedName, DriverInfIdentity? original)
    {
        var name = original?.Name ?? publishedName; // Old manifests recorded the published basename alone.
        if (!string.Equals(Path.GetExtension(name), ".inf", StringComparison.OrdinalIgnoreCase)) return false;
        var matches = files.Where(f => string.Equals(Path.GetFileName(f.RelativePath), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && matches[0].Length > 0 &&
            (original is null || string.Equals(matches[0].Sha256, original.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static DriverInfIdentity ResolveOriginalInf(string publishedName, string systemDirectory)
    {
        ValidateInfName(publishedName);
        var published = Path.Combine(Path.GetDirectoryName(systemDirectory)!, "INF", publishedName);
        using var publishedDirectory = DirectoryLease.Acquire(Path.GetDirectoryName(published)!, create: false);
        using var publishedFile = OpenReadChecked(published, systemInf: true);
        var buffer = new StringBuilder(32768);
        if (!SetupGetInfDriverStoreLocation(published, 0, 0, buffer, (uint)buffer.Capacity, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not resolve the reviewed INF to its driver package.");
        var original = PathSafety.Normalize(buffer.ToString());
        if (!PathSafety.IsWithin(original, Path.Combine(systemDirectory, "DriverStore", "FileRepository")) ||
            !string.Equals(Path.GetExtension(original), ".inf", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The original INF could not be verified in the Windows driver store.");
        using var storeDirectory = DirectoryLease.Acquire(Path.GetDirectoryName(original)!, create: false);
        using var storeFile = OpenReadChecked(original, systemInf: true);
        var digest = SHA256.HashData(storeFile);
        if (publishedFile.Length == 0 || publishedFile.Length != storeFile.Length ||
            !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(publishedFile)))
            throw new IOException("The published INF differs from the package resolved by Windows.");
        return new(Path.GetFileName(original), Convert.ToHexString(digest));
    }

    private static void ValidateInfName(string inf)
    {
        if (string.IsNullOrEmpty(inf) || inf.Length > 64 || !OemInf.IsMatch(inf))
            throw new InvalidOperationException("Only a verified published OEM INF filename can be exported.");
    }

    private static string NormalizeBackupDirectory(string directory)
    {
        var normalized = PathSafety.Normalize(directory);
        if (PathSafety.Comparer.Equals(normalized, Path.GetPathRoot(normalized)))
            throw new IOException("A dedicated recovery folder is required.");
        return normalized;
    }

    private static string ResolveRelative(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.IndexOfAny([':', '\0', '/']) >= 0 ||
            relative.Split('\\').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new IOException("The recovery manifest contains an invalid relative path.");
        var result = PathSafety.Normalize(Path.Combine(root, relative));
        if (PathSafety.Comparer.Equals(result, root) || !PathSafety.IsWithin(result, root)) throw new IOException("A recovery path escapes its folder.");
        return result;
    }

    private static void AssertCurrentDevice(DriverDevice expected)
    {
        var inventory = WindowsDriverDevices.Inventory();
        var matches = inventory.Devices.Where(device => string.Equals(device.InstanceId, expected.InstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!inventory.Complete || matches.Length != 1 || !DriverUpdatePolicy.SameDevice(expected, matches[0]) ||
            DriverUpdatePolicy.GetRollbackBlockReason(matches[0]) is not null)
            throw new InvalidOperationException("The reviewed device or driver changed. Scan and review the update again.");
    }

    private static string GetSystemDirectoryPath()
    {
        var buffer = new StringBuilder(32768);
        var length = GetSystemDirectory(buffer, (uint)buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        var path = PathSafety.Normalize(buffer.ToString());
        if (!string.Equals(Path.GetFileName(path), "System32", StringComparison.OrdinalIgnoreCase))
            throw new IOException("A native Windows System32 directory is required.");
        return path;
    }

    private static async Task<byte[]> DrainAsync(Stream stream)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0) break;
                var count = Math.Min(read, 65536 - (int)kept.Length);
                if (count > 0) kept.Write(buffer, 0, count);
            }
        }
        catch { try { stream.Dispose(); } catch { } }
        return kept.ToArray();
    }

    private static void WaitForCompletion(SafeProcessHandle handle)
    {
        while (true)
        {
            if (WaitForSingleObject(handle, uint.MaxValue) == 0) return;
            if (GetExitCodeProcess(handle, out var code) && code != 259) return;
            Thread.Sleep(250);
        }
    }

    private static FileStream OpenReadChecked(string path, bool systemInf = false)
    {
        var handle = CreateFile(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero); // GENERIC_READ, SHARE_READ, OPEN_REPARSE_POINT
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "The recovery file could not be held for verification.");
            AssertFile(handle, path, systemInf);
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    private static void AssertFile(SafeFileHandle handle, string path, bool systemInf = false)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        // Windows can hard-link its own two INF copies. Exported recovery files
        // still require a single link. All handles must resolve to the expected path.
        if ((info.Attributes & ((uint)FileAttributes.Directory | (uint)FileAttributes.ReparsePoint)) != 0 || (!systemInf && info.NumberOfLinks != 1))
            throw new IOException("Recovery files must be regular files with exactly one link.");
        AssertFinalPath(handle, path);
    }

    private static void AssertFinalPath(SafeFileHandle handle, string expected)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        var actual = buffer.ToString();
        if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
        if (!PathSafety.Comparer.Equals(PathSafety.Normalize(actual), PathSafety.Normalize(expected)))
            throw new IOException("A recovery path resolved to a different location.");
    }

    private sealed class DirectoryLease : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        public static DirectoryLease Acquire(string directory, bool create, bool exclusiveFinal = false)
        {
            var lease = new DirectoryLease();
            try
            {
                var ancestors = new Stack<string>();
                for (var current = PathSafety.Normalize(directory); current is not null; current = Path.GetDirectoryName(current))
                    ancestors.Push(current);
                if (ancestors.Count > 128) throw new IOException("The recovery path has too many components.");
                while (ancestors.Count > 0)
                {
                    var current = ancestors.Pop();
                    var isFinal = ancestors.Count == 0;
                    if (create && ((exclusiveFinal && isFinal) || !Directory.Exists(current)))
                    {
                        if (!CreateDirectory(current, IntPtr.Zero))
                        {
                            var error = Marshal.GetLastWin32Error();
                            if (error != 183 || (exclusiveFinal && isFinal)) throw new Win32Exception(error, "The recovery folder could not be created safely.");
                        }
                    }
                    lease.AddExisting(current);
                }
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        public void AddExisting(string directory)
        {
            // FILE_LIST_DIRECTORY prevents ordinary rename/delete while each
            // ancestor is held; metadata-only handles do not provide that guard.
            var handle = CreateFile(directory, 0x81, 3, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            _handles.Add(handle);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.Directory) == 0 || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                throw new IOException("Recovery paths must not contain symbolic links or junctions.");
            AssertFinalPath(handle, directory);
        }

        public void Dispose() { for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose(); _handles.Clear(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, nint security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetSystemDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSystemDirectory(StringBuilder path, uint length);
    [DllImport("setupapi.dll", EntryPoint = "SetupGetInfDriverStoreLocationW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupGetInfDriverStoreLocation(string fileName, nint alternatePlatform, nint locale, StringBuilder buffer, uint size, out uint required);
    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetOEMCP();
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
