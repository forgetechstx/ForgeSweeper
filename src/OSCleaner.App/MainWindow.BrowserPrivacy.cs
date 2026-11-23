using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly BrowserPrivacyEngine _browserEngine = new();
    private List<BrowserProfileRow> _browserProfiles = [];
    private List<BrowserCandidateRow> _browserCandidates = [];
    private BrowserPrivacyScan? _browserScan;
    private BrowserPrivacyResult? _browserResult;
    private bool _browserProfilesLoaded;

    private void RefreshBrowserProfilesClick(object sender, RoutedEventArgs e)
    {
        if (!_busy) RefreshBrowserProfiles();
    }

    private void RefreshBrowserProfiles()
    {
        InvalidateBrowserScan();
        var keepListPath = _dataFolder;
        try
        {
            var lists = LoadCookieKeepLists();
            var profiles = BrowserProfileCatalog.Discover();
            // Carry a pre-0.10 path-keyed list over to the stable browser+profile key.
            foreach (var profile in profiles)
            {
                if (lists.ContainsKey(profile.Id)) continue;
                if (lists.TryGetValue(BrowserProfileCatalog.LegacyId(profile), out var kept)) lists[profile.Id] = kept;
            }
            _browserProfiles = profiles.Select(p => new BrowserProfileRow(p)
            { KeepText = string.Join(Environment.NewLine, CookieKeepList.Normalize(lists.GetValueOrDefault(p.Id))) }).ToList();
        }
        catch (Exception ex)
        {
            _browserProfiles = [];
            _browserProfilesLoaded = false;
            StatusText.Text = "Cannot load cookie keep lists (" + keepListPath + "); browser preview is disabled. Review portable settings, then refresh. " + ex.Message;
            UpdateBrowserButtons();
            return;
        }
        foreach (var row in _browserProfiles) row.PropertyChanged += (_, _) => InvalidateBrowserScan();
        BrowserProfiles.ItemsSource = _browserProfiles;
        _browserProfilesLoaded = true;
        BrowserProfileSummary.Text = _browserProfiles.Count == 0
            ? "No standard Chrome, Edge, Brave or Firefox profiles found."
            : $"{_browserProfiles.Count:N0} standard profiles found. Close browsers before previewing.";
        UpdateBrowserButtons();
    }

    private string[] BrowserExclusions() => _preferences.ExcludedPaths;

    private void SaveCookieKeepClick(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: BrowserProfileRow row }) return;
        try
        {
            var domains = CookieKeepList.Normalize(row.KeepText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (!CheckCurrentPolicy()) return;
            var saved = PortableSettingsStore.Save(_dataFolder, current =>
            {
                PortableSettingsStore.RequireRevision(current, _policyRevision);
                current ??= ToPortableSettings(_preferences, LoadLegacyCookieKeepLists());
                current.CookieKeepLists.Remove(BrowserProfileCatalog.LegacyId(row.Profile));
                current.CookieKeepLists[row.Profile.Id] = domains;
                return current;
            });
            _policyRevision = saved.Serialize();
            InvalidateScan();
            row.KeepText = string.Join(Environment.NewLine, domains);
            InvalidateBrowserScan();
            StatusText.Text = "Cookie keep list saved for this profile. Preview again before cleaning.";
        }
        catch (Exception ex) { StatusText.Text = "Keep list was not saved: " + ex.Message; }
    }

    private Dictionary<string, string[]> LoadCookieKeepLists() =>
        PortableSettingsStore.Read(_dataFolder)?.CookieKeepLists ?? LoadLegacyCookieKeepLists();

    private Dictionary<string, string[]> LoadLegacyCookieKeepLists() =>
        CookieKeepListStore.Load(Path.Combine(_dataFolder, "cookie-keep-lists.json"));

    private void CookieKeepTextChanged(object sender, TextChangedEventArgs e) => InvalidateBrowserScan();

    private void BrowserOptionsChanged(object sender, RoutedEventArgs e) => InvalidateBrowserScan();

    private void InvalidateBrowserScan()
    {
        _browserScan = null;
        _browserCandidates = [];
        if (BrowserReviewGrid is null) return;
        BrowserReviewGrid.ItemsSource = null;
        BrowserNotes.Visibility = Visibility.Collapsed;
        BrowserSummary.Text = "Choose profiles and data, then preview what can be cleaned.";
        UpdateBrowserButtons();
    }

    private void UpdateBrowserButtons()
    {
        if (BrowserPreviewButton is null) return;
        BrowserOptions.IsEnabled = !_busy;
        BrowserProfiles.IsEnabled = !_busy;
        BrowserRefreshButton.IsEnabled = !_busy;
        BrowserReviewGrid.IsEnabled = !_busy;
        BrowserPreviewButton.IsEnabled = !_busy && _browserProfiles.Any(p => p.Selected) &&
            (BrowserCookies.IsChecked == true || BrowserHistory.IsChecked == true);
        BrowserCleanButton.IsEnabled = !_busy && _browserScan is not null && _browserCandidates.Any(c => c.Selected);
        BrowserExportButton.IsEnabled = !_busy && _browserResult is not null;
        BrowserCancel.Visibility = _busy && !_repairBusy && !_driverBusy ? Visibility.Visible : Visibility.Collapsed;
        var selected = _browserCandidates.Where(c => c.Selected).ToArray();
        BrowserSelection.Text = _browserScan is null ? "Preview required before cleaning." :
            $"{selected.Length:N0} databases · {selected.Sum(c => c.Candidate.Records):N0} cookies / visits selected";
    }

    private async void BrowserPreviewClick(object sender, RoutedEventArgs e)
    {
        if (_busy || !CheckCurrentPolicy()) return;
        var kinds = new List<BrowserDataKind>();
        if (BrowserCookies.IsChecked == true) kinds.Add(BrowserDataKind.Cookies);
        if (BrowserHistory.IsChecked == true) kinds.Add(BrowserDataKind.History);
        BrowserPrivacyRequest[] requests;
        try { requests = _browserProfiles.Where(p => p.Selected).SelectMany(p => kinds.Select(k => new BrowserPrivacyRequest(p.Profile, k,
            k == BrowserDataKind.Cookies ? CookieKeepList.Normalize(p.KeepText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : []))).ToArray(); }
        catch (Exception ex) { StatusText.Text = "Check your cookie keep lists: " + ex.Message; return; }
        if (requests.Length == 0) return;
        var exclusions = BrowserExclusions();
        InvalidateBrowserScan();
        await RunOperation(async token =>
        {
            BrowserSummary.Text = "Checking closed-browser databases…";
            StatusText.Text = "Previewing record counts. No cookie values or browsing URLs are displayed or saved.";
            var result = await Task.Run(() => _browserEngine.Scan(requests, exclusions, token), token);
            SetActivityResult(result.Notices.Count > 0 ? "Completed with skips" : "Completed", $"{result.Candidates.Count:N0} databases; {result.Candidates.Sum(c => c.Records):N0} removable records; {result.Candidates.Sum(c => c.KeptRecords):N0} kept cookies; {result.Notices.Count:N0} skips. Preview only.");
            _browserScan = result;
            _browserCandidates = result.Candidates.Select(c => new BrowserCandidateRow(c)).ToList();
            foreach (var row in _browserCandidates) row.PropertyChanged += (_, _) => UpdateBrowserButtons();
            BrowserReviewGrid.ItemsSource = _browserCandidates;
            BrowserSummary.Text = $"{result.Candidates.Count:N0} databases ready · {result.Notices.Count:N0} skipped. Review your selection below.";
            ShowBrowserNotes(result.Notices.Select(n => $"{n.Browser} / {n.Profile} / {n.Data}: {n.Message}"));
            StatusText.Text = "Preview complete. No browser records changed. Counts are cookies or visits; history cleanup also removes related metadata.";
        });
        if (_browserScan is null) BrowserSummary.Text = "Preview did not finish. Try again when the browser is closed.";
    }

    private async void BrowserCleanClick(object sender, RoutedEventArgs e)
    {
        if (_busy || !CheckCurrentPolicy() || _browserScan is null) return;
        BrowserReviewGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        BrowserReviewGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var selected = _browserCandidates.Where(c => c.Selected).Select(c => c.Candidate).ToArray();
        if (selected.Length == 0) return;
        var scan = _browserScan;
        var message = $"Remove the selected browser data from {selected.Length:N0} databases?\n\n" +
            string.Join("\n", selected.Select(c => $"{c.Profile.BrowserName} / {c.Profile.ProfileName}: {c.Kind} ({c.Records:N0} to remove, {c.KeptRecords:N0} kept)")) +
            "\n\nThis removes the previewed records. Kept-site cookies remain; selected history is cleared, including history metadata. There is no undo. Saved passwords, bookmarks and downloaded files are preserved.";
        if (selected.Any(c => c.Kind == BrowserDataKind.Cookies)) message += "\n\nClearing cookies can sign you out and reset website preferences.";
        if (selected.Any(c => c.Kind == BrowserDataKind.History && c.Profile.Family == BrowserFamily.Firefox))
            message += "\n\nFirefox history cleanup also removes unbookmarked download-list entries.";
        message += "\n\nCloud sync can restore records. This is local cleanup, not guaranteed secure erasure.";
        if (!Confirm(message, "Review browser cleanup")) return;
        if (_busy || !ReferenceEquals(scan, _browserScan)) { StatusText.Text = "The browser plan changed. Preview again."; return; }
        var exclusions = BrowserExclusions();
        await RunOperation(async token =>
        {
            EnsureReportsWritable();
            // Consume the UI plan even if a lower-level failure interrupts cleaning.
            _browserScan = null;
            BrowserSummary.Text = "Cleaning reviewed browser databases…";
            var result = await Task.Run(() => PortableSettingsStore.WithReviewedPolicy(_dataFolder, _policyRevision, () => _browserEngine.Clean(scan, selected.Select(c => c.Id).ToArray(), exclusions, token)));
            _browserResult = result;
            _browserCandidates = [];
            BrowserReviewGrid.ItemsSource = null;
            BrowserSummary.Text = $"{result.RemovedRecords:N0} cookies / visits removed · {result.CleanedDatabases:N0} databases cleaned · {result.Items.Count(i => i.Status == "Skipped"):N0} skipped." +
                (result.Cancelled ? " Cancelled; completed categories remain cleaned." : " Preview again to clean more.");
            ShowBrowserNotes(result.Items.Select(i => $"{i.Browser} / {i.Profile} / {i.Data} — {i.Status}: {i.Detail}"));
            StatusText.Text = SaveBrowserReport(result);
        });
        if (_browserScan is null) UpdateBrowserButtons();
    }

    private void ShowBrowserNotes(IEnumerable<string> lines)
    {
        BrowserNotesText.Text = string.Join(Environment.NewLine, lines);
        BrowserNotes.Visibility = BrowserNotesText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowserNotes.IsExpanded = true;
    }

    private string SaveBrowserReport(BrowserPrivacyResult result)
    {
        SetActivityResult(result.Cancelled ? "Cancelled / partial" : result.Items.Any(i => i.Status == "Skipped") ? "Completed with skips" : "Completed", $"{result.RemovedRecords:N0} records removed; {result.CleanedDatabases:N0} databases cleaned; kept-site cookies preserved. See Data/Reports for outcomes.");
        try
        {
            var folder = AppPaths.EnsureDataDirectory("Reports");
            WriteActivityReport(Path.Combine(folder, $"browser-privacy-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(result, JsonOptions));
            return $"Browser cleanup results saved in {folder}. Reports contain counts and outcomes, never cookie values or browsing URLs.";
        }
        catch (Exception ex) { return "Browser cleanup finished, but the report could not be saved. Use Export results. " + ex.Message; }
    }

    private void BrowserExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _browserResult is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export browser cleanup results", Filter = "JSON report (*.json)|*.json", FileName = $"browser-privacy-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        try { File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_browserResult, JsonOptions)); StatusText.Text = "Browser results exported to " + dialog.FileName; }
        catch (Exception ex) { StatusText.Text = "Could not export results: " + ex.Message; }
    }
}

public sealed class BrowserProfileRow(BrowserProfile profile) : ObservableRow
{
    private bool _selected = true;
    public string KeepText { get; set; } = "";
    public BrowserProfile Profile { get; } = profile;
    public string Name => Profile.BrowserName;
    public string Detail => Profile.ProfileName;
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Changed(); } }
}

public sealed class BrowserCandidateRow(BrowserPrivacyCandidate candidate) : ObservableRow
{
    private bool _selected = true;
    public BrowserPrivacyCandidate Candidate { get; } = candidate;
    public string Browser => Candidate.Profile.BrowserName;
    public string Profile => Candidate.Profile.ProfileName;
    public string Data => Candidate.Kind.ToString();
    public string Count => $"{Candidate.Records:N0} remove / {Candidate.KeptRecords:N0} keep";
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Changed(); } }
}
