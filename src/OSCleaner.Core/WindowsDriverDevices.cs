using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OSCleaner.Core;

/// <summary>Typed, read-only device discovery and explicit Windows-managed rollback.</summary>
public static class WindowsDriverDevices
{
    private const int MaximumDevices = 16384, MaximumPropertyBytes = 1024 * 1024;
    private const int InsufficientBuffer = 122, NoMoreItems = 259, NotFound = 1168, InvalidData = 13;
    // Microsoft SDK Devpkey.h: installed driver properties, never display-name parsing.
    private static readonly Guid DriverPropertySet = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");
    private static readonly Guid SystemDeviceClass = new("4d36e97d-e325-11ce-bfc1-08002be10318");

    public static DriverInventory Inventory()
    {
        var devices = new List<DriverDevice>();
        var notices = new List<string>();
        var complete = true;
        if (!OperatingSystem.IsWindows())
            return new([], ["Installed-driver inventory is available on Windows only."], false, DateTime.UtcNow);
        try
        {
            using var set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 0x04 | 0x02); // ALLCLASSES | PRESENT
            if (set.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            for (uint index = 0; ; index++)
            {
                if (index >= MaximumDevices) { complete = false; notices.Add("Device enumeration reached its safety limit."); break; }
                var data = NewDeviceInfo();
                if (!SetupDiEnumDeviceInfo(set, index, ref data))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != NoMoreItems) { complete = false; notices.Add("Device enumeration was incomplete: " + new Win32Exception(error).Message); }
                    break;
                }
                var reader = new DeviceReader(set, data);
                var device = reader.Read(notices);
                complete &= reader.IdentityComplete;
                devices.Add(device);
            }
        }
        catch (Exception error) { complete = false; notices.Add("Installed-driver inventory could not be completed: " + error.Message); }
        return new(devices.AsReadOnly(), Array.AsReadOnly(ConsolidateNotices(notices)), complete, DateTime.UtcNow);
    }

    public static DriverActionResult Rollback(DriverDevice expected, nint parentWindow, Action authorizeStart)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(expected);
            AssertMutationEnvironment();
            var reason = DriverUpdatePolicy.GetRollbackBlockReason(expected);
            if (reason is not null) return Review(reason);
            if (string.IsNullOrWhiteSpace(expected.InstanceId) || expected.InstanceId.Contains('\0'))
                return Review("The reviewed device identity is invalid. Scan again.");
            using var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var data = NewDeviceInfo();
            // Flags zero: never cancel pending removal or inherit a driver selection.
            if (!SetupDiOpenDeviceInfo(set, expected.InstanceId, IntPtr.Zero, 0, ref data))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The reviewed device could not be reopened.");
            var current = new DeviceReader(set, data).Read([]);
            if (!DriverUpdatePolicy.SameDevice(expected, current)) return Review("The device or its installed driver changed. Scan and review rollback again.");
            reason = DriverUpdatePolicy.GetRollbackBlockReason(current);
            if (reason is not null) return Review(reason);

            // Native confirmation is intentional. Supplying NeedReboot keeps restart
            // control with ForgeSweeper so the result can be saved before the user restarts.
            authorizeStart();
            var succeeded = DiRollbackDriver(set, ref data, parentWindow, 0, out var reboot);
            if (succeeded)
                return new(DriverActionStatus.Succeeded, 0, reboot,
                    "Windows completed its driver rollback. The exported package was not installed. Refresh the device inventory to review the installed version.");
            var error = Marshal.GetLastWin32Error();
            return new(error == NoMoreItems ? DriverActionStatus.NotAvailable : error == 1223 ? DriverActionStatus.Cancelled : DriverActionStatus.Failed,
                HResultFromWin32(error), reboot, error == NoMoreItems
                    ? "Windows has no rollback driver for this device. The exported package remains recovery material; it was not installed."
                    : "Windows did not complete the driver rollback: " + new Win32Exception(error).Message);
        }
        catch (Exception error) when (error is not OperationCanceledException) { return new(DriverActionStatus.Failed, error.HResult, false, error.Message); }
    }

    internal static void AssertMutationEnvironment()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Driver changes require native x64 Windows and the x64 ForgeSweeper executable.");
        var readiness = new WindowsSystemRepairHost().Inspect();
        if (!readiness.IsElevated) throw new UnauthorizedAccessException("Open the administrator workspace before changing drivers.");
        if (readiness.RestartPending != false)
            throw new InvalidOperationException("Driver changes require a known-clear restart state. Restart Windows if needed, then inspect again.");
    }

    private static DriverActionResult Review(string detail) => new(DriverActionStatus.NeedsReview, 0, false, detail);
    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)(0x80070000u | ((uint)error & 0xffff)));
    private static DeviceInfoData NewDeviceInfo() => new() { Size = (uint)Marshal.SizeOf<DeviceInfoData>() };

    internal static (string ServiceName, int? Start, bool? Boot, string? Notice) ReadServiceMetadata(
        Guid classGuid, Func<string> readName, Func<string, (int Start, bool Boot)> readStartup)
    {
        string service;
        try { service = readName(); }
        catch (Win32Exception error) when (error.NativeErrorCode is InvalidData or NotFound)
        {
            // SetupAPI uses ERROR_INVALID_DATA for both absent and invalid values.
            // Neither establishes corruption: null-driver system devices can have
            // no associated service. Keep their mutation metadata unknown anyway.
            return ServiceUnavailable(classGuid);
        }
        catch (Exception error) { return ("", null, null, "Driver service could not be read: " + error.Message); }
        if (string.IsNullOrWhiteSpace(service)) return ServiceUnavailable(classGuid);
        if (service.IndexOfAny(['\\', '/', '\0', ':']) >= 0)
            return (service, null, null, "The reported driver-service name is invalid; driver changes are unavailable for this device.");
        try
        {
            var (start, boot) = readStartup(service);
            return (service, start, boot, null);
        }
        catch (Exception error) { return (service, null, null, "Service startup metadata could not be read: " + error.Message); }
    }

    private static (string ServiceName, int? Start, bool? Boot, string? Notice) ServiceUnavailable(Guid classGuid) =>
        ("", null, null, classGuid == SystemDeviceClass
            ? "Windows did not report a usable driver-service name. This can be normal for system devices; driver changes remain unavailable."
            : "Windows did not report a usable driver-service name; driver changes remain unavailable for this device.");

    internal static string[] ConsolidateNotices(IReadOnlyList<string> notices) => notices
        .GroupBy(notice => notice, StringComparer.Ordinal)
        .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ({group.Count()} devices)")
        .ToArray();

    private sealed class DeviceReader(SafeDeviceInfoSet set, DeviceInfoData data)
    {
        private DeviceInfoData _data = data;
        private bool _complete = true;
        private readonly List<string> _problems = [];
        public bool IdentityComplete { get; private set; } = true;

        public DriverDevice Read(List<string> notices)
        {
            var instance = ReadRequired(InstanceId, "instance identity", "", identity: true);
            var hardware = ReadRequired(() => ReadStringList(1, optional: true), "hardware IDs", Array.Empty<string>(), identity: true);
            var compatible = ReadRequired(() => ReadStringList(2, optional: true), "compatible IDs", Array.Empty<string>(), identity: true);
            if (hardware.Length == 0) Mark("No hardware IDs were supplied.");
            var className = ReadRequired(() => ReadRegistryString(7, false), "device class", "");
            var inf = ReadRequired(() => ReadDriverString(5), "installed INF", "");
            var version = ReadRequired(() => ReadDriverString(3), "installed version", "");
            var provider = ReadRequired(() => ReadDriverString(9), "installed provider", "");
            var date = ReadRequired(ReadDriverDate, "installed date", "");
            if (_data.ClassGuid == Guid.Empty) Mark("The device has no setup-class GUID.");
            var name = OptionalName(12);
            if (string.IsNullOrWhiteSpace(name)) name = OptionalName(0);
            if (string.IsNullOrWhiteSpace(name)) name = string.IsNullOrEmpty(instance) ? "Unidentified device" : instance;

            var (service, start, boot, serviceNotice) = ReadServiceMetadata(_data.ClassGuid,
                () => ReadRegistryString(4, true), ReadService);
            if (serviceNotice is not null) Mark(serviceNotice);
            bool? filters = null;
            try
            {
                var deviceUpper = ReadStringList(17, true);
                var deviceLower = ReadStringList(18, true);
                filters = deviceUpper.Length > 0 || deviceLower.Length > 0;
                // Read all four locations even if one filter is already present;
                // incomplete metadata remains distinguishable from a known block.
                var classFilters = ReadClassFilters(_data.ClassGuid);
                filters |= classFilters;
            }
            catch (Exception error) { filters = null; Mark("Device or class filter metadata could not be read: " + error.Message); }

            var started = false;
            var statusResult = CM_Get_DevNode_Status(out var status, out var problem, _data.DevInst, 0);
            if (statusResult != 0) Mark($"Device status could not be read (CONFIGRET 0x{statusResult:X8}).");
            else
            {
                started = (status & 0x8) != 0 && (status & (0x400 | 0x100 | 0x40000)) == 0 && problem == 0;
                if ((status & 0x400) != 0 || problem != 0) _problems.Add($"Windows reports device problem code {problem}.");
            }
            if (_problems.Count > 0) notices.Add(name + ": " + string.Join(" ", _problems));
            return new(instance, name, className, _data.ClassGuid.ToString("B"), Array.AsReadOnly(hardware), Array.AsReadOnly(compatible),
                inf, version, provider, date, service, start, boot, filters, started, _complete);
        }

        private T ReadRequired<T>(Func<T> read, string label, T fallback, bool identity = false)
        {
            try { return read(); }
            catch (Exception error)
            {
                if (identity) IdentityComplete = false;
                Mark(label + " could not be read: " + error.Message);
                return fallback;
            }
        }

        private void Mark(string message) { _complete = false; _problems.Add(message); }
        private string OptionalName(uint property) { try { return ReadRegistryString(property, true); } catch { return ""; } }

        private string InstanceId()
        {
            if (!SetupDiGetDeviceInstanceId(set, ref _data, null, 0, out var length) && Marshal.GetLastWin32Error() != InsufficientBuffer)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length < 2 || length > 32768) throw new IOException("Invalid instance-ID length.");
            var buffer = new StringBuilder((int)length);
            if (!SetupDiGetDeviceInstanceId(set, ref _data, buffer, length, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return buffer.ToString();
        }

        private byte[]? RegistryProperty(uint property, uint expectedType, bool optional)
        {
            var success = SetupDiGetDeviceRegistryProperty(set, ref _data, property, out var type, null, 0, out var size);
            if (!success)
            {
                var error = Marshal.GetLastWin32Error();
                if (optional && error is InvalidData or NotFound) return null;
                if (error != InsufficientBuffer) throw new Win32Exception(error);
            }
            if (size < 2 || size > MaximumPropertyBytes) throw new IOException("Invalid property length.");
            var bytes = new byte[size];
            if (!SetupDiGetDeviceRegistryProperty(set, ref _data, property, out type, bytes, size, out var actual))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (type != expectedType || actual > size || actual < 2) throw new IOException("Unexpected device-property type or size.");
            return bytes.AsSpan(0, (int)actual).ToArray();
        }

        private string ReadRegistryString(uint property, bool optional)
        {
            var bytes = RegistryProperty(property, 1, optional);
            return bytes is null ? "" : DecodeString(bytes, !optional);
        }

        private string[] ReadStringList(uint property, bool optional)
        {
            var bytes = RegistryProperty(property, 7, optional);
            return bytes is null ? [] : DecodeStringList(bytes);
        }

        private byte[] DriverProperty(uint property, uint expectedType)
        {
            var key = new DevicePropertyKey { Format = DriverPropertySet, Id = property };
            var success = SetupDiGetDeviceProperty(set, ref _data, ref key, out _, null, 0, out var size, 0);
            if (!success && Marshal.GetLastWin32Error() != InsufficientBuffer) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (size == 0 || size > MaximumPropertyBytes) throw new IOException("Invalid driver-property length.");
            var bytes = new byte[size];
            if (!SetupDiGetDeviceProperty(set, ref _data, ref key, out var type, bytes, size, out var actual, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (type != expectedType || actual > size) throw new IOException("Unexpected driver-property type or size.");
            return bytes.AsSpan(0, (int)actual).ToArray();
        }

        private string ReadDriverString(uint property) => DecodeString(DriverProperty(property, 0x12), true);
        private string ReadDriverDate()
        {
            var bytes = DriverProperty(2, 0x10); // DEVPROP_TYPE_FILETIME
            if (bytes.Length != 8) throw new IOException("Invalid driver-date size.");
            var value = BitConverter.ToInt64(bytes);
            if (value <= 0) throw new IOException("Missing driver date.");
            return DateTime.FromFileTimeUtc(value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    private static string DecodeString(byte[] bytes, bool required)
    {
        if (bytes.Length < 2 || (bytes.Length & 1) != 0 || bytes[^1] != 0 || bytes[^2] != 0)
            throw new IOException("Malformed Unicode device property.");
        var text = new UnicodeEncoding(false, false, true).GetString(bytes).TrimEnd('\0');
        if (text.Contains('\0') || (required && string.IsNullOrWhiteSpace(text))) throw new IOException("Malformed or missing device-property string.");
        return text;
    }

    private static string[] DecodeStringList(byte[] bytes)
    {
        if (bytes.Length < 4 || (bytes.Length & 1) != 0 || bytes[^1] != 0 || bytes[^2] != 0 || bytes[^3] != 0 || bytes[^4] != 0)
            throw new IOException("Malformed device-property string list.");
        var text = new UnicodeEncoding(false, false, true).GetString(bytes);
        var terminator = text.IndexOf("\0\0", StringComparison.Ordinal);
        if (terminator < 0 || text[(terminator + 2)..].Any(character => character != '\0'))
            throw new IOException("Data appears after the device-property list terminator.");
        if (terminator == 0) return [];
        var parts = text[..terminator].Split('\0');
        if (parts.Any(string.IsNullOrWhiteSpace)) throw new IOException("Invalid empty device identifier.");
        return parts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static (int Start, bool Boot) ReadService(string service)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (string.IsNullOrWhiteSpace(service) || service.IndexOfAny(['\\', '/', '\0', ':']) >= 0)
            throw new IOException("A valid driver service name is required.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service, false)
            ?? throw new IOException("The driver service is not registered.");
        if (key.GetValue("Start") is not int start || key.GetValueKind("Start") != RegistryValueKind.DWord || start < 0 || start > 4)
            throw new IOException("The driver service has an unknown startup type.");
        var bootValue = key.GetValue("BootFlags", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (bootValue is not null && (bootValue is not int || key.GetValueKind("BootFlags") != RegistryValueKind.DWord))
            throw new IOException("The service has invalid boot-promotion metadata.");
        var boot = bootValue is int flags && flags != 0;
        using var overrides = key.OpenSubKey("StartOverride", false);
        // Any override is conservatively excluded: Start=3 alone cannot establish
        // the effective startup mode for every boot scenario.
        if (overrides is not null && (overrides.ValueCount != 0 || overrides.SubKeyCount != 0)) boot = true;
        return (start, boot);
    }

    private static bool ReadClassFilters(Guid classGuid)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (classGuid == Guid.Empty) throw new IOException("The setup-class identity is missing.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + classGuid.ToString("B"), false)
            ?? throw new IOException("The setup-class registry key is unavailable.");
        var found = false;
        foreach (var name in new[] { "UpperFilters", "LowerFilters" })
        {
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) continue;
            if (value is not string[] filters || key.GetValueKind(name) != RegistryValueKind.MultiString)
                throw new IOException("The setup class has malformed filter metadata.");
            found |= filters.Any(filter => !string.IsNullOrWhiteSpace(filter));
        }
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoData { public uint Size; public Guid ClassGuid; public uint DevInst; public nuint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DevicePropertyKey { public Guid Format; public uint Id; }
    private sealed class SafeDeviceInfoSet : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeDeviceInfoSet() : base(true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeDeviceInfoSet SetupDiGetClassDevs(nint classGuid, string? enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeDeviceInfoSet SetupDiCreateDeviceInfoList(nint classGuid, nint parent);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiOpenDeviceInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfo(SafeDeviceInfoSet set, string instance, nint parent, uint flags, ref DeviceInfoData data);
    [DllImport("setupapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(SafeDeviceInfoSet set, uint index, ref DeviceInfoData data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceId(SafeDeviceInfoSet set, ref DeviceInfoData data, StringBuilder? buffer, uint length, out uint needed);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(SafeDeviceInfoSet set, ref DeviceInfoData data, uint property, out uint type, [Out] byte[]? buffer, uint size, out uint needed);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDevicePropertyW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceProperty(SafeDeviceInfoSet set, ref DeviceInfoData data, ref DevicePropertyKey key, out uint type, [Out] byte[]? buffer, uint size, out uint needed, uint flags);
    [DllImport("setupapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("cfgmgr32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DiRollbackDriver(SafeDeviceInfoSet set, ref DeviceInfoData data, nint parent, uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool needReboot);
}
