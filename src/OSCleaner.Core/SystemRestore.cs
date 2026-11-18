using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OSCleaner.Core;

/// <summary>Creates a Windows System Restore checkpoint before a system-changing action.</summary>
public interface ISystemRestore
{
    /// <summary>Returns null on success, or a human-readable reason the checkpoint was not created.</summary>
    string? TryCreate(string description);
}

/// <summary>Used by tests and focused read-only workspaces.</summary>
public sealed class NoSystemRestore : ISystemRestore
{
    public string? TryCreate(string description) => null;
}

public sealed class WindowsSystemRestore : ISystemRestore
{
    private const uint BeginSystemChange = 100;
    private const uint ModifySettings = 12;

    public string? TryCreate(string description)
    {
        if (!OperatingSystem.IsWindows()) return "System restore points are available on Windows only.";
        if (string.IsNullOrWhiteSpace(description)) description = "ForgeSweeper system change";
        var info = new RestorePointInfo
        {
            EventType = BeginSystemChange,
            RestorePointType = ModifySettings,
            SequenceNumber = 0,
            // RESTOREPOINTINFO.szDescription is 256 characters including the terminator.
            Description = description.Length > 255 ? description[..255] : description
        };
        var status = new StateManagerStatus();
        if (!SRSetRestorePoint(ref info, ref status))
            return "Windows could not create a system restore point: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
        if (status.Status != 0)
            return "Windows rejected the system restore point (status " + status.Status + ").";
        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RestorePointInfo
    {
        public uint EventType;
        public uint RestorePointType;
        public long SequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StateManagerStatus
    {
        public uint Status;
        public long SequenceNumber;
    }

    [DllImport("srclient.dll", EntryPoint = "SRSetRestorePointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SRSetRestorePoint(ref RestorePointInfo restorePoint, ref StateManagerStatus status);
}
