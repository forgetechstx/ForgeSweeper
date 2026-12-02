using OSCleaner.Core;

internal sealed class FixtureClock
{
    public DateTime UtcNow { get; set; } = new(2026, 11, 10, 19, 0, 0, DateTimeKind.Utc);
    public void Advance(TimeSpan duration) => UtcNow += duration;
}

internal sealed class FakeDriverBackend(FixtureClock clock) : IDriverUpdateBackend
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];
    public static readonly DriverDevice DefaultDevice = new(
        @"USB\VID_1234&PID_5678\FIXTURE", "Synthetic camera", "Image", "{6BDD1FC6-810F-11D0-BEC7-08002BE2092F}",
        [@"USB\VID_1234&PID_5678&REV_0001"], [@"USB\Class_06&SubClass_01&Prot_01"],
        "oem42.inf", "1.0.0.0", "Fixture Camera", "2024-01-01", "FixtureCam", 3, false, false, true, true);
    public static readonly DriverOffer DefaultOffer = new("12345678-1234-4321-8765-123456789abc", 7,
        "Fixture Camera driver", "Fixture Camera", "2025-01-01",
        [new(DefaultDevice.HardwareIds[0], "Image", "Fixture Camera", "Synthetic camera")], false, false, true, "", true, "fixture-source-id");
    public SystemRepairReadiness Readiness { get; set; } = new(true, false, 10L * 1024 * 1024 * 1024,
        "Synthetic Windows", [], clock.UtcNow);
    public DriverDevice[] Devices { get; set; } = [DefaultDevice with { HardwareIds = [.. DefaultDevice.HardwareIds], CompatibleIds = [.. DefaultDevice.CompatibleIds] }];
    public DriverOffer[] Offers { get; set; } = [DefaultOffer with { Entries = [.. DefaultOffer.Entries] }];
    public bool InventoryComplete { get; set; } = true;
    public bool SearchComplete { get; set; } = true;
    public bool BackupValid { get; set; } = true;
    public string Source { get; set; } = "Configured fixture update source";
    public Func<DriverInventory>? OnInventory { get; set; }
    public Func<DriverSearch>? OnSearch { get; set; }
    public Func<DriverOffer, DriverOffer>? OnOpen { get; set; }
    public Action? OnDownload { get; set; }
    public Action? OnExport { get; set; }
    public Action? OnVerify { get; set; }
    public Action? DuringFinalValidation { get; set; }
    public Action? OnInstall { get; set; }
    public Action? OnRollback { get; set; }
    public Exception? ExportException { get; set; }
    public Exception? InstallException { get; set; }
    public Exception? LeaseException { get; set; }
    public bool ApplyInstallChange { get; set; } = true;
    public bool ApplyRollbackChange { get; set; } = true;
    public DriverActionResult DownloadResult { get; set; } = new(DriverActionStatus.Succeeded, 0, false, "Synthetic download completed");
    public DriverActionResult InstallResult { get; set; } = new(DriverActionStatus.Succeeded, 0, false, "Synthetic install completed");
    public DriverActionResult RollbackResult { get; set; } = new(DriverActionStatus.Succeeded, 0, false, "Synthetic rollback completed");
    public bool? AcceptedLicense { get; private set; }
    public nint? RollbackWindow { get; private set; }
    public DriverDevice? ExportedDevice { get; private set; }
    public DriverDevice? RolledBackDevice { get; private set; }
    public DriverOffer? OpenedOffer { get; private set; }
    public int LeaseThread { get; private set; }
    public bool LeaseDisposed { get; private set; }
    public bool SessionDisposed { get; private set; }
    public bool ThreadOwnershipValid { get; private set; } = true;
    public IReadOnlyList<string> Calls { get { lock (_gate) return _calls.ToArray(); } }
    private void Call(string operation)
    {
        lock (_gate) _calls.Add(operation);
        if (LeaseThread != 0 && operation is not ("Inspect" or "Inventory" or "Search" or "Lease"))
            ThreadOwnershipValid &= Environment.CurrentManagedThreadId == LeaseThread;
    }
    public SystemRepairReadiness Inspect() { Call("Inspect"); return Readiness with { CheckedUtc = clock.UtcNow }; }
    public DriverInventory Inventory()
    {
        Call("Inventory");
        return OnInventory?.Invoke() ?? new(Devices, [], InventoryComplete, clock.UtcNow);
    }
    public DriverSearch Search() { Call("Search"); return OnSearch?.Invoke() ?? new(Offers, [], Source, SearchComplete, clock.UtcNow, SourceVerified: true); }
    public IDisposable AcquireMaintenance()
    {
        Call("Lease");
        if (LeaseException is not null) throw LeaseException;
        LeaseThread = Environment.CurrentManagedThreadId;
        return new ActionDisposable(() => { Call("Release"); LeaseDisposed = true; });
    }
    public IDriverPackageSession OpenUpdate(DriverOffer expected)
    {
        Call("Open"); OpenedOffer = expected;
        return new FakePackage(this, OnOpen?.Invoke(expected) ?? expected);
    }
    public DriverBackup Export(DriverDevice expected, string backupRoot)
    {
        Call("Export"); ExportedDevice = expected; OnExport?.Invoke();
        if (ExportException is not null) throw ExportException;
        return new(Path.Combine(backupRoot, "synthetic-backup"), expected.InfName,
            [new("fixture.inf", 10, new string('A', 64)), new("fixture.cat", 20, new string('B', 64))], clock.UtcNow);
    }
    public bool VerifyBackup(DriverBackup backup) { Call("Verify"); OnVerify?.Invoke(); return BackupValid; }
    public DriverActionResult Rollback(DriverDevice expected, nint parentWindow, Action authorizeStart)
    {
        DuringFinalValidation?.Invoke();
        authorizeStart();
        Call("Rollback"); RolledBackDevice = expected; RollbackWindow = parentWindow; OnRollback?.Invoke();
        if (ApplyRollbackChange && RollbackResult.Status == DriverActionStatus.Succeeded)
            Devices = [Devices[0] with { Version = "0.5.0.0", InfName = "oem41.inf", DriverDate = "2023-01-01" }];
        return RollbackResult;
    }
    private sealed class FakePackage(FakeDriverBackend backend, DriverOffer offer) : IDriverPackageSession
    {
        public DriverOffer Offer { get; } = offer;
        public DriverActionResult Download(bool acceptLicense)
        {
            backend.Call("Download"); backend.AcceptedLicense = acceptLicense; backend.OnDownload?.Invoke(); return backend.DownloadResult;
        }
        public DriverActionResult Install(Action authorizeStart)
        {
            backend.DuringFinalValidation?.Invoke();
            authorizeStart();
            backend.Call("Install"); backend.OnInstall?.Invoke();
            if (backend.InstallException is not null) throw backend.InstallException;
            if (backend.ApplyInstallChange && backend.InstallResult.Status == DriverActionStatus.Succeeded)
                backend.Devices = [backend.Devices[0] with { Version = "2.0.0.0", InfName = "oem43.inf", DriverDate = "2025-01-01" }];
            return backend.InstallResult;
        }
        public void Dispose() { backend.Call("SessionDispose"); backend.SessionDisposed = true; }
    }
    private sealed class ActionDisposable(Action action) : IDisposable { public void Dispose() => action(); }
}

internal sealed class DriverFixture
{
    public FixtureClock Clock { get; } = new();
    public FakeDriverBackend Backend { get; }
    public DriverUpdateEngine Engine { get; }
    public DriverFixture()
    {
        Backend = new(Clock);
        Engine = new(Path.Combine(Path.GetTempPath(), "OSCleaner.DriverUpdates.Tests", Guid.NewGuid().ToString("N")), Backend, () => Clock.UtcNow);
    }
    public async Task<DriverInstallPlan> InstallPlan(bool acceptLicense = false)
    {
        var scan = await Engine.ScanAsync();
        var offer = scan.Candidates.Single().Offer;
        return Engine.CreateInstallPlan(scan, offer.UpdateId, offer.Revision, acceptLicense);
    }
    public async Task<DriverRollbackPlan> RollbackPlan()
    {
        var inventory = await Engine.InventoryAsync();
        return Engine.CreateRollbackPlan(inventory, Backend.Devices[0].InstanceId);
    }
}

internal sealed class BackupFixture : IDisposable
{
    public const string OriginalName = "fixturecamera.inf";
    private const string InfText = "Synthetic driver package fixture; never installed.";
    private readonly string _parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "DriverBackupFixtures"));
    public string DirectoryPath { get; }
    public BackupFixture(bool includeInf = true)
    {
        DirectoryPath = Path.Combine(_parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        if (includeInf) File.WriteAllText(Path.Combine(DirectoryPath, OriginalName), InfText);
        File.WriteAllText(Path.Combine(DirectoryPath, "fixture.cat"), "Synthetic catalog bytes; never installed.");
        Directory.CreateDirectory(Path.Combine(DirectoryPath, "nested"));
        File.WriteAllText(Path.Combine(DirectoryPath, "nested", "fixture.sys"), "Synthetic binary bytes; never installed.");
    }
    public DriverBackup Capture()
    {
        var method = typeof(DriverBackupStore).GetMethod("CaptureExport", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("Backup capture fixture boundary missing");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(InfText)));
        try { return (DriverBackup)method.Invoke(null, [DirectoryPath, "oem42.inf", new DriverInfIdentity(OriginalName, hash)])!; }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is not null)
        { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
    public void Dispose()
    {
        var resolved = Path.GetFullPath(DirectoryPath);
        if (!resolved.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(resolved) != _parent)
            throw new InvalidOperationException("Fixture cleanup escaped its owned directory.");
        if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
    }
}

internal static class FixtureFileLinks
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool CreateHardLink(string newPath, string existingPath, nint security);
}
