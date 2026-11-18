using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly DriverUpdateEngine _driverEngine = new(Path.Combine(AppContext.BaseDirectory, "Data", "DriverBackups"),
        restore: new WindowsSystemRestore());
    private readonly bool _driverWorkspace = Environment.GetCommandLineArgs().Skip(1).SequenceEqual(["--driver-updates"]);
    private bool _driverBusy, _driverReadinessBusy, _showInstalledDrivers, _driverPlanBusy;
    private DriverScan? _driverScan;
    private DriverInventory? _driverInventory;
    private SystemRepairReadiness? _driverReadiness;
    private object? _lastDriverResult;

    private void InitializeDriverControls()
    {
        if (_driverWorkspace)
        {
            foreach (var button in MainNavigation.Children.OfType<Button>()) button.IsEnabled = button.Tag?.ToString() == "Drivers";
            Title = "ForgeSweeper · Driver workspace";
            Loaded += (_, _) => Navigate(DriverNav, new RoutedEventArgs());
        }
        UpdateDriverButtons();
    }

    private async Task RefreshDriverReadiness()
    {
        if (_driverReadinessBusy) return;
        _driverReadinessBusy = true;
        UpdateDriverButtons();
        try
        {
            _driverReadiness = await Task.Run(_driverEngine.Inspect);
            DriverReadiness.Text = (_driverReadiness.IsElevated ? "Administrator access active" : "Standard access · installation and rollback require administrator access") +
                " · " + (_driverReadiness.RestartPending switch { true => "Restart pending; driver changes blocked", false => "No restart indicator found", _ => "Restart status unknown; driver changes blocked" });
            if (_driverReadiness.SystemDriveFreeBytes is null or < SystemRepairEngine.MinimumRepairFreeBytes)
                DriverReadiness.Text += " · Driver changes need at least 2 GiB of known Windows-drive free space";
        }
        catch (Exception ex) { _driverReadiness = null; DriverReadiness.Text = "Readiness unavailable: " + ex.Message; }
        finally { _driverReadinessBusy = false; UpdateDriverButtons(); }
    }

    private bool DriverChangeReady => _driverReadiness is { IsElevated: true, RestartPending: false, SystemDriveFreeBytes: >= SystemRepairEngine.MinimumRepairFreeBytes };

    private void UpdateDriverButtons()
    {
        if (DriverCheckButton is null) return;
        DriverCheckButton.IsEnabled = !_busy && !_driverPlanBusy;
        DriverRefreshButton.IsEnabled = !_busy && !_driverPlanBusy;
        DriverWindowsUpdateButton.IsEnabled = !_busy;
        DriverUpdatesTab.IsEnabled = !_busy && !_driverPlanBusy;
        DriverInstalledTab.IsEnabled = !_busy && !_driverPlanBusy;
        DriverUpdateGrid.IsEnabled = !_busy && !_driverPlanBusy;
        DriverInventoryGrid.IsEnabled = !_busy && !_driverPlanBusy;
        DriverLicense.IsEnabled = !_busy && !_driverPlanBusy;
        DriverElevateButton.Visibility = _driverReadiness?.IsElevated == true ? Visibility.Collapsed : Visibility.Visible;
        DriverElevateButton.IsEnabled = !_busy && !_driverReadinessBusy && !_driverPlanBusy;
        DriverInstallButton.Visibility = _showInstalledDrivers ? Visibility.Collapsed : Visibility.Visible;
        DriverRollbackButton.Visibility = _showInstalledDrivers ? Visibility.Visible : Visibility.Collapsed;
        DriverInstallButton.IsEnabled = !_busy && !_driverReadinessBusy && !_driverPlanBusy && DriverChangeReady && _driverScan is not null &&
            DriverUpdateGrid.SelectedItem is DriverOfferRow { Candidate.CanInstall: true } row &&
            (row.Candidate.Offer.EulaAccepted || DriverLicense.IsChecked == true);
        DriverRollbackButton.IsEnabled = !_busy && !_driverReadinessBusy && !_driverPlanBusy && DriverChangeReady && _driverInventory is { Complete: true } &&
            DriverInventoryGrid.SelectedItem is InstalledDriverRow installed && DriverUpdatePolicy.GetRollbackBlockReason(installed.Device) is null;
        DriverStopButton.Visibility = _driverBusy ? Visibility.Visible : Visibility.Collapsed;
        DriverStopButton.IsEnabled = _driverBusy && _cancellation?.IsCancellationRequested != true;
        DriverExportButton.IsEnabled = !_busy && _lastDriverResult is not null;
    }

    private void DriverElevateClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _dialogOpen = true;
        try
        {
            using var elevation = Elevation.Prepare();
            if (elevation.UnsignedWarning is not null && !Confirm(elevation.UnsignedWarning, "Unsigned portable build")) return;
            using var process = elevation.Start("--driver-updates", AppContext.BaseDirectory);
            StatusText.Text = "Opened a separate driver workspace. It starts no checks, downloads or installations automatically and has no schedules.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { StatusText.Text = "Administrator access cancelled. No driver action started."; }
        catch (Exception ex) { StatusText.Text = "Could not open driver workspace: " + ex.Message; }
        finally { _dialogOpen = false; }
    }

    private IProgress<DriverProgress> DriverProgressUpdates() => new CallbackProgress<DriverProgress>(p =>
    {
        _ = Dispatcher.InvokeAsync(() => { if (_driverBusy && _cancellation?.IsCancellationRequested != true) DriverStatus.Text = p.Message; });
    });

    private async Task DriverActivity(Func<CancellationToken, Task> action, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (_busy) return;
        _driverBusy = true;
        ReleasePausesForSessionChange();
        try { await RunOperation(action, operation); }
        finally { _driverBusy = false; await RefreshDriverReadiness(); UpdateDriverButtons(); }
    }

    private async void DriverCheckClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ClearDriverEvidence();
        await DriverActivity(async token =>
        {
            _driverScan = await _driverEngine.ScanAsync(DriverProgressUpdates(), token);
            _driverInventory = _driverScan.Inventory;
            DriverUpdateGrid.ItemsSource = _driverScan.Candidates.Select(c => new DriverOfferRow(c)).ToArray();
            DriverInventoryGrid.ItemsSource = _driverInventory.Devices.Select(d => new InstalledDriverRow(d)).ToArray();
            ShowDriverView(false);
            var sourceVerified = _driverScan.Search.SourceVerified && string.IsNullOrEmpty(_driverScan.Search.SourceBlockReason);
            DriverStatus.Text = $"{_driverScan.Candidates.Count:N0} driver offers returned · " + (sourceVerified
                ? $"{_driverScan.Candidates.Count(c => c.CanInstall):N0} eligible for review. Source: {_driverScan.Search.Source}."
                : "Informational results only; installation source unverified. Use Open Windows Update for driver changes.");
            DriverDetails.Text = string.Join(Environment.NewLine, _driverScan.Search.Notices.Concat(_driverInventory.Notices));
            if (!_driverScan.Search.Complete || !_driverInventory.Complete)
                DriverStatus.Text += " Check incomplete; installation is blocked.";
            else DriverStatus.Text += " Check complete.";
            SetActivityResult(_driverScan.Search.Complete ? _driverScan.Search.SourceVerified ? "Completed" : "Installation blocked" : "Incomplete", $"{_driverInventory.Devices.Count:N0} devices; {_driverScan.Candidates.Count:N0} offers; {_driverScan.Candidates.Count(c => c.CanInstall):N0} eligible. No driver change requested.");
            StatusText.Text = "Driver check finished. No Windows Update policy change, driver-package download, license acceptance or installation was requested.";
        });
        if (_driverScan is null) DriverStatus.Text = "Driver check did not finish. " + StatusText.Text;
    }

    private async void DriverRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ClearDriverEvidence();
        await DriverActivity(async token =>
        {
            DriverStatus.Text = "Reading installed devices and driver metadata…";
            _driverInventory = await _driverEngine.InventoryAsync(token);
            DriverInventoryGrid.ItemsSource = _driverInventory.Devices.Select(d => new InstalledDriverRow(d)).ToArray();
            SetActivityResult(_driverInventory.Complete ? "Completed" : "Incomplete", $"{_driverInventory.Devices.Count:N0} devices inventoried. No driver change requested.");
            ShowDriverView(true);
            DriverStatus.Text = $"{_driverInventory.Devices.Count:N0} present devices · {(_driverInventory.Complete ? "inventory complete" : "inventory incomplete; changes blocked")}. Select a device to review rollback eligibility.";
            DriverDetails.Text = string.Join(Environment.NewLine, _driverInventory.Notices);
            StatusText.Text = "Installed-device inventory read. No online update check or driver change was requested.";
        });
        if (_driverInventory is null) DriverStatus.Text = "Device inventory did not finish. " + StatusText.Text;
    }

    private void ClearDriverEvidence()
    {
        _driverScan = null; _driverInventory = null;
        DriverUpdateGrid.ItemsSource = null; DriverInventoryGrid.ItemsSource = null;
        DriverDetails.Text = ""; DriverLicense.IsChecked = false; DriverLicense.Visibility = Visibility.Collapsed;
    }

    private void DriverUpdatesClick(object sender, RoutedEventArgs e) => ShowDriverView(false);
    private void DriverInstalledClick(object sender, RoutedEventArgs e)
    {
        if (_driverInventory is null) DriverRefreshClick(sender, e); else ShowDriverView(true);
    }
    private void ShowDriverView(bool installed)
    {
        _showInstalledDrivers = installed;
        DriverUpdateGrid.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        DriverInventoryGrid.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        DriverSelectionChanged(this, new SelectionChangedEventArgs(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));
    }

    private void DriverSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DriverDetails is null) return;
        DriverLicense.IsChecked = false; DriverLicense.Visibility = Visibility.Collapsed;
        if (!_showInstalledDrivers && DriverUpdateGrid.SelectedItem is DriverOfferRow offerRow)
        {
            var c = offerRow.Candidate;
            DriverDetails.Text = $"{c.Offer.Title}\nProvider: {c.Offer.Provider}\nOffered driver date: {c.Offer.DriverDate}\nUpdate: {c.Offer.UpdateId}, revision {c.Offer.Revision}\n\n{c.Reason}\n\n" +
                (c.Device is null ? "No verified installed-device match is available for this result.\n" : DeviceDetails(c.Device)) +
                "\nAn available update is not proof your current driver needs replacement. Windows Update installs a package; device applicability is checked again before installation.\n\n" +
                (string.IsNullOrWhiteSpace(c.Offer.EulaText) ? "No additional readable license terms were supplied." : "LICENSE TERMS\n" + c.Offer.EulaText);
            DriverLicense.Visibility = !c.Offer.EulaAccepted && !string.IsNullOrWhiteSpace(c.Offer.EulaText) ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_showInstalledDrivers && DriverInventoryGrid.SelectedItem is InstalledDriverRow deviceRow)
            DriverDetails.Text = DeviceDetails(deviceRow.Device) + "\n" + deviceRow.Eligibility +
                "\n\nRollback asks Windows to use its one retained previous driver, if available. It does not automatically install an exported package. Windows will show another confirmation. No backup slot means no rollback. The current package is exported before attempting rollback.";
        else DriverDetails.Text = _showInstalledDrivers ? "Select an installed device to inspect its current driver and rollback limits." : "Check for updates, then select one to read its device match, eligibility and license terms.";
        UpdateDriverButtons();
    }
    private void DriverLicenseChanged(object sender, RoutedEventArgs e) => UpdateDriverButtons();
    private static string DeviceDetails(DriverDevice d) => $"Device: {d.Name}\nInstance: {d.InstanceId}\nClass: {d.ClassName}\nInstalled driver: {d.Provider} / {d.Version} / {d.DriverDate}\nPackage: {d.InfName}\n";

    private async void DriverInstallClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _driverPlanBusy || _driverScan is null || DriverUpdateGrid.SelectedItem is not DriverOfferRow row) return;
        var updateId = row.Candidate.Offer.UpdateId;
        var revision = row.Candidate.Offer.Revision;
        DriverInstallPlan plan;
        _driverPlanBusy = true; DriverStatus.Text = "Preparing the driver review…"; UpdateDriverButtons();
        try { plan = await _driverEngine.CreateInstallPlanAsync(_driverScan, updateId, revision, DriverLicense.IsChecked == true); }
        catch (Exception ex) { DriverStatus.Text = ex.Message; return; }
        finally { _driverPlanBusy = false; UpdateDriverButtons(); }
        if (DriverUpdateGrid.SelectedItem is not DriverOfferRow current ||
            !string.Equals(current.Candidate.Offer.UpdateId, updateId, StringComparison.OrdinalIgnoreCase) ||
            current.Candidate.Offer.Revision != revision)
        {
            DriverStatus.Text = "The selected update changed while its review was prepared. Select it again.";
            return;
        }
        var message = $"Download and install this one driver update?\n\n{plan.Offer.Title}\nDevice: {plan.Device.Name}\nCurrent: {plan.Device.Provider} / {plan.Device.Version}\n\n" +
            "The current OEM driver package will be exported and verified before installation. Devices and apps may be interrupted, and a restart may be needed. Save work and close other driver installers and Windows Update operations.\n\n" +
            "Windows installs a package for matching devices. A unique match is a snapshot, not a device lock. Do not connect or disconnect devices during the operation.\n\n" +
            "Rollback depends on Windows retaining a previous driver and may be unavailable. The exported package is recovery material, not a guaranteed automatic restore. No automatic restart will be requested.\n\n" +
            (!plan.Offer.EulaAccepted ? "You selected acceptance of the displayed license terms.\n\n" : "") +
            "Once installation begins, it must finish. Proceed?";
        if (!Confirm(message, "Review driver installation")) return;
        await DriverActivity(async token =>
        {
            EnsureReportsWritable(); ClearDriverEvidence();
            var result = await _driverEngine.InstallAsync(plan, DriverProgressUpdates(), token);
            _lastDriverResult = result;
            DisplayDriverResult(result.Result, result.Backup, result.After);
            StatusText.Text = SaveDriverReport();
        });
    }

    private async void DriverRollbackClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _driverPlanBusy || _driverInventory is null || DriverInventoryGrid.SelectedItem is not InstalledDriverRow row) return;
        var instanceId = row.Device.InstanceId;
        DriverRollbackPlan plan;
        _driverPlanBusy = true; DriverStatus.Text = "Preparing the rollback review…"; UpdateDriverButtons();
        try { plan = await _driverEngine.CreateRollbackPlanAsync(_driverInventory, instanceId); }
        catch (Exception ex) { DriverStatus.Text = ex.Message; return; }
        finally { _driverPlanBusy = false; UpdateDriverButtons(); }
        if (DriverInventoryGrid.SelectedItem is not InstalledDriverRow current ||
            !string.Equals(current.Device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
        {
            DriverStatus.Text = "The selected device changed while its review was prepared. Select it again.";
            return;
        }
        if (!Confirm($"Ask Windows to roll back this device?\n\n{DeviceDetails(plan.Device)}\nWindows chooses its retained previous driver, if one exists. Its version cannot be confirmed here in advance. The current driver will be exported first.\n\nRollback can remove the replaced unused driver package and may disconnect the device or require a restart. Save your work.\n\nYou will also review Windows' own confirmation. No automatic restart or exported-package installation is requested.", "Review driver rollback")) return;
        var owner = new WindowInteropHelper(this).Handle;
        await DriverActivity(async token =>
        {
            EnsureReportsWritable(); ClearDriverEvidence();
            var result = await _driverEngine.RollbackAsync(plan, owner, DriverProgressUpdates(), token);
            _lastDriverResult = result;
            DisplayDriverResult(result.Result, result.Backup, result.After);
            StatusText.Text = SaveDriverReport();
        });
    }

    private void DisplayDriverResult(DriverActionResult result, DriverBackup? backup, DriverDevice? after)
    {
        DriverStatus.Text = $"{result.Status}: {result.Detail}" + (result.RebootRequired ? " Restart required; restart Windows yourself when ready." : "");
        DriverDetails.Text = $"Result: {result.Status}\nHRESULT: 0x{unchecked((uint)result.HResult):X8}\nWindows reported a required restart: {result.RebootRequired}\n\n{result.Detail}\n\n" +
            (after is null ? "Installed device state could not be verified. Refresh devices after any required restart.\n" : "OBSERVED AFTER OPERATION\n" + DeviceDetails(after)) +
            (backup is null ? "\nNo verified recovery export was returned." : $"\nRecovery export: {backup.DirectoryPath}\n{backup.Files.Count:N0} hashed files. Keep this folder with the app. It is not an automatic rollback installer.");
    }

    private string SaveDriverReport()
    {
        var outcome = _lastDriverResult switch { DriverInstallResult install => install.Result, DriverRollbackResult rollback => rollback.Result, _ => null };
        SetActivityResult(outcome?.Status.ToString() ?? "Review required", $"Reviewed driver operation: {outcome?.Status}; restart required: {outcome?.RebootRequired}. See Data/Reports for device and verification details.");
        try
        {
            var folder = AppPaths.EnsureDataDirectory("Reports");
            WriteActivityReport(Path.Combine(folder, $"driver-operation-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(_lastDriverResult, JsonOptions));
            return "Driver result saved in Data\\Reports. Refresh devices or check again before another action.";
        }
        catch (Exception ex) { return "Driver action finished, but the report could not be saved. Use Export result. " + ex.Message; }
    }

    private void DriverExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _lastDriverResult is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export driver operation result", Filter = "JSON report (*.json)|*.json", FileName = $"driver-operation-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        try { File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_lastDriverResult, JsonOptions)); StatusText.Text = "Driver result exported."; }
        catch (Exception ex) { StatusText.Text = "Export failed: " + ex.Message; }
    }
}

public sealed class DriverOfferRow(DriverCandidate candidate)
{
    public DriverCandidate Candidate { get; } = candidate;
    public string Title => Candidate.Offer.Title;
    public string Device => Candidate.Device?.Name ?? "Not verified";
    public string Eligibility => Candidate.CanInstall ? "Review available" : "Windows / OEM review";
}
public sealed class InstalledDriverRow(DriverDevice device)
{
    public DriverDevice Device { get; } = device;
    public string Name => Device.Name;
    public string Version => Device.Version;
    public string Provider => Device.Provider;
    public string Eligibility => DriverUpdatePolicy.GetRollbackBlockReason(Device) ?? "Eligible for reviewed Windows rollback attempt; backup availability is not guaranteed.";
}
