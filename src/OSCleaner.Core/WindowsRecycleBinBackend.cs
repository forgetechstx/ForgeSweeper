using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace OSCleaner.Core;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsRecycleBinBackend : IRecycleBinBackend
{
    public IReadOnlyList<RecycleBinDrive> Preview()
    {
        AssertUser();
        return DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable)
            .Select(d => { try { return Read(d.Name); } catch (Exception ex) { return new RecycleBinDrive(d.Name, "", 0, 0, ex.Message); } }).ToArray();
    }

    public RecycleBinDrive Read(string root)
    {
        AssertUser();
        if (!RecycleBinEngine.ValidRoot(root)) throw new ArgumentException("A specific local drive root is required. All-drive requests are forbidden.");
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("This local drive is unavailable or unsupported.");
        var volume = new StringBuilder(128);
        if (!GetVolumeNameForVolumeMountPoint(root, volume, volume.Capacity)) throw new Win32Exception();
        var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        var hr = SHQueryRecycleBin(root, ref info);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004005));
        if (info.Items < 0 || info.Bytes < 0) throw new InvalidDataException("Windows supplied invalid Recycle Bin statistics.");
        using var identity = WindowsIdentity.GetCurrent();
        return new(root, (identity.User?.Value ?? throw new InvalidOperationException("Current user identity is unavailable.")) + "|" + volume, info.Items, info.Bytes);
    }

    public int Empty(RecycleBinDrive expected, nint parent, Action beforeNativeEntry)
    {
        AssertUser();
        if (!RecycleBinEngine.Eligible(expected)) throw new InvalidOperationException("A valid reviewed drive is required.");
        if (parent == 0) throw new InvalidOperationException("An owner window is required for Windows' deletion UI.");
        using var mutex = new Mutex(false, @"Local\OSCleaner.RecycleBin." + expected.Root[0]);
        bool held;
        try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
        if (!held) throw new InvalidOperationException("Another ForgeSweeper instance is already emptying this drive's bin.");
        try
        {
            RecycleBinEngine.AssertSame(expected, Read(expected.Root));
            beforeNativeEntry();
            // Specific drive only. Flags zero retain Windows confirmation/progress UI.
            // Never request SHERB_NOCONFIRMATION, never delete $Recycle.Bin directly.
            return SHEmptyRecycleBin(parent, expected.Root, 0);
        }
        finally { mutex.ReleaseMutex(); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertUser()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Recycle Bin cleaning requires Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is null || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Open ForgeSweeper normally, without administrator access, to inspect and empty your own Recycle Bin.");
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BinInfo { public int Size; public long Bytes; public long Items; }
    [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string root, ref BinInfo info);
    [DllImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(nint parent, string root, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder volume, int size);
}
