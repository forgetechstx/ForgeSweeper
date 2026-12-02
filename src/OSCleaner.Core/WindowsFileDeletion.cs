using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

internal static class WindowsFileDeletion
{
    private const uint ReadAttributes = 0x80, ReadData = 1, DeleteAccess = 0x10000, ShareRead = 1, ShareWrite = 2;
    private const uint OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

    internal static FileCandidate? CaptureCandidate(string targetId, string category, string fullPath, string rootPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Cleanup is supported on Windows only.");
        var path = PathSafety.Normalize(fullPath);
        // Read-data access makes deny-write/delete sharing effective. No content is read.
        // Identity, size and timestamps all describe this one held file, not separate path lookups.
        using var file = Open(path, ReadAttributes | ReadData, ShareRead, OpenReparsePoint);
        var info = ReadInfo(file);
        AssertRegularFile(info);
        if (info.NumberOfLinks > 1) return null;
        AssertFinalPath(file, path);
        if (PathSafety.HasReparseAncestor(path))
            throw new IOException("A cleanup location contains a symbolic link or junction.");
        var identity = ReadIdentity(file);
        return new(targetId, category, path, rootPath, Length(info), FromFileTime(info.LastWriteTime),
            FromFileTime(info.CreationTime), identity);
    }

    internal static void DeleteUnchanged(FileCandidate candidate)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Cleanup is supported on Windows only.");
        if (candidate.Identity is null || (candidate.Identity.FileIdLow == 0 && candidate.Identity.FileIdHigh == 0))
            throw new InvalidOperationException("The scan has no verified file identity. Scan again.");
        var path = PathSafety.Normalize(candidate.FullPath);
        var heldDirectories = new List<SafeFileHandle>();
        try
        {
            var ancestors = new Stack<string>();
            for (var directory = Path.GetDirectoryName(path); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
                ancestors.Push(directory);
            foreach (var ancestor in ancestors)
            {
                var directoryHandle = Open(ancestor, ReadAttributes, ShareRead | ShareWrite, BackupSemantics | OpenReparsePoint);
                heldDirectories.Add(directoryHandle);
                var info = ReadInfo(directoryHandle);
                if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || (info.Attributes & (uint)FileAttributes.Directory) == 0)
                    throw new InvalidOperationException("A directory was replaced or is a symbolic link. Scan again.");
            }
            // No sharing for write/delete: the candidate cannot change while checked and deleted.
            using var file = Open(path, ReadAttributes | DeleteAccess, ShareRead, OpenReparsePoint);
            var fileInfo = ReadInfo(file);
            AssertRegularFile(fileInfo);
            AssertFinalPath(file, path);
            if (ReadIdentity(file) != candidate.Identity)
                throw new InvalidOperationException("A different file replaced the scanned file. Scan again.");
            if (Length(fileInfo) != candidate.SizeBytes || FromFileTime(fileInfo.LastWriteTime) != candidate.LastWriteUtc ||
                FromFileTime(fileInfo.CreationTime) != candidate.CreationUtc)
                throw new InvalidOperationException("The file changed after scanning and was left in place. Scan again.");
            // Removing one name of a multi-link file does not reclaim its storage and
            // can make a protected file appear deleted while it remains reachable.
            if (fileInfo.NumberOfLinks > 1)
                throw new InvalidOperationException("This file has multiple hard links. Deleting this name would not reclaim its storage, so it was left in place.");
            var disposition = new FileDispositionInfo { DeleteFile = true };
            if (!SetFileInformationByHandle(file, 4, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>())) ThrowLastError();
        }
        finally
        {
            for (var i = heldDirectories.Count - 1; i >= 0; --i) heldDirectories[i].Dispose();
        }
    }

    private static long Length(ByHandleFileInformation info) => ((long)info.SizeHigh << 32) | info.SizeLow;

    private static void AssertRegularFile(ByHandleFileInformation info)
    {
        if ((info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0)
            throw new IOException("The cleanup file is a directory or symbolic link. Scan again.");
    }

    private static void AssertFinalPath(SafeFileHandle file, string expected)
    {
        var finalPathBuffer = new StringBuilder(32768);
        var count = GetFinalPathNameByHandle(file, finalPathBuffer, (uint)finalPathBuffer.Capacity, 0);
        if (count == 0) ThrowLastError();
        if (count >= finalPathBuffer.Capacity) throw new IOException("The file's resolved location is too long to verify.");
        var finalPath = finalPathBuffer.ToString();
        if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath[4..];
        if (!PathSafety.Comparer.Equals(PathSafety.Normalize(finalPath), expected))
            throw new IOException("The file's resolved location changed. Scan again.");
    }

    private static CleanupFileIdentity ReadIdentity(SafeFileHandle file)
    {
        // FileIdInfo (18) returns the full identifier, including on ReFS. The older
        // BY_HANDLE_FILE_INFORMATION file index is only 64 bits and is not a fallback.
        if (!GetFileInformationByHandleEx(file, 18, out var info, (uint)Marshal.SizeOf<FileIdInfo>())) ThrowLastError();
        if (info.FileIdLow == 0 && info.FileIdHigh == 0)
            throw new IOException("The filesystem did not supply a usable file identity.");
        return new(info.VolumeSerialNumber, info.FileIdLow, info.FileIdHigh);
    }

    private static SafeFileHandle Open(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        ThrowError(error);
        throw new IOException("Could not open the file.");
    }

    private static ByHandleFileInformation ReadInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) ThrowLastError();
        return info;
    }

    private static DateTime FromFileTime(System.Runtime.InteropServices.ComTypes.FILETIME value) =>
        DateTime.FromFileTimeUtc(((long)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime);

    private static void ThrowLastError() => ThrowError(Marshal.GetLastWin32Error());

    private static void ThrowError(int error)
    {
        var message = new Win32Exception(error).Message;
        if (error == 5) throw new UnauthorizedAccessException(message);
        if (error == 2) throw new FileNotFoundException(message);
        if (error == 3) throw new DirectoryNotFoundException(message);
        throw new IOException(message, new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { [MarshalAs(UnmanagedType.U1)] public bool DeleteFile; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber, FileIdLow, FileIdHigh;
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
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdInfo info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref FileDispositionInfo info, uint size);
}
