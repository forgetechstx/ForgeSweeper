using System.Runtime.CompilerServices;

namespace OSCleaner.Core;

/// <summary>Review provenance, conservative preparation and one-at-a-time driver changes.</summary>
public sealed class DriverUpdateEngine
{
    public static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(15);
    private readonly IDriverUpdateBackend _backend;
    private readonly string _backupRoot;
    private readonly Func<DateTime> _utcNow;
    private readonly ISystemRestore _restore;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _gate = new();
    private long _generation;
    private readonly ConditionalWeakTable<DriverScan, ScanEvidence> _scans = new();
    private readonly ConditionalWeakTable<DriverInventory, InventoryEvidence> _inventories = new();
    private readonly ConditionalWeakTable<DriverInstallPlan, InstallAuthorization> _installs = new();
    private readonly ConditionalWeakTable<DriverRollbackPlan, RollbackAuthorization> _rollbacks = new();

    public DriverUpdateEngine(string backupRoot, IDriverUpdateBackend? backend = null, Func<DateTime>? utcNow = null,
        ISystemRestore? restore = null)
    {
        _backupRoot = Path.GetFullPath(backupRoot);
        _backend = backend ?? new WindowsDriverBackend();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _restore = restore ?? new NoSystemRestore();
    }

    public SystemRepairReadiness Inspect() => _backend.Inspect();

    public Task<DriverInventory> InventoryAsync(CancellationToken cancellationToken = default) => Work(() =>
    {
        var captured = _utcNow();
        var inventory = Freeze(_backend.Inventory());
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _generation++;
            _inventories.Add(inventory, new(Freeze(inventory), captured, _generation));
        }
        return inventory;
    }, cancellationToken);

    public Task<DriverScan> ScanAsync(IProgress<DriverProgress>? progress = null, CancellationToken cancellationToken = default) => Work(() =>
    {
        Report(progress, "Reading installed devices and their driver identities…");
        // Evidence freshness is measured from when the device inventory was captured,
        // not from when the (potentially slow) Windows Update search finished.
        var inventoryCaptured = _utcNow();
        var inventory = Freeze(_backend.Inventory());
        cancellationToken.ThrowIfCancellationRequested();
        Report(progress, "Checking the configured Windows Update source. No driver will be downloaded or installed.");
        var search = Freeze(_backend.Search());
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = search.Offers.Select(o => EvaluateSearch(o, inventory, search)).ToArray();
        var scan = new DriverScan(inventory, search, candidates, _utcNow());
        lock (_gate)
        {
            _generation++;
            _scans.Add(scan, new(Freeze(inventory), Freeze(search), scan.CompletedUtc, _generation));
            _inventories.Add(inventory, new(Freeze(inventory), inventoryCaptured, _generation));
        }
        return scan;
    }, cancellationToken);

    private static DriverCandidate EvaluateSearch(DriverOffer offer, DriverInventory inventory, DriverSearch search) =>
        !search.SourceVerified || !string.IsNullOrEmpty(search.SourceBlockReason)
            ? new(offer, null, false, "Informational result only. The configured driver source could not be verified for installation. Use Windows Update or your organization's driver workflow.")
            : DriverUpdatePolicy.Evaluate(offer, inventory, search.Complete);

    public DriverInstallPlan CreateInstallPlan(DriverScan scan, string updateId, int revision, bool acceptLicense = false)
    {        lock (_gate)
        {
            if (!_scans.TryGetValue(scan, out var evidence) || evidence.Generation != _generation)
                throw new InvalidOperationException("Check for updates again before reviewing an installation.");
            AssertFresh(evidence.CreatedUtc);
            var offer = evidence.Search.Offers.SingleOrDefault(o => string.Equals(o.UpdateId, updateId, StringComparison.OrdinalIgnoreCase) && o.Revision == revision)
                ?? throw new InvalidOperationException("The selected update does not belong to this check.");
            var candidate = EvaluateSearch(offer, evidence.Inventory, evidence.Search);
            if (!candidate.CanInstall || candidate.Device is null) throw new InvalidOperationException(candidate.Reason);
            if (!offer.EulaAccepted && !acceptLicense) throw new InvalidOperationException("Read and explicitly accept the update's license terms before installation.");
            AssertReady();
            var plan = new DriverInstallPlan(Guid.NewGuid().ToString("N"), Freeze(offer), Freeze(candidate.Device), acceptLicense, evidence.CreatedUtc.Add(ReviewLifetime));
            _installs.Add(plan, new(Freeze(offer), Freeze(candidate.Device), acceptLicense, evidence.CreatedUtc, _generation));
            return plan;
        }
    }

    /// <summary>Reviews an installation off the UI thread; Windows Update Agent
    /// activation can block for seconds.</summary>
    public Task<DriverInstallPlan> CreateInstallPlanAsync(DriverScan scan, string updateId, int revision, bool acceptLicense = false) =>
        Task.Run(() => CreateInstallPlan(scan, updateId, revision, acceptLicense));

    public Task<DriverInstallResult> InstallAsync(DriverInstallPlan plan, IProgress<DriverProgress>? progress = null,
        CancellationToken cancellationToken = default) => Work<DriverInstallResult>(() =>
    {
        InstallAuthorization authorization;
        lock (_gate)
        {
            if (!_installs.TryGetValue(plan, out authorization!) || authorization.Generation != _generation)
                throw new InvalidOperationException("This installation review is stale or was already used. Check and review again.");
            AssertFresh(authorization.CreatedUtc); cancellationToken.ThrowIfCancellationRequested();
            _installs.Remove(plan); _generation++;
        }
        var started = _utcNow();
        DriverBackup? backup = null;
        DriverDevice? after = null;
        DriverActionResult result;
        var installEntered = false;
        string? restoreNote = null;
        try
        {
            using var maintenance = _backend.AcquireMaintenance();
            AssertReady();
            AssertCurrent(authorization.Offer, authorization.Device);
            using var package = _backend.OpenUpdate(authorization.Offer);
            if (!DriverUpdatePolicy.SameOffer(authorization.Offer, package.Offer)) throw new InvalidOperationException("Update metadata or its configured source changed. Check again.");
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, "Downloading only the reviewed update through Windows Update…");
            var download = package.Download(authorization.AcceptLicense);
            if (download.Status != DriverActionStatus.Succeeded || download.RebootRequired || download.HResult < 0)
                return new(authorization.Offer, authorization.Device, null, null, download with
                {
                    Status = download.Status == DriverActionStatus.Succeeded ? DriverActionStatus.NeedsReview : download.Status,
                    Detail = "Installation was not started. " + download.Detail
                }, started, _utcNow());
            cancellationToken.ThrowIfCancellationRequested();
            AssertReady(); AssertCurrent(authorization.Offer, authorization.Device);
            Report(progress, "Creating a Windows system restore point…");
            restoreNote = CreateRestorePoint("ForgeSweeper: install driver " + authorization.Device.Name);
            Report(progress, "Exporting the current driver package to the portable recovery folder…");
            backup = _backend.Export(authorization.Device, _backupRoot);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(backup.InfName, authorization.Device.InfName, StringComparison.OrdinalIgnoreCase) ||
                backup.Files.Count == 0 || !_backend.VerifyBackup(backup))
                throw new InvalidOperationException("The recovery export could not be verified. Installation was not started.");
            AssertReady(); AssertCurrent(authorization.Offer, authorization.Device);
            if (!DriverUpdatePolicy.SameOffer(authorization.Offer, package.Offer)) throw new InvalidOperationException("The reviewed update changed during preparation.");
            cancellationToken.ThrowIfCancellationRequested();
            var validatedAt = AssertFresh(authorization.CreatedUtc, started);
            Report(progress, "Installing the single reviewed package. Windows will be allowed to finish; devices may temporarily disconnect.");
            result = package.Install(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                AssertFresh(authorization.CreatedUtc, validatedAt);
                installEntered = true;
            }); // Never cancel or kill an active Windows install.
            after = FindCurrent(authorization.Device.InstanceId);
            if (result.Status == DriverActionStatus.Succeeded && result.HResult < 0)
                result = result with { Status = DriverActionStatus.Failed, Detail = "Windows reported a failing HRESULT. " + result.Detail };
            if (result.Status == DriverActionStatus.Succeeded && !DriverUpdatePolicy.VerifiedChangedBinding(authorization.Device, after))
                result = result with { Status = DriverActionStatus.NeedsReview, Detail = result.Detail + " The installed device state has not been confirmed as changed. Restart if requested, then inspect again." };
            if (restoreNote is not null) result = result with { Detail = result.Detail + " " + restoreNote };
        }
        catch (OperationCanceledException) when (!installEntered)
        {
            result = new(DriverActionStatus.Cancelled, 0, false, "Stopped before installation. Downloaded cache files, accepted license terms and any recovery export remain.");
        }
        catch (Exception ex)
        {
            result = new(installEntered ? DriverActionStatus.NeedsReview : DriverActionStatus.Failed, ex.HResult, false,
                (installEntered ? "An installation was attempted; its final state needs review. " : "Installation was not started. ") + ex.Message);
        }
        return new(authorization.Offer, authorization.Device, after, backup, result, started, _utcNow());
    }, cancellationToken);

    public DriverRollbackPlan CreateRollbackPlan(DriverInventory inventory, string instanceId)
    {
        lock (_gate)
        {
            if (!_inventories.TryGetValue(inventory, out var evidence) || evidence.Generation != _generation || !evidence.Inventory.Complete)
                throw new InvalidOperationException("Refresh the complete installed-device inventory before reviewing rollback.");
            AssertFresh(evidence.CreatedUtc);
            var device = evidence.Inventory.Devices.SingleOrDefault(d => string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The selected device was not in this inventory.");
            var reason = DriverUpdatePolicy.GetRollbackBlockReason(device);
            if (reason is not null) throw new InvalidOperationException(reason);
            AssertReady();
            var plan = new DriverRollbackPlan(Guid.NewGuid().ToString("N"), Freeze(device), evidence.CreatedUtc.Add(ReviewLifetime));
            _rollbacks.Add(plan, new(Freeze(device), evidence.CreatedUtc, _generation));
            return plan;
        }
    }

    /// <summary>Reviews a rollback off the UI thread; readiness inspection can block.</summary>
    public Task<DriverRollbackPlan> CreateRollbackPlanAsync(DriverInventory inventory, string instanceId) =>
        Task.Run(() => CreateRollbackPlan(inventory, instanceId));

    public Task<DriverRollbackResult> RollbackAsync(DriverRollbackPlan plan, nint parentWindow = 0,
        IProgress<DriverProgress>? progress = null, CancellationToken cancellationToken = default) => Work<DriverRollbackResult>(() =>
    {
        RollbackAuthorization authorization;
        lock (_gate)
        {
            if (!_rollbacks.TryGetValue(plan, out authorization!) || authorization.Generation != _generation)
                throw new InvalidOperationException("This rollback review is stale or already used. Refresh devices and review again.");
            AssertFresh(authorization.CreatedUtc); cancellationToken.ThrowIfCancellationRequested();
            _rollbacks.Remove(plan); _generation++;
        }
        var started = _utcNow();
        DriverBackup? backup = null;
        DriverDevice? after = null;
        DriverActionResult result;
        var rollbackEntered = false;
        string? restoreNote = null;
        try
        {
            using var maintenance = _backend.AcquireMaintenance();
            AssertReady(); AssertCurrentDevice(authorization.Device);
            Report(progress, "Creating a Windows system restore point…");
            restoreNote = CreateRestorePoint("ForgeSweeper: roll back driver " + authorization.Device.Name);
            Report(progress, "Exporting the current driver before asking Windows to roll it back…");
            backup = _backend.Export(authorization.Device, _backupRoot);
            if (!string.Equals(backup.InfName, authorization.Device.InfName, StringComparison.OrdinalIgnoreCase) ||
                backup.Files.Count == 0 || !_backend.VerifyBackup(backup)) throw new InvalidOperationException("The current-driver recovery export could not be verified.");
            cancellationToken.ThrowIfCancellationRequested();
            AssertReady(); AssertCurrentDevice(authorization.Device);
            var validatedAt = AssertFresh(authorization.CreatedUtc, started);
            Report(progress, "Waiting for Windows' rollback confirmation. Windows selects its retained previous driver, if one exists.");
            result = _backend.Rollback(authorization.Device, parentWindow, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                AssertFresh(authorization.CreatedUtc, validatedAt);
                rollbackEntered = true;
            });
            after = FindCurrent(authorization.Device.InstanceId);
            if (result.Status == DriverActionStatus.Succeeded && result.HResult < 0)
                result = result with { Status = DriverActionStatus.Failed, Detail = "Windows reported a failing HRESULT. " + result.Detail };
            if (result.Status == DriverActionStatus.Succeeded && !DriverUpdatePolicy.VerifiedChangedBinding(authorization.Device, after))
                result = result with { Status = DriverActionStatus.NeedsReview, Detail = result.Detail + " A changed installed driver has not yet been verified. Restart if requested and refresh devices." };
            if (restoreNote is not null) result = result with { Detail = result.Detail + " " + restoreNote };
        }
        catch (OperationCanceledException) when (!rollbackEntered) { result = new(DriverActionStatus.Cancelled, 0, false, "Stopped before rollback. Any recovery export remains available."); }
        catch (Exception ex) { result = new(rollbackEntered ? DriverActionStatus.NeedsReview : DriverActionStatus.Failed, ex.HResult, false,
            (rollbackEntered ? "Rollback was attempted; review the installed device state. " : "Rollback was not started. ") + ex.Message); }
        return new(authorization.Device, after, result, started, _utcNow(), backup);
    }, cancellationToken);

    private Task<T> Work<T>(Func<T> action, CancellationToken token) => Task.Run(() =>
    {
        _operation.Wait(token);
        try { token.ThrowIfCancellationRequested(); return action(); }
        finally { _operation.Release(); }
    }, token);

    private void AssertReady()
    {
        var state = _backend.Inspect();
        if (!state.IsElevated) throw new InvalidOperationException("Open the administrator driver workspace before making driver changes.");
        if (state.RestartPending != false) throw new InvalidOperationException("Restart is pending or cannot be determined. Resolve it before changing drivers.");
        if (state.SystemDriveFreeBytes is null or < SystemRepairEngine.MinimumRepairFreeBytes)
            throw new InvalidOperationException("At least 2 GiB of known Windows-drive free space is required by this app's driver-change policy.");
    }

    private string CreateRestorePoint(string description)
    {
        try
        {
            var error = _restore.TryCreate(description);
            return error is null
                ? "A Windows system restore point was created before this operation."
                : "A system restore point could not be created: " + error + " The change may not be reversible by System Restore.";
        }
        catch (Exception ex)
        {
            return "A system restore point could not be created: " + ex.Message + " The change may not be reversible by System Restore.";
        }
    }

    private void AssertCurrent(DriverOffer offer, DriverDevice expected)
    {
        var current = _backend.Inventory();
        var candidate = DriverUpdatePolicy.Evaluate(offer, current, true);
        if (!candidate.CanInstall || candidate.Device is null || !DriverUpdatePolicy.SameDevice(expected, candidate.Device))
            throw new InvalidOperationException("Device identity, update applicability or safety metadata changed. Refresh and review again. " + candidate.Reason);
    }

    private void AssertCurrentDevice(DriverDevice expected)
    {
        var inventory = _backend.Inventory();
        var found = inventory.Devices.Where(d => string.Equals(d.InstanceId, expected.InstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!inventory.Complete || found.Length != 1 || !DriverUpdatePolicy.SameDevice(expected, found[0]) || DriverUpdatePolicy.GetRollbackBlockReason(found[0]) is not null)
            throw new InvalidOperationException("The selected device or installed driver changed. Refresh and review rollback again.");
    }

    private DriverDevice? FindCurrent(string instanceId)
    {
        try
        {
            var inventory = _backend.Inventory();
            return inventory.Complete ? inventory.Devices.SingleOrDefault(d => string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)) : null;
        }
        catch { return null; }
    }

    private DateTime AssertFresh(DateTime timestamp, DateTime? lastCheck = null)
    {
        var now = _utcNow();
        var age = now - timestamp;
        if (age < TimeSpan.Zero || age >= ReviewLifetime || now < lastCheck)
            throw new InvalidOperationException("This driver review expired or the clock changed. Check again.");
        return now;
    }

    private static void Report(IProgress<DriverProgress>? progress, string message) { try { progress?.Report(new(message)); } catch { } }
    private static DriverDevice Freeze(DriverDevice d) => d with { HardwareIds = d.HardwareIds.ToArray(), CompatibleIds = d.CompatibleIds.ToArray() };
    private static DriverOffer Freeze(DriverOffer o) => o with { Entries = o.Entries.ToArray() };
    private static DriverInventory Freeze(DriverInventory i) => i with { Devices = i.Devices.Select(Freeze).ToArray(), Notices = i.Notices.ToArray() };
    private static DriverSearch Freeze(DriverSearch s) => s with { Offers = s.Offers.Select(Freeze).ToArray(), Notices = s.Notices.ToArray() };
    private sealed record ScanEvidence(DriverInventory Inventory, DriverSearch Search, DateTime CreatedUtc, long Generation);
    private sealed record InventoryEvidence(DriverInventory Inventory, DateTime CreatedUtc, long Generation);
    private sealed record InstallAuthorization(DriverOffer Offer, DriverDevice Device, bool AcceptLicense, DateTime CreatedUtc, long Generation);
    private sealed record RollbackAuthorization(DriverDevice Device, DateTime CreatedUtc, long Generation);
}
