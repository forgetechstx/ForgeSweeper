using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

/// <summary>
/// Owns one Windows 11 process-state-change object. Closing its sole, noninherited
/// handle reverses this object's freeze, including when the owning process dies.
/// Does not implement app eligibility policy; callers must validate that separately.
/// Native API declarations: https://github.com/winsiderss/phnt/blob/master/ntpsapi.h
/// Lifetime semantics: https://windows-internals.com/thread-and-process-state-change/
/// </summary>
public sealed class WindowsProcessPauseLease : IDisposable
{
    // NtCreateProcessStateChange requires PROCESS_SET_INFORMATION; suspend/resume and
    // identity queries are the only other accesses this lease needs.
    private const uint ProcessRights = 0x100000 | 0x1000 | 0x0800 | 0x0200;
    private static readonly string? CapabilityError = DetectCapabilityError();
    private readonly object _gate = new();
    private readonly SafeProcessHandle _process;
    private readonly SafeStateChangeHandle _state;
    private bool _disposed;

    private WindowsProcessPauseLease(SafeProcessHandle process, SafeStateChangeHandle state)
    {
        _process = process;
        _state = state;
    }

    public static bool IsSupported => CapabilityError is null;
    public static string? UnavailableReason => CapabilityError;

    /// <summary>
    /// Acquires process identity and pause rights on the same held handle before
    /// changing any state. The PID alone is never trusted because it can be reused.
    /// </summary>
    internal static WindowsProcessPauseLease Acquire(int pid, long expectedStartTimeUtcTicks, string expectedExecutablePath)
    {
        if (!IsSupported) throw new PlatformNotSupportedException(UnavailableReason);
        if (pid <= 0 || pid == Environment.ProcessId) throw new ArgumentException("ForgeSweeper cannot pause itself or a reserved process.", nameof(pid));
        if (expectedStartTimeUtcTicks <= 0 || expectedStartTimeUtcTicks > DateTime.MaxValue.Ticks)
            throw new ArgumentOutOfRangeException(nameof(expectedStartTimeUtcTicks));
        if (string.IsNullOrWhiteSpace(expectedExecutablePath) || !Path.IsPathFullyQualified(expectedExecutablePath))
            throw new ArgumentException("A verified absolute executable path is required.", nameof(expectedExecutablePath));

        var process = OpenProcess(ProcessRights, false, pid);
        SafeStateChangeHandle? state = null;
        try
        {
            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not grant permission to pause this app.");
            if (!GetProcessTimes(process, out var created, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var path = new StringBuilder(32768); var length = (uint)path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (DateTime.FromFileTimeUtc(created).Ticks != expectedStartTimeUtcTicks ||
                !string.Equals(Path.GetFullPath(path.ToString()), Path.GetFullPath(expectedExecutablePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected process changed. Refresh the app list and select it again.");
            if (WaitForSingleObject(process, 0) != 0x102) throw new InvalidOperationException("The selected app has already exited.");

            var status = NtCreateProcessStateChange(out var createdState, 1, IntPtr.Zero, process, 0);
            state = createdState;
            CheckStatus(status, "create a recoverable pause");
            CheckStatus(NtChangeProcessState(state, process, 0, IntPtr.Zero, 0, 0), "pause this app");
            return new WindowsProcessPauseLease(process, state);
        }
        catch
        {
            // Even a failed transition must relinquish any partially applied freeze.
            state?.Dispose();
            process.Dispose();
            throw;
        }
    }

    public bool HasExited
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return true;
                var result = WaitForSingleObject(_process, 0);
                // An indeterminate handle state must release the pause, not bring
                // down the recovery thread and leave a target frozen.
                return result != 0x102;
            }
        }
    }

    /// <summary>Releases only this lease's suspension; it never resumes another owner's lease.</summary>
    public void Resume() => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // Close state before target. Kernel object destruction balances our freeze.
            _state.Dispose();
            _process.Dispose();
        }
    }

    private static string? DetectCapabilityError()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return "Recoverable app pausing requires Windows 11 or newer. Monitoring remains available.";
        if (!NativeLibrary.TryLoad("ntdll.dll", typeof(WindowsProcessPauseLease).Assembly, DllImportSearchPath.System32, out var library))
            return "Windows does not expose recoverable process pausing on this system.";
        try
        {
            return NativeLibrary.TryGetExport(library, "NtCreateProcessStateChange", out _) &&
                NativeLibrary.TryGetExport(library, "NtChangeProcessState", out _)
                ? null : "Windows does not expose recoverable process pausing on this system.";
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void CheckStatus(int status, string action)
    {
        if (status < 0) throw new Win32Exception((int)RtlNtStatusToDosError(status), $"Windows could not {action} (0x{status:X8}).");
    }

    private sealed class SafeStateChangeHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeStateChangeHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateProcessStateChange(out SafeStateChangeHandle state, uint access, IntPtr attributes, SafeProcessHandle process, uint reserved);
    [DllImport("ntdll.dll")]
    private static extern int NtChangeProcessState(SafeStateChangeHandle state, SafeProcessHandle process, uint change, IntPtr extra, nuint extraLength, uint reserved);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
