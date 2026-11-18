using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("OSCleaner.Windows.Tests")]

namespace OSCleaner.Windows;

/// <summary>Supplies the WinRT marshaler's app-local metadata without installing or
/// registering anything. The verified file remains read-locked for this process.</summary>
internal static class WinGetMetadata
{
    internal const string FileName = "Microsoft.Management.Deployment.winmd";
    internal const int MaximumBytes = 1024 * 1024;
    private const uint ReadData = 1, ReadAttributes = 0x80, ShareRead = 1, ShareWrite = 2;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private static readonly object Gate = new();
    private static IDisposable? _processLease;

    internal static void EnsureAvailable()
    {
        lock (Gate)
        {
            if (_processLease is not null) return;
            using var resource = typeof(WinGetMetadata).Assembly.GetManifestResourceStream("OSCleaner.Windows.WinGetMetadata")
                ?? throw new IOException("The portable app is missing its bundled WinGet metadata. Extract a complete copy of ForgeSweeper again.");
            _processLease = Acquire(AppContext.BaseDirectory, resource);
        }
    }

    // The caller owns resourceStream. Returning the lease transfers ownership of
    // all held handles; fixtures can dispose it, whereas production retains it.
    internal static IDisposable Acquire(string directory, Stream resourceStream)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WinGet metadata preparation requires Windows.");
        ArgumentNullException.ThrowIfNull(resourceStream);
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("The portable app directory must be an absolute path.", nameof(directory));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var destination = Path.Combine(root, FileName);
        var bytes = ReadResource(resourceStream);
        var expectedHash = SHA256.HashData(bytes);
        var directories = new List<SafeFileHandle>();
        FileStream? file = null;
        try
        {
            // Open ancestors from the volume root downward. List-directory access
            // makes deny-delete sharing effective while checking/extracting the file.
            // Keep the handles with the file lease so a junction cannot replace its path.
            var ancestors = new Stack<string>();
            for (var current = root; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) ancestors.Push(current);
            foreach (var ancestor in ancestors)
            {
                var handle = Open(ancestor, ReadData | ReadAttributes, ShareRead | ShareWrite, BackupSemantics | OpenReparsePoint);
                directories.Add(handle);
                ValidateHandle(handle, ancestor, isDirectory: true);
            }
            try { file = OpenVerifiedWithRetry(destination, bytes.Length, expectedHash); }
            catch (FileNotFoundException)
            {
                ExtractMissing(root, destination, bytes);
                file = OpenVerifiedWithRetry(destination, bytes.Length, expectedHash);
            }
            var lease = new MetadataLease(file, directories);
            file = null;
            directories = [];
            return lease;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new IOException("WinGet metadata could not be prepared safely beside ForgeSweeper. " + error.Message +
                " Keep the matching " + FileName + " beside the app, or extract ForgeSweeper into a writable folder without symbolic links or junctions. Existing files are never overwritten.", error);
        }
        finally
        {
            file?.Dispose();
            for (var i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
        }
    }

    private static byte[] ReadResource(Stream resource)
    {
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int read;
        while ((read = resource.Read(block, 0, Math.Min(block.Length, MaximumBytes + 1 - (int)buffer.Length))) > 0)
        {
            buffer.Write(block, 0, read);
            if (buffer.Length > MaximumBytes) throw new IOException("Bundled WinGet metadata exceeds the supported size limit.");
        }
        if (buffer.Length == 0) throw new IOException("Bundled WinGet metadata is empty.");
        return buffer.ToArray();
    }

    private static void ExtractMissing(string root, string destination, byte[] bytes)
    {
        var temporary = Path.Combine(root, ".OSCleaner.WinGetMetadata." + Guid.NewGuid().ToString("N") + ".tmp");
        var owned = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                owned = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, destination, overwrite: false); owned = false; }
            catch (IOException) when (File.Exists(destination))
            {
                // Another process may have won extraction. The caller opens and
                // verifies that exact file; neither process overwrites it.
            }
        }
        finally { if (owned) File.Delete(temporary); }
    }

    private static FileStream OpenVerified(string path, int expectedLength, byte[] expectedHash)
    {
        var handle = Open(path, ReadData | ReadAttributes, ShareRead, OpenReparsePoint);
        FileStream? stream = null;
        try
        {
            ValidateHandle(handle, path, isDirectory: false);
            stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length > MaximumBytes || stream.Length != expectedLength)
                throw new IOException("The existing WinGet metadata has an unexpected size and was left unchanged.");
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), expectedHash))
                throw new IOException("The existing WinGet metadata does not match this portable app and was left unchanged.");
            stream.Position = 0;
            return stream;
        }
        catch { if (stream is not null) stream.Dispose(); else handle.Dispose(); throw; }
    }

    private static FileStream OpenVerifiedWithRetry(string path, int expectedLength, byte[] expectedHash)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return OpenVerified(path, expectedLength, expectedHash); }
            catch (IOException error) when (attempt < 15 && error.InnerException is Win32Exception { NativeErrorCode: 32 or 33 })
            {
                // A competing atomic rename can briefly hold delete access before
                // noticing that another process already created the destination.
                // Retry sharing conflicts only; content/path mismatches never retry.
                Thread.Sleep(20);
            }
        }
    }

    private static SafeFileHandle Open(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        var detail = new Win32Exception(error).Message;
        if (error == 2) throw new FileNotFoundException(detail, path);
        if (error == 3) throw new DirectoryNotFoundException(detail);
        if (error == 5) throw new UnauthorizedAccessException(detail);
        throw new IOException(detail, new Win32Exception(error));
    }

    private static void ValidateHandle(SafeFileHandle handle, string expected, bool isDirectory)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        var attributes = (FileAttributes)info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 || ((attributes & FileAttributes.Directory) != 0) != isDirectory || (attributes & FileAttributes.Device) != 0)
            throw new IOException("The metadata location is a symbolic link, junction, or unexpected file type.");
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) throw new IOException("The metadata location could not be resolved safely.");
        var resolved = path.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) resolved = @"\\" + resolved[8..];
        else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved)), Path.TrimEndingDirectorySeparator(expected), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The metadata location resolves to a different path.");
    }

    private sealed class MetadataLease(FileStream file, List<SafeFileHandle> directories) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            file.Dispose();
            for (var i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
        }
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
