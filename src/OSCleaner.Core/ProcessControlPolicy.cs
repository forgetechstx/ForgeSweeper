using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

public sealed record ProcessControlEligibility(int ProcessId, string Name, string ExecutablePath,
    long StartTimeUtcTicks, bool CanPause, string? BlockReason);

/// <summary>
/// Conservative, read-only eligibility checks. This class never changes process state.
/// Eligibility is point-in-time: a controller must also compare the creation time and
/// executable path of its held process handle immediately before pausing that handle.
/// </summary>
public static class ProcessControlPolicy
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const uint ProtectionLevelNone = 0xfffffffe;
    private const uint WaitTimeout = 258;

    // Supplement the OS token/protection checks. This intentionally errs toward
    // leaving system, security, development-host and remote-access dependencies running.
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OSCleaner", "ForgeSweeper", "System", "Registry", "Idle", "Memory Compression", "Secure System",
        "explorer", "dwm", "winlogon", "wininit", "csrss", "smss", "lsass", "lsaiso",
        "services", "svchost", "fontdrvhost", "sihost", "taskhostw", "runtimebroker",
        "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchindexer",
        "applicationframehost", "securityhealthservice", "securityhealthsystray",
        "msmpeng", "mssense", "nissrv", "smartscreen", "sgrmbroker", "audiodg",
        "spoolsv", "wmiprvse", "dllhost", "taskmgr", "resmon", "procexp", "procexp64",
        "codex", "codex-desktop", "codex-computer-use", "chatgpt", "openai",
        "windowsterminal", "openconsole", "conhost", "powershell", "pwsh", "cmd",
        "anydesk", "teamviewer", "teamviewer_service", "rustdesk", "meshagent",
        "screenconnect.clientservice", "screenconnect.windowsclient", "ateraagent",
        "tailscale", "tailscaled", "mstsc", "msrdc", "vncserver", "winvnc", "tvnserver",
        "parsecd", "parsec", "sunshine", "moonlight", "remoting_host",
        "avp", "avpui", "ekrn", "egui", "eguiProxy", "mbamservice", "mbamtray",
        "avgsvc", "avgui", "avastsvc", "avastui", "bdservicehost", "bdagent",
        "ccsvchst", "smc", "smcgui", "rtvscan", "csfalconservice", "sentinelagent",
        "sentinelservicehost", "cylancesvc", "cylanceui", "xagt", "cbdefense",
        "sophoshealth", "sophosui", "sophosinterceptx", "msiexec", "trustedinstaller"
    };

    private static readonly string[] ProtectedPathFragments =
    [
        "\\Windows Defender\\", "\\Microsoft Defender\\", "\\Microsoft Security Client\\",
        "\\Windows Defender Advanced Threat Protection\\", "\\Microsoft\\EdgeWebView\\",
        "\\AnyDesk\\", "\\TeamViewer\\", "\\RustDesk\\", "\\Atera Networks\\",
        "\\ScreenConnect Client", "\\ConnectWise\\", "\\ConnectWise Control",
        "\\Splashtop\\", "\\Splashtop Inc\\", "\\LogMeIn\\", "\\GoTo\\",
        "\\Mesh Agent\\", "\\MeshCentral\\", "\\Tailscale\\", "\\RealVNC\\",
        "\\TightVNC\\", "\\UltraVNC\\", "\\Remote Utilities", "\\Parsec\\",
        "\\Sunshine\\", "\\Chrome Remote Desktop\\", "\\Google\\Chrome Remote Desktop\\",
        "\\CrowdStrike\\", "\\SentinelOne\\", "\\Cylance\\", "\\CarbonBlack\\",
        "\\Carbon Black\\", "\\Palo Alto Networks\\", "\\FireEye\\", "\\Sophos\\",
        "\\ESET\\", "\\Bitdefender", "\\Kaspersky", "\\Malwarebytes\\", "\\Avast Software\\",
        "\\AVG\\", "\\Norton", "\\Symantec\\", "\\McAfee\\", "\\Trend Micro\\",
        "\\Fortinet\\", "\\Cisco\\", "\\Zscaler\\", "\\CheckPoint\\",
        "\\WindowsApps\\Microsoft.", "\\WindowsApps\\OpenAI.", "\\OpenAI\\",
        "\\Codex\\", "\\ChatGPT\\"
    ];

    // Retain legacy names so old and renamed copies cannot pause each other.
    internal static bool IsProtectedProcessName(string name) => ProtectedNames.Contains(name) ||
        name.StartsWith("OSCleaner", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ForgeSweeper", StringComparison.OrdinalIgnoreCase);

    public static ProcessControlEligibility Inspect(int pid, long? expectedStartTimeUtcTicks = null) => InspectCore(pid, expectedStartTimeUtcTicks, () => AncestorIdentities.Value, GetServiceProcessIds);

    // Captured on first use (application start), so a later PID reuse cannot make an
    // unrelated process look like the process that launched ForgeSweeper.
    private static readonly Lazy<HashSet<(int Pid, long Ticks)>> AncestorIdentities = new(GetAncestorIdentities);

    internal static Func<int, long?, ProcessControlEligibility> MonitorInspector()
    {
        var ancestors = new Lazy<HashSet<(int Pid, long Ticks)>>(GetAncestorIdentities);
        var services = new Lazy<HashSet<uint>>(GetServiceProcessIds);
        return (pid, started) => InspectCore(pid, started, () => ancestors.Value, () => services.Value);
    }

    private static ProcessControlEligibility InspectCore(int pid, long? expectedStartTimeUtcTicks, Func<HashSet<(int Pid, long Ticks)>> ancestors, Func<HashSet<uint>> services)
    {
        var result = new ProcessControlEligibility(pid, "Process " + pid, "", 0, false, null);
        ProcessControlEligibility Block(string reason) => result with { CanPause = false, BlockReason = reason };
        if (!OperatingSystem.IsWindows()) return Block("App pausing is available only on Windows.");
        if (pid <= 4 || pid == Environment.ProcessId) return Block("Windows and ForgeSweeper must remain running.");
        try
        {
            using var process = OpenProcess(QueryLimitedInformation | Synchronize, false, (uint)pid);
            if (process.IsInvalid) return Block("The process cannot be inspected or has already exited.");
            if (WaitForSingleObject(process, 0) != WaitTimeout) return Block("The process has exited or its state cannot be verified.");
            if (!GetProcessTimes(process, out var created, out _, out _, out _)) ThrowLastError();
            var startedTicks = DateTime.FromFileTimeUtc(created).Ticks;
            var image = new StringBuilder(32768);
            var imageLength = (uint)image.Capacity;
            if (!QueryFullProcessImageName(process, 0, image, ref imageLength)) ThrowLastError();
            var executable = Path.GetFullPath(image.ToString());
            result = result with { Name = Path.GetFileNameWithoutExtension(executable), ExecutablePath = executable, StartTimeUtcTicks = startedTicks };

            if (expectedStartTimeUtcTicks.HasValue && expectedStartTimeUtcTicks.Value != startedTicks)
                return Block("This process has changed since it was listed. Refresh the monitor.");
            if (IsProtectedProcessName(result.Name))
                return Block("This system, security, remote-access or ForgeSweeper dependency is protected.");
            // A renamed copy keeps its original image name/version metadata. That is a
            // heuristic, but it catches the trivial "copy pwsh.exe to foo.exe" bypass.
            if (HasProtectedImageIdentity(executable))
                return Block("This application identifies itself as a protected system, security or remote-access tool.");
            if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal))
                return Block("The application's local executable path could not be verified.");
            if (IsInDirectory(executable, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
                ProtectedPathFragments.Any(fragment => executable.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
                return Block("Windows, security and remote-access components are protected.");
            if (string.Equals(executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return Block("Other copies of ForgeSweeper and its helpers must remain running.");
            if (!IsProcessCritical(process, out var critical)) ThrowLastError();
            if (critical) return Block("Windows identifies this as a critical process.");
            if (!GetProcessInformation(process, 7, out var protection, sizeof(uint))) ThrowLastError();
            if (protection != ProtectionLevelNone) return Block("Protected processes cannot be paused.");

            using var currentProcess = OpenProcess(QueryLimitedInformation, false, (uint)Environment.ProcessId);
            if (currentProcess.IsInvalid) ThrowLastError();
            if (!OpenProcessToken(process, TokenQuery, out var token)) ThrowLastError();
            using (token)
            {
                if (!OpenProcessToken(currentProcess, TokenQuery, out var currentToken)) ThrowLastError();
                using (currentToken)
                {
                    if (!SameTokenUser(token, currentToken)) return Block("Only applications owned by your current Windows account can be paused.");
                    if (TokenDword(token, 12) == 0 || TokenDword(token, 12) != TokenDword(currentToken, 12))
                        return Block("Only applications in your current desktop session can be paused.");
                }
                if (TokenDword(token, 20) != 0) return Block("Administrator-elevated applications are protected.");
                if (TokenDword(token, 26) != 0) return Block("Accessibility and UI-access applications are protected.");
                if (TokenDword(token, 29) != 0) return Block("Sandboxed and packaged application processes are protected.");
                var groups = TokenGroupSids(token);
                if (groups.Contains("S-1-5-6") || groups.Contains("S-1-5-3"))
                    return Block("Windows services and scheduled-task processes are protected.");
                if (!groups.Contains("S-1-5-4") && !groups.Contains("S-1-5-14"))
                    return Block("This process is not part of an interactive desktop logon.");
            }
            if (ancestors().Any(a => a.Pid == pid && (a.Ticks == 0 || a.Ticks == startedTicks)))
                return Block("This process started ForgeSweeper and must remain running.");
            if (services().Contains((uint)pid)) return Block("This process hosts a Windows service and cannot be paused.");
            if (WaitForSingleObject(process, 0) != WaitTimeout) return Block("The process exited while it was being inspected.");
            return result with { CanPause = true, BlockReason = null };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or
            IOException or UnauthorizedAccessException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return Block("Windows could not verify all safety checks for this process.");
        }
    }

    private static bool IsInDirectory(string path, string directory) => !string.IsNullOrWhiteSpace(directory) &&
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool SameTokenUser(SafeFileHandle left, SafeFileHandle right)
    {
        var leftInfo = TokenBuffer(left, 1);
        try
        {
            var rightInfo = TokenBuffer(right, 1);
            try { return EqualSid(Marshal.ReadIntPtr(leftInfo), Marshal.ReadIntPtr(rightInfo)); }
            finally { Marshal.FreeHGlobal(rightInfo); }
        }
        finally { Marshal.FreeHGlobal(leftInfo); }
    }

    private static uint TokenDword(SafeFileHandle token, int informationClass)
    {
        if (!GetTokenInformationDword(token, informationClass, out var value, sizeof(uint), out _)) ThrowLastError();
        return value;
    }

    private static IntPtr TokenBuffer(SafeFileHandle token, int informationClass)
    {
        _ = GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out var size);
        if (size == 0 || size > 1024 * 1024) throw new InvalidOperationException("Invalid token metadata.");
        var buffer = Marshal.AllocHGlobal((int)size);
        if (GetTokenInformation(token, informationClass, buffer, size, out _)) return buffer;
        var error = Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(buffer);
        throw new Win32Exception(error);
    }

    private static HashSet<string> TokenGroupSids(SafeFileHandle token)
    {
        var buffer = TokenBuffer(token, 2);
        try
        {
            var count = Marshal.ReadInt32(buffer);
            if (count < 0 || count > 4096) throw new InvalidOperationException("Invalid group metadata.");
            var result = new HashSet<string>(StringComparer.Ordinal);
            var offset = IntPtr.Size == 8 ? 8 : 4;
            var stride = IntPtr.Size == 8 ? 16 : 8;
            for (var i = 0; i < count; ++i)
            {
                var sid = Marshal.ReadIntPtr(buffer, offset + i * stride);
                if (!ConvertSidToStringSid(sid, out var text)) ThrowLastError();
                try { result.Add(Marshal.PtrToStringUni(text) ?? throw new InvalidOperationException("Invalid SID.")); }
                finally { LocalFree(text); }
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool HasProtectedImageIdentity(string executable)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            var original = Path.GetFileNameWithoutExtension(info.OriginalFilename ?? "");
            var internalName = Path.GetFileNameWithoutExtension(info.InternalName ?? "");
            return (original.Length > 0 && ProtectedNames.Contains(original)) ||
                (internalName.Length > 0 && ProtectedNames.Contains(internalName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static HashSet<(int Pid, long Ticks)> GetAncestorIdentities()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) ThrowLastError();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
        var parents = new Dictionary<uint, uint>();
        if (!Process32First(snapshot, ref entry)) ThrowLastError();
        do { parents[entry.ProcessId] = entry.ParentProcessId; } while (Process32Next(snapshot, ref entry));
        if (Marshal.GetLastWin32Error() != 18) ThrowLastError(); // ERROR_NO_MORE_FILES
        var ancestors = new HashSet<(int Pid, long Ticks)>();
        var pid = (uint)Environment.ProcessId;
        while (parents.TryGetValue(pid, out var parent) && parent > 0)
        {
            if (!ancestors.Add(((int)parent, ProcessCreationTicks((int)parent)))) break;
            pid = parent;
        }
        return ancestors;
    }

    private static long ProcessCreationTicks(int pid)
    {
        try
        {
            using var process = OpenProcess(QueryLimitedInformation, false, (uint)pid);
            if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _)) return 0;
            return DateTime.FromFileTimeUtc(created).Ticks;
        }
        catch { return 0; }
    }

    private static HashSet<uint> GetServiceProcessIds()
    {
        using var manager = OpenSCManager(null, null, 4);
        if (manager.IsInvalid) ThrowLastError();
        const int capacity = 256 * 1024;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            var result = new HashSet<uint>(); uint resume = 0;
            var stride = Marshal.SizeOf<ServiceEntry>();
            for (var page = 0; page < 100; ++page)
            {
                var success = EnumServicesStatusEx(manager, 0, 0x30, 3, buffer, capacity, out _, out var count, ref resume, null);
                var error = success ? 0 : Marshal.GetLastWin32Error();
                if (!success && error != 234) throw new Win32Exception(error);
                if (count > capacity / stride) throw new InvalidOperationException("Invalid service metadata.");
                for (var i = 0; i < count; ++i)
                {
                    var entry = Marshal.PtrToStructure<ServiceEntry>(buffer + i * stride);
                    if (entry.ProcessId != 0) result.Add(entry.ProcessId);
                }
                if (success) return result;
            }
            throw new InvalidOperationException("Service enumeration did not complete.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void ThrowLastError() => throw new Win32Exception(Marshal.GetLastWin32Error());

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceEntry
    {
        public IntPtr ServiceName, DisplayName;
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode,
            CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeFileHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeFileHandle process, uint flags, StringBuilder image, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(SafeFileHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessInformation(SafeFileHandle process, int informationClass, out uint information, uint size);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint desiredAccess, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeFileHandle token, int informationClass, IntPtr information, uint size, out uint returnLength);
    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "GetTokenInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformationDword(SafeFileHandle token, int informationClass, out uint information, uint size, out uint returnLength);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EqualSid(IntPtr left, IntPtr right);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertSidToStringSidW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenSCManagerW")]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "EnumServicesStatusExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusEx(ServiceHandle manager, int infoLevel, uint type, uint state, IntPtr buffer, int size,
        out uint needed, out uint returned, ref uint resume, string? group);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
