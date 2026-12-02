using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OSCleaner.Core;

public sealed class WindowsDriverBackend : IDriverUpdateBackend
{
    public SystemRepairReadiness Inspect()
    {
        var state = new WindowsSystemRepairHost().Inspect();
        if (!OperatingSystem.IsWindows()) return state;
        object? information = null;
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.SystemInfo", throwOnError: true)!;
            information = Activator.CreateInstance(type)!;
            var updateRestart = (bool)((dynamic)information).RebootRequired;
            if (updateRestart) state = state with { RestartPending = true, Notices = state.Notices.Concat(["Windows Update reports that a restart is required."]).ToArray() };
        }
        catch (Exception ex)
        {
            state = state with { RestartPending = state.RestartPending == true ? true : null,
                Notices = state.Notices.Concat(["Windows Update restart state could not be read: " + ex.Message]).ToArray() };
        }
        finally { if (information is not null && Marshal.IsComObject(information)) Marshal.FinalReleaseComObject(information); }
        return state;
    }

    public DriverInventory Inventory() => WindowsDriverDevices.Inventory();
    public DriverSearch Search()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Update is available on Windows only.");
        return WindowsDriverUpdates.Search();
    }
    public IDriverPackageSession OpenUpdate(DriverOffer expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Update is available on Windows only.");
        return WindowsDriverUpdates.Open(expected);
    }
    public DriverBackup Export(DriverDevice expected, string backupRoot) => DriverBackupStore.Export(expected, backupRoot);
    public bool VerifyBackup(DriverBackup backup) => DriverBackupStore.Verify(backup);
    public DriverActionResult Rollback(DriverDevice expected, nint parentWindow, Action authorizeStart) =>
        WindowsDriverDevices.Rollback(expected, parentWindow, authorizeStart);

    public IDisposable AcquireMaintenance()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Driver changes require native x64 Windows and the x64 portable app.");
        // Same mutex as System repair. The engine acquires/disposes on one worker thread.
        var mutex = new Mutex(false, @"Global\OSCleaner.SystemRepair.v1");
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("Another ForgeSweeper maintenance operation is running. Wait for it to finish.");
            foreach (var name in new[] { "dism", "dismhost", "sfc", "pnputil" })
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Any(p => !p.HasExited)) throw new InvalidOperationException("Another Windows maintenance tool (DISM, SFC or PnPUtil) is active. Wait for it to finish before starting another maintenance operation."); }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return new MaintenanceLease(mutex);
        }
        catch
        {
            if (acquired) mutex.ReleaseMutex();
            mutex.Dispose(); throw;
        }
    }

    private sealed class MaintenanceLease(Mutex mutex) : IDisposable
    {
        private Mutex? _mutex = mutex;
        public void Dispose() { var owned = Interlocked.Exchange(ref _mutex, null); if (owned is null) return; owned.ReleaseMutex(); owned.Dispose(); }
    }
}
