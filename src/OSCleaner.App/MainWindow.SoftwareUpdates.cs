using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly SoftwareUpdateEngine _softwareEngine = new(new OSCleaner.Windows.WindowsSoftwareUpdateBackend());
    private readonly bool _softwareWorkspace = Environment.GetCommandLineArgs().Skip(1).SequenceEqual(["--software-updates"]);
    private bool _softwareBusy, _softwareReadinessBusy;
    private SoftwareUpdateReadiness? _softwareReadiness;
    private SoftwareUpdateCheck? _softwareCheck;
    private SoftwareUpdateResult? _softwareResult;

    private void InitializeSoftwareControls()
    {
        if (_softwareWorkspace)
        {
            foreach (var button in MainNavigation.Children.OfType<Button>()) button.IsEnabled = button.Tag?.ToString() == "Software";
            Title = "ForgeSweeper · Software workspace";
            Loaded += (_, _) => Navigate(SoftwareNav, new RoutedEventArgs());
        }
        UpdateSoftwareButtons();
    }

    private async Task RefreshSoftwareReadiness()
    {
        if (_softwareReadinessBusy) return;
        _softwareReadinessBusy = true;
        UpdateSoftwareButtons();
        try
        {
            _softwareReadiness = await Task.Run(_softwareEngine.Inspect);
            var state = _softwareReadiness;
            SoftwareReadiness.Text = (state.Available ? "WinGet available" : "WinGet unavailable") +
                (string.IsNullOrWhiteSpace(state.ProviderVersion) ? "" : " · " + state.ProviderVersion) +
                "\n" + state.Detail;
            if (state.Available)
            {
                SoftwareReadiness.Text += "\n" + (state.RestartPending switch
                {
                    true => "Restart pending; updates are blocked until it is resolved.",
                    false => "No pending restart found in the checked indicators.",
                    _ => "Restart status unknown; updates are blocked."
                });
                SoftwareReadiness.Text += " Windows-drive free space: " +
                    (state.SystemDriveFreeBytes is long bytes ? FormatBytes(bytes) : "unavailable") + ".";
                if (state.SystemDriveFreeBytes is null or < SoftwareUpdatePolicy.MinimumFreeBytes)
                    SoftwareReadiness.Text += " Updates need at least 2 GiB of confirmed Windows-drive free space.";
            }
        }
        catch (Exception ex)
        {
            _softwareReadiness = null;
            SoftwareReadiness.Text = "WinGet readiness could not be checked. No update was started. " + ex.Message;
        }
        finally { _softwareReadinessBusy = false; UpdateSoftwareButtons(); }
    }

    private async void SoftwareRefreshClick(object sender, RoutedEventArgs e)
    {
        if (!_busy) await RefreshSoftwareReadiness();
    }

    private bool SoftwareChangeReady => _softwareReadiness is
        { Available: true, CanInstall: true, RestartPending: false, SystemDriveFreeBytes: >= SoftwareUpdatePolicy.MinimumFreeBytes };

    private void UpdateSoftwareButtons()
    {
        if (SoftwareCheckButton is null) return;
        SoftwareCheckButton.IsEnabled = !_busy && !_softwareReadinessBusy && _softwareReadiness?.Available == true;
        SoftwareRefreshButton.IsEnabled = !_busy && !_softwareReadinessBusy;
        SoftwareGrid.IsEnabled = !_busy;
        SoftwareAgreements.IsEnabled = !_busy;
        SoftwareInstallButton.IsEnabled = !_busy && !_softwareReadinessBusy && SoftwareChangeReady &&
            _softwareCheck is { Complete: true } && SoftwareGrid.SelectedItem is SoftwareUpdateRow row &&
            SoftwareUpdatePolicy.GetBlockReason(row.Offer) is null &&
            (row.Offer.Agreements.Count == 0 || SoftwareAgreements.IsChecked == true);
        SoftwareStopButton.Visibility = _softwareBusy ? Visibility.Visible : Visibility.Collapsed;
        SoftwareStopButton.IsEnabled = _softwareBusy && _cancellation?.IsCancellationRequested != true;
        SoftwareExportButton.IsEnabled = !_busy && _softwareResult is not null;
    }

    private IProgress<SoftwareUpdateProgress> SoftwareProgressUpdates() => new CallbackProgress<SoftwareUpdateProgress>(progress =>
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_softwareBusy && _cancellation?.IsCancellationRequested != true) SoftwareStatus.Text = progress.Message;
        });
    });

    private async Task SoftwareActivity(Func<CancellationToken, Task> action, [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (_busy) return;
        _softwareBusy = true;
        ReleasePausesForSessionChange();
        try { await RunOperation(action, operation); }
        finally { _softwareBusy = false; await RefreshSoftwareReadiness(); UpdateSoftwareButtons(); }
    }

    private void ClearSoftwareEvidence()
    {
        _softwareCheck = null;
        SoftwareGrid.ItemsSource = null;
        SoftwareDetails.Text = "";
        SoftwareAgreements.IsChecked = false;
        SoftwareAgreements.Visibility = Visibility.Collapsed;
    }

    private async void SoftwareCheckClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _softwareReadiness?.Available != true) return;
        ClearSoftwareEvidence();
        _softwareResult = null;
        await SoftwareActivity(async token =>
        {
            SoftwareStatus.Text = "Checking supported installed apps against the existing official WinGet community catalog…";
            _softwareCheck = await _softwareEngine.CheckAsync(SoftwareProgressUpdates(), token);
            SetActivityResult(_softwareCheck.Complete ? "Completed" : "Incomplete", $"{_softwareCheck.Offers.Count:N0} offers; {_softwareCheck.Notices.Count:N0} notes. No installer requested.");
            var rows = _softwareCheck.Offers.Select(offer => new SoftwareUpdateRow(offer)).ToArray();
            SoftwareGrid.ItemsSource = rows;
            SoftwareGrid.SelectedItem = null;
            SoftwareStatus.Text = $"{rows.Length:N0} app offers · {rows.Count(row => SoftwareUpdatePolicy.GetBlockReason(row.Offer) is null):N0} eligible for review." +
                (_softwareCheck.Complete ? " Select one app to inspect its update." : " Check incomplete; installation is blocked. Check again before updating.");
            SoftwareDetails.Text = string.Join(Environment.NewLine, _softwareCheck.Notices);
            if (SoftwareDetails.Text.Length == 0) SoftwareDetails.Text = rows.Length == 0
                ? "No supported updates were returned. This does not establish that every installed application is up to date."
                : "Select one app to read its versions, source, installer details and package agreements.";
            StatusText.Text = "Software check finished. No application installation or agreement acceptance was requested. WinGet may have refreshed its cache and logs.";
        });
        if (_softwareCheck is null) SoftwareStatus.Text = "Software check did not finish. " + StatusText.Text;
    }

    private void SoftwareSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SoftwareDetails is null) return;
        SoftwareAgreements.IsChecked = false;
        SoftwareAgreements.Visibility = Visibility.Collapsed;
        if (SoftwareGrid.SelectedItem is SoftwareUpdateRow row)
        {
            SoftwareDetails.Text = SoftwareOfferDetails(row.Offer);
            SoftwareAgreements.Visibility = row.Offer.Agreements.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else SoftwareDetails.Text = "Select one app to inspect the proposed update.";
        UpdateSoftwareButtons();
    }

    private void SoftwareAgreementsChanged(object sender, RoutedEventArgs e) => UpdateSoftwareButtons();

    private static string SoftwareOfferDetails(SoftwareUpdateOffer offer)
    {
        var text = new StringBuilder();
        text.AppendLine(offer.Name).AppendLine("Package: " + offer.PackageId)
            .AppendLine($"Version: {offer.Installed.Version} → {offer.AvailableVersion}")
            .AppendLine("Publisher: " + offer.Publisher)
            .AppendLine("Installed publisher: " + offer.Installed.Publisher)
            .AppendLine("Channel: " + (string.IsNullOrWhiteSpace(offer.Channel) ? "default" : offer.Channel))
            .AppendLine($"Installed scope / type: {offer.Installed.Scope} / {offer.Installed.InstallerType}")
            .AppendLine($"Proposed scope / type: {offer.Installer.Scope} / {offer.Installer.Type}");
        if (!string.IsNullOrWhiteSpace(offer.Installer.NestedType)) text.AppendLine("Nested installer type: " + offer.Installer.NestedType);
        text.AppendLine($"Architecture / locale: {offer.Installer.Architecture} / {offer.Installer.Locale}")
            .AppendLine("Installer elevation: " + offer.Installer.Elevation)
            .AppendLine($"\nSource: {offer.Source.Name} ({offer.Source.Id})")
            .AppendLine($"Source type / origin: {offer.Source.Type} / {offer.Source.Origin}")
            .AppendLine("Source address: " + offer.Source.Argument)
            .AppendLine("Source trust: " + offer.Source.TrustLevel)
            .AppendLine("\n" + (SoftwareUpdatePolicy.GetBlockReason(offer) ?? "Eligible for individual review. The package will be resolved again before installation."));
        if (!string.IsNullOrWhiteSpace(offer.Description)) text.AppendLine("\n" + offer.Description);
        if (!string.IsNullOrWhiteSpace(offer.License)) text.AppendLine("\nLicense: " + offer.License);
        if (!string.IsNullOrWhiteSpace(offer.LicenseUrl)) text.AppendLine("License URL: " + offer.LicenseUrl);
        if (!string.IsNullOrWhiteSpace(offer.ReleaseNotesUrl)) text.AppendLine("Release notes URL: " + offer.ReleaseNotesUrl);
        if (offer.Agreements.Count > 0)
        {
            text.AppendLine("\nPACKAGE AGREEMENTS");
            foreach (var agreement in offer.Agreements)
            {
                text.AppendLine(agreement.Label).AppendLine(agreement.Text);
                if (!string.IsNullOrWhiteSpace(agreement.Url)) text.AppendLine(agreement.Url);
                text.AppendLine();
            }
        }
        text.AppendLine("\nSave work and close this app before updating. Its vendor installer may close applications, uninstall the old version, request administrator permission, or require a restart. ForgeSweeper provides no guaranteed software rollback.");
        return text.ToString();
    }

    private async void SoftwareInstallClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _softwareCheck is null || SoftwareGrid.SelectedItem is not SoftwareUpdateRow row) return;
        var check = _softwareCheck;
        SoftwareUpdatePlan plan;
        var acceptAgreements = SoftwareAgreements.IsChecked == true;
        SetBusy(true);
        try { plan = await _softwareEngine.CreateInstallPlanAsync(check, row.Offer.PackageId, acceptAgreements); }
        catch (Exception ex) { SoftwareStatus.Text = ex.Message; return; }
        finally { SetBusy(false); }
        if (!ReferenceEquals(check, _softwareCheck)) { SoftwareStatus.Text = "The software review changed. Check again."; return; }
        var offer = plan.Offer;
        var message = $"Update this one installed app?\n\n{offer.Name}\nPackage: {offer.PackageId}\nVersion: {offer.Installed.Version} → {offer.AvailableVersion}\nPublisher: {offer.Publisher}\nInstalled publisher: {offer.Installed.Publisher}\n" +
            $"Source: {offer.Source.Name}\n{offer.Source.Argument}\nScope: {offer.Installer.Scope}\nInstaller: {offer.Installer.Type}\n\n" +
            "Save your work and close the selected app. Its vendor installer may close applications, uninstall the old version, request Windows administrator permission, or require a restart. There is no guaranteed rollback.\n\n" +
            "WinGet will download and run the reviewed update. ForgeSweeper will not add sources, accept source agreements, or request an automatic restart. Once the installer begins, it must be allowed to finish.\n\n" +
            (offer.Agreements.Count > 0 ? "You selected acceptance of the displayed package agreements for this update.\n\n" : "") +
            "Proceed?";
        if (!Confirm(message, "Review software update")) return;
        if (_busy || !ReferenceEquals(check, _softwareCheck)) { SoftwareStatus.Text = "The software review changed. Check and review again."; return; }
        var completed = false;
        await SoftwareActivity(async token =>
        {
            EnsureReportsWritable();
            ClearSoftwareEvidence();
            _softwareResult = null;
            SoftwareStatus.Text = "Preparing the reviewed software update…";
            _softwareResult = await _softwareEngine.InstallAsync(plan, SoftwareProgressUpdates(), token);
            completed = true;
            DisplaySoftwareResult(_softwareResult);
            StatusText.Text = SaveSoftwareReport(_softwareResult);
        });
        if (!completed) SoftwareStatus.Text = "The software operation did not return a result. " + StatusText.Text + " Check installed state before another attempt.";
    }

    private void DisplaySoftwareResult(SoftwareUpdateResult result)
    {
        var outcome = result.Outcome;
        SoftwareStatus.Text = $"{outcome.Status}: {outcome.Detail}" + (outcome.RebootRequired ? " Restart required; restart Windows yourself when ready." : "");
        SoftwareDetails.Text = $"{result.Offer.Name}\nPackage: {result.Offer.PackageId}\nReviewed: {result.Before.Version} → {result.Offer.AvailableVersion}\n" +
            $"Result: {outcome.Status}\nHRESULT: 0x{unchecked((uint)outcome.HResult):X8}\nInstaller error: {outcome.InstallerErrorCode}\nRestart required: {outcome.RebootRequired}\n" +
            $"Started: {result.StartedUtc.ToLocalTime():g}\nFinished: {result.CompletedUtc.ToLocalTime():g}\n\n{outcome.Detail}\n\n" +
            (result.After is null ? "The installed version could not be verified. Check the app and Windows installed-apps inventory before trying again."
                : $"OBSERVED AFTER OPERATION\nInstalled version: {result.After.Version}\nPublisher: {result.After.Publisher}\nScope / type: {result.After.Scope} / {result.After.InstallerType}") +
            "\n\nNo automatic rollback is available. Run a fresh check before another update.";
    }

    private string SaveSoftwareReport(SoftwareUpdateResult result)
    {
        SetActivityResult(result.Outcome.Status.ToString(), $"Reviewed software update: {result.Outcome.Status}; restart required: {result.Outcome.RebootRequired}. See Data/Reports for package and verification details.");
        try
        {
            var folder = AppPaths.EnsureDataDirectory("Reports");
            WriteActivityReport(Path.Combine(folder, $"software-update-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(result, JsonOptions));
            return "Software update result saved in Data\\Reports. Run a fresh check before another update.";
        }
        catch (Exception ex) { return "The software operation finished, but its report could not be saved. Use Export result. " + ex.Message; }
    }

    private void SoftwareExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _softwareResult is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export software update result", Filter = "JSON report (*.json)|*.json", FileName = $"software-update-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        var result = _softwareResult;
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        try { File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(result, JsonOptions)); StatusText.Text = "Software update result exported."; }
        catch (Exception ex) { StatusText.Text = "Export failed: " + ex.Message; }
    }
}

public sealed class SoftwareUpdateRow(SoftwareUpdateOffer offer)
{
    public SoftwareUpdateOffer Offer { get; } = offer;
    public string Name => Offer.Name;
    public string InstalledVersion => Offer.Installed.Version;
    public string AvailableVersion => Offer.AvailableVersion;
    public string Publisher => Offer.Publisher;
    public string Eligibility => SoftwareUpdatePolicy.GetBlockReason(Offer) is null ? "Review available" : "Review outside ForgeSweeper";
}
