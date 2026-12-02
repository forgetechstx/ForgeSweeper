using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow : Window
{
    private readonly CleanupEngine _engine = new();
    private readonly ResourceMonitor _monitor = new();
    private readonly ObservableCollection<CategoryRow> _categories = [];
    private List<FileRow> _files = [];
    private ScanResult? _scan;
    private ScanOptions? _scanOptions;
    private CleanupResult? _lastCleanup;
    private CancellationTokenSource? _cancellation;
    private bool _busy, _batchSelection, _monitorBusy, _dialogOpen;
    private long _sessionBytes, _selectedBytes;
    private int _selectedCount, _hiddenSelected;
    private string _reviewFilter = "";
    private bool HasReviewablePlan => _scan is not null && _files.Count > 0;
    private DateTime _observedSettingsWriteUtc;
    private long _lastFullPolicyCheck;
    private string? _policyRevision;
    private bool _policyUnreadable, _canResetDamagedPolicy;
    private DateTime _promptSnoozedUntilUtc;
    private Preferences _preferences = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private DateTime _nextMonitor = DateTime.Now.AddMinutes(15);
    private DateTime _nextSchedule = DateTime.MaxValue;
    private readonly string _dataFolder = AppPaths.DataFolder;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public MainWindow()
    {
        InitializeComponent();
        BuildVersionText.Text = $"PORTABLE / v{StartupSplash.BuildVersion}";
        InitializeProcessControls();
        InitializeRepairControls();
        InitializeDriverControls();
        InitializeSoftwareControls();
        foreach (var target in CleanupCatalog.CreateDefault())
        {
            var row = new CategoryRow(target);
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CategoryRow.Selected)) InvalidateScan(); };
            _categories.Add(row);
        }
        CategoryList.ItemsSource = _categories;
        FolderPath.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LoadPreferences();
        UpdateSchedule();
        Loaded += async (_, _) =>
        {
            if (!_repairWorkspace && !_driverWorkspace && !_softwareWorkspace) _timer.Start();
            await RefreshDrives();
        };
        _timer.Tick += TimerTick;
        Closing += (_, e) =>
        {
            if (_pauseActionBusy) { _closeRequestedDuringPause = true; e.Cancel = true; StatusText.Text = "Finishing the app action and resuming paused processes. Close again in a moment."; return; }
            if (_busy) { _cancellation?.Cancel(); e.Cancel = true; StatusText.Text = _recycleBusy ? "Waiting for Windows to finish the Recycle Bin request. Completed deletions cannot be undone; close again afterward." : _softwareBusy ? "Waiting for the active software operation to finish. An installer already started must finish; close again afterward." : _driverBusy ? "Waiting for the active Windows driver operation to finish. Close again afterward." : _repairBusy ? "Windows is still working. ForgeSweeper will skip remaining checks; close again after the current command finishes." : "Stopping the current operation. Close again once it finishes."; return; }
            // Only release pauses when the window is actually closing. A cancelled close
            // must leave the user's pauses in place.
            ReleasePausesForSessionChange();
            _timer.Stop(); DisposeProcessControls(); _monitor.Dispose();
        };
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (_repairWorkspace && button.Tag?.ToString() != "Repair") return;
        if (_driverWorkspace && button.Tag?.ToString() != "Drivers") return;
        if (_softwareWorkspace && button.Tag?.ToString() != "Software") return;
        foreach (var page in new FrameworkElement[] { OverviewPage, CleanerPage, BrowserPage, StoragePage, MonitorPage, SystemPage, RepairPage, DriverPage, SoftwarePage, SettingsPage, ActivityPage, RecyclePage }) page.Visibility = Visibility.Collapsed;
        if (button.Parent is Panel panel)
            foreach (var nav in panel.Children.OfType<Button>()) nav.Background = System.Windows.Media.Brushes.Transparent;
        button.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 72, 62));
        switch (button.Tag?.ToString())
        {
            case "Overview":
                OverviewPage.Visibility = Visibility.Visible;
                PageTitle.Text = "Maintenance overview";
                PageEyebrow.Text = "PC STATUS";
                _ = RefreshOverview();
                break;
            case "Cleaner": CleanerPage.Visibility = Visibility.Visible; PageTitle.Text = "Make space for what matters."; PageEyebrow.Text = "YOUR PC, A LITTLE LIGHTER"; break;
            case "Browser": BrowserPage.Visibility = Visibility.Visible; PageTitle.Text = "Leave less of a trail."; PageEyebrow.Text = "BROWSER PRIVACY"; if (!_browserProfilesLoaded && !_busy) RefreshBrowserProfiles(); break;
            case "Storage": StoragePage.Visibility = Visibility.Visible; PageTitle.Text = "Every byte has a story."; PageEyebrow.Text = "STORAGE EXPLORER"; break;
            case "Monitor": MonitorPage.Visibility = Visibility.Visible; PageTitle.Text = "A pulse on your PC."; PageEyebrow.Text = "LIVE APP MONITOR"; _ = RefreshMonitor(); break;
            case "System": SystemPage.Visibility = Visibility.Visible; PageTitle.Text = "Your apps, in one place."; PageEyebrow.Text = "STARTUP & APPS"; if (SystemGrid.ItemsSource is null) LoadStartup(sender, e); break;
            case "Repair": RepairPage.Visibility = Visibility.Visible; PageTitle.Text = "Understand before you repair."; PageEyebrow.Text = "SYSTEM REPAIR"; if (!_busy) _ = RefreshRepairReadiness(); break;
            case "Drivers": DriverPage.Visibility = Visibility.Visible; PageTitle.Text = "Review before updating."; PageEyebrow.Text = "DRIVER UPDATES"; if (!_busy) _ = RefreshDriverReadiness(); break;
            case "Software": SoftwarePage.Visibility = Visibility.Visible; PageTitle.Text = "Update one app at a time."; PageEyebrow.Text = "SOFTWARE UPDATES"; if (!_busy) _ = RefreshSoftwareReadiness(); break;
            case "Recycle": RecyclePage.Visibility = Visibility.Visible; PageTitle.Text = "Review before you empty."; PageEyebrow.Text = "RECYCLE BIN"; break;
            case "Activity": ActivityPage.Visibility = Visibility.Visible; PageTitle.Text = "Your recent activity."; PageEyebrow.Text = "ACTIVITY HISTORY"; _ = RefreshActivity(); break;
            case "Settings": SettingsPage.Visibility = Visibility.Visible; PageTitle.Text = "A cleaner that fits you."; PageEyebrow.Text = "PREFERENCES"; break;
        }
    }

    private ScanOptions CreateOptions(bool defaultsOnly = false) => new(
        _categories.Where(c => defaultsOnly ? c.Target.SelectedByDefault : c.Selected).Select(c => c.Target).ToArray(),
        _preferences.ExcludedPaths, _preferences.MinimumAgeHours);

    private async void ScanClick(object sender, RoutedEventArgs e) => await ScanForReview(false);

    private async Task ScanForReview(bool thresholdReview)
    {
        if (_busy) return;
        if (!CheckCurrentPolicy()) return;
        if (thresholdReview)
        {
            if (HasReviewablePlan || _preferences.CleanupPromptMiB == 0) return;
            foreach (var row in _categories) row.Selected = row.Target.SelectedByDefault;
        }
        CleanupPrompt.Visibility = Visibility.Collapsed;
        var options = CreateOptions();
        if (options.Targets.Count == 0) { StatusText.Text = "Select at least one cleanup category first."; return; }
        InvalidateScan();
        await RunOperation(async token =>
        {
            ScanHeadline.Text = "Looking for a little breathing room…";
            var result = await Task.Run(() => _engine.Scan(options, Progress(), token), token);
            LoadReviewRows(result, options);
            ScanHeadline.Text = result.Files.Count == 0 ? "All clear in the selected categories." : $"Found {FormatBytes(result.TotalBytes)} of breathing room.";
            ScanDescription.Text = "Review the files below, then choose what to clean. File identity, size and timestamps are checked again.";
            LastScanText.Text = $"Last scan {DateTime.Now:t} · {result.Files.Count:N0} files · {result.Notices.Count:N0} notes";
            NoticesText.Text = string.Join(Environment.NewLine, result.Notices.Select(n => $"{n.Category}: {n.Message}"));
            NoticesExpander.Visibility = result.Notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReviewButton.IsEnabled = result.Files.Count > 0;
            ExportButton.IsEnabled = true;
            UpdateSelection();
            SetActivityResult(result.Notices.Count == 0 ? "Completed" : "Completed with notes", $"{result.Files.Count:N0} eligible files; {FormatBytes(result.TotalBytes)}; {result.Notices.Count:N0} notes. No files changed.");
            StatusText.Text = "Scan complete. No files have been changed.";
        }, nameof(ScanClick), thresholdReview ? "Cleanup threshold review" : "Manual");
        if (thresholdReview && HasReviewablePlan) ReviewClick(this, new RoutedEventArgs());
        if (_scan is null) ScanHeadline.Text = "Ready for another scan.";
    }

    private void LoadReviewRows(ScanResult result, ScanOptions options)
    {
        _scan = result;
        _scanOptions = options;
        _lastCleanup = null;
        FileSearch.Clear();
        _files = result.Files.Select(f => new FileRow(f)).ToList();
        CountSelectedFiles();
        foreach (var row in _files) row.PropertyChanged += FileSelectionChanged;
        FilesGrid.ItemsSource = _files;
        FilterFiles(null!, null!);
        UpdateCategoryTotals();
    }

    private IProgress<ScanProgress> Progress() => new CallbackProgress<ScanProgress>(p =>
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_busy) StatusText.Text = $"{p.Category} · {p.FileCount:N0} files · {FormatBytes(p.TotalBytes)}";
        });
    });

    private async void CleanClick(object sender, RoutedEventArgs e)
    {
        if (_busy || !CheckCurrentPolicy() || _scan is null || _scanOptions is null) return;
        FilesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        FilesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_files.Any(row => row.Selected && !MatchesReviewFilter(row)))
        {
            StatusText.Text = "Clear the path filter to review all selected files before cleaning.";
            return;
        }
        var selected = _files.Where(f => f.Selected).Select(f => f.File).ToArray();
        if (selected.Length == 0) return;
        var privacy = selected.Any(f => _categories.Any(c => c.Target.Id == f.TargetId && c.Target.Group.Contains("Privacy", StringComparison.OrdinalIgnoreCase)));
        var message = $"Permanently delete {selected.Length:N0} selected files ({FormatBytes(selected.Sum(f => f.SizeBytes))})?\n\nFiles are not moved to the Recycle Bin. Files that were replaced, have changed size or timestamps, are in use, or are excluded will be skipped.";
        var scan = _scan; var options = _scanOptions;
        if (privacy) message += "\n\nRecent-document shortcuts will be removed. Original documents remain intact. This is ordinary deletion, not secure erasure.";
        if (!Confirm(message, "Review cleanup")) return;
        if (!ReferenceEquals(scan, _scan) || _busy) { StatusText.Text = "The cleanup plan changed. Please scan and review again."; return; }
        await RunOperation(async token =>
        {
            EnsureReportsWritable();
            _lastCleanup = await Task.Run(() => PortableSettingsStore.WithReviewedPolicy(_dataFolder, _policyRevision, () => _engine.Clean(scan, selected.Select(f => f.FullPath).ToArray(), options, Progress(), token)));
            _sessionBytes += _lastCleanup.DeletedBytes;
            SessionCleaned.Text = FormatBytes(_sessionBytes);
            var reportStatus = await SaveCleanupReportAsync(_lastCleanup);
            var deleted = _lastCleanup.Items.Where(i => i.Status == "Deleted").Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _files.Where(f => deleted.Contains(f.File.FullPath)))
                row.PropertyChanged -= FileSelectionChanged;
            _files = _files.Where(f => !deleted.Contains(f.File.FullPath)).ToList();
            FilesGrid.ItemsSource = _files;
            FilterFiles(null!, null!);
            CountSelectedFiles();
            UpdateCategoryTotals();
            ScanHeadline.Text = $"{FormatBytes(_lastCleanup.DeletedBytes)} cleared. Room to breathe.";
            ScanDescription.Text = $"{_lastCleanup.DeletedCount:N0} deleted · {_lastCleanup.SkippedCount:N0} skipped" + (_lastCleanup.Cancelled ? " · Cancelled; completed deletions remain applied." : ".");
            NoticesText.Text = string.Join(Environment.NewLine, _lastCleanup.Items.Where(i => i.Status != "Deleted").Take(100).Select(i => $"{i.Status}: {i.Path} — {i.Detail}"));
            NoticesExpander.Visibility = _lastCleanup.SkippedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            // A cleanup consumes the plan. The next cleanup requires fresh evidence.
            _scan = null; _scanOptions = null;
            UpdateSelection();
            StatusText.Text = reportStatus;
            await RefreshDrives();
        });
    }

    private async Task RunOperation(Func<CancellationToken, Task> action, [CallerMemberName] string operation = "", string trigger = "Manual")
    {
        if (_busy) return;
        _cancellation = new CancellationTokenSource(); SetBusy(true); StatusText.Text = "Working…";
        BeginActivity(operation, trigger);
        try { await action(_cancellation.Token); }
        catch (OperationCanceledException) { SetActivityResult("Cancelled", "Stopped; completed changes may remain. Review the operation report."); StatusText.Text = "Operation cancelled."; }
        catch (Exception ex) { SetActivityResult("Failed / review required", "Operation did not finish normally. Inspect its page and any saved report before retrying."); StatusText.Text = "Operation could not finish: " + ex.Message; MessageBox.Show(this, ex.Message, "ForgeSweeper", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { FinishActivity(); _cancellation.Dispose(); _cancellation = null; SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CleanupPrompt.IsEnabled = !busy;
        ScanButton.IsEnabled = !busy; CategoryList.IsEnabled = !busy; SettingsPage.IsEnabled = !busy; FilesGrid.IsEnabled = !busy;
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = busy && !_repairBusy && !_driverBusy && !_softwareBusy ? Visibility.Visible : Visibility.Collapsed;
        StorageCancel.Visibility = busy && !_repairBusy && !_driverBusy && !_softwareBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
        UpdateProcessButtons();
        UpdateBrowserButtons();
        UpdateRecycleButtons();
        UpdateRepairButtons();
        UpdateDriverButtons();
        UpdateSoftwareButtons();
        if (_softwareBusy) BrowserCancel.Visibility = Visibility.Collapsed;
        if (OverviewPage.Visibility == Visibility.Visible) ShowOverviewResults();
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        _cancellation?.Cancel();
        if (_repairBusy) { RepairRunStatus.Text = "Stopping after the current Windows command. It will be allowed to finish; repairs already made are not rolled back."; RepairStopButton.IsEnabled = false; }
        if (_driverBusy) { DriverStatus.Text = "Stopping at the next safe boundary. An active Windows install or rollback must finish; completed changes are not undone."; DriverStopButton.IsEnabled = false; }
        if (_softwareBusy) { SoftwareStatus.Text = "Stopping at the next safe boundary. An active vendor installer must finish; completed changes are not undone."; SoftwareStopButton.IsEnabled = false; }
    }
    private bool Confirm(string message, string title)
    {
        _dialogOpen = true;
        try { return MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes; }
        finally { _dialogOpen = false; }
    }
    private void CategoriesClick(object sender, RoutedEventArgs e) { CategoryScroll.Visibility = Visibility.Visible; ReviewPanel.Visibility = Visibility.Collapsed; }
    private void DiscardReviewClick(object sender, RoutedEventArgs e)
    {
        if (_busy || !HasReviewablePlan) return;
        InvalidateScan();
        CategoriesClick(sender, e);
        StatusText.Text = "Cleanup plan discarded.";
    }
    private void ReviewClick(object sender, RoutedEventArgs e) { CategoryScroll.Visibility = Visibility.Collapsed; ReviewPanel.Visibility = Visibility.Visible; }
    private void FilterFiles(object sender, TextChangedEventArgs e)
    {
        _reviewFilter = FileSearch.Text.Trim();
        if (FilesGrid?.ItemsSource is null) return;
        var view = CollectionViewSource.GetDefaultView(FilesGrid.ItemsSource);
        view.Filter = _reviewFilter.Length == 0 ? null : item => item is FileRow row && MatchesReviewFilter(row);
        _hiddenSelected = _reviewFilter.Length == 0 ? 0 : _files.Count(row => row.Selected && !MatchesReviewFilter(row));
        UpdateSelection();
    }
    private bool MatchesReviewFilter(FileRow row) =>
        row.File.FullPath.Contains(_reviewFilter, StringComparison.OrdinalIgnoreCase);

    private void SelectVisible(object sender, RoutedEventArgs e) => SelectVisibleFiles(true);
    private void ClearVisible(object sender, RoutedEventArgs e) => SelectVisibleFiles(false);
    private void SelectVisibleFiles(bool selected)
    {
        if (_busy) return;
        _batchSelection = true;
        foreach (var row in FilesGrid.Items.OfType<FileRow>()) row.Selected = selected;
        _batchSelection = false; UpdateSelection();
    }
    private void FileSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not FileRow row || e.PropertyName != nameof(FileRow.Selected)) return;
        _selectedCount += row.Selected ? 1 : -1;
        if (!MatchesReviewFilter(row)) _hiddenSelected += row.Selected ? 1 : -1;
        _selectedBytes += row.Selected ? row.File.SizeBytes : -row.File.SizeBytes;
        if (!_batchSelection) UpdateSelection();
    }

    private void CountSelectedFiles()
    {
        _selectedCount = 0;
        _selectedBytes = 0;
        _hiddenSelected = 0;
        foreach (var row in _files)
        {
            if (!row.Selected) continue;
            _selectedCount++;
            if (!MatchesReviewFilter(row)) _hiddenSelected++;
            _selectedBytes += row.File.SizeBytes;
        }
    }

    private void UpdateCategoryTotals()
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in _files)
            totals[row.File.TargetId] = totals.GetValueOrDefault(row.File.TargetId) + row.File.SizeBytes;
        foreach (var category in _categories)
            category.Summary = category.Selected ? FormatBytes(totals.GetValueOrDefault(category.Target.Id)) : "Not scanned";
    }

    private void UpdateSelection()
    {
        if (CleanButton is null) return;
        var bytes = _selectedBytes;
        var count = _selectedCount;
        TotalSize.Text = _scan is null ? "—" : FormatBytes(bytes);
        FileCount.Text = _scan is null ? "Scan to create a fresh plan" : $"{count:N0} of {_files.Count:N0} files selected";
        SelectionText.Text = _scan is null ? $"Files newer than {_preferences.MinimumAgeHours} hours are protected." : $"{count:N0} selected · {FormatBytes(bytes)}";
        if (_scan is not null && _hiddenSelected > 0)
            SelectionText.Text = $"{_hiddenSelected:N0} selected files hidden. Clear the filter to review.";
        CleanButton.IsEnabled = !_busy && HasReviewablePlan && count > 0 && _hiddenSelected == 0;
        DiscardReviewButton.IsEnabled = !_busy && HasReviewablePlan;
    }
    private void InvalidateScan()
    {
        _scan = null;
        _scanOptions = null;
        foreach (var row in _files) row.PropertyChanged -= FileSelectionChanged;
        _files = [];
        CountSelectedFiles();
        if (FilesGrid is not null) FilesGrid.ItemsSource = null;
        foreach (var category in _categories) category.Summary = "—";
        if (ReviewButton is not null) ReviewButton.IsEnabled = false;
        if (ExportButton is not null) ExportButton.IsEnabled = _lastCleanup is not null;
        if (NoticesExpander is not null) NoticesExpander.Visibility = Visibility.Collapsed;
        if (ScanHeadline is not null) { ScanHeadline.Text = "A fresh start begins with a scan."; ScanDescription.Text = "Find temporary files and old caches. Review everything before cleaning."; }
        UpdateSelection();
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || (_scan is null && _lastCleanup is null)) return;
        var dialog = new SaveFileDialog { Title = "Export cleanup report", Filter = "JSON report (*.json)|*.json", FileName = $"ForgeSweeper-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        var scan = _scan; var cleanup = _lastCleanup;
        try
        {
            // A large scan can serialize to tens of megabytes; keep the window responsive.
            await Task.Run(() => WriteExportFile(dialog.FileName, output =>
            {
                if (cleanup is not null) JsonSerializer.Serialize(output, cleanup, JsonOptions);
                else JsonSerializer.Serialize(output, scan, JsonOptions);
            }));
            StatusText.Text = "Report exported to " + dialog.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not export report"); }
    }
    private static void WriteExportFile(string path, Action<Stream> write, bool guardPortablePath = false)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                created = true;
                write(stream);
            }
            if (guardPortablePath && PathSafety.HasReparseAncestor(staging))
                throw new IOException("The report directory changed.");
            File.Move(staging, path, overwrite: !guardPortablePath);
            created = false;
        }
        finally
        {
            if (created && File.Exists(staging) && (!guardPortablePath || !PathSafety.HasReparseAncestor(staging)))
                File.Delete(staging);
        }
    }

    private void EnsureReportsWritable()
    {
        var folder = AppPaths.EnsureDataDirectory("Reports");
        var probe = Path.Combine(folder, $".write-check-{Guid.NewGuid():N}");
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }
    private async Task<string> SaveCleanupReportAsync(CleanupResult result)
    {
        SetActivityResult(result.Cancelled ? "Cancelled / partial" : result.SkippedCount > 0 ? "Completed with skips" : "Completed", $"{result.DeletedCount:N0} files deleted; {FormatBytes(result.DeletedBytes)}; {result.SkippedCount:N0} skipped. Completed deletions remain applied.");
        try
        {
            var path = await Task.Run(() =>
            {
                var reports = AppPaths.EnsureDataDirectory("Reports");
                var destination = Path.Combine(reports, $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
                WriteExportFile(destination, output => JsonSerializer.Serialize(output, result, JsonOptions), guardPortablePath: true);
                return destination;
            });
            _activityReportFile = Path.GetFileName(path);
            var folder = Path.GetDirectoryName(path);
            return $"Cleanup complete. Report saved in {folder}";
        }
        catch (Exception ex) { return "Cleanup finished, but its report could not be saved. Use Export report. " + ex.Message; }
    }
    private async Task RefreshDrives()
    {
        var drives = await Task.Run(SystemTools.GetDrives);
        var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var drive = drives.FirstOrDefault(d => string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase));
        if (drive is not null) { DriveFree.Text = FormatBytes(drive.FreeBytes); DriveCapacity.Text = $"free of {FormatBytes(drive.TotalBytes)} on {drive.Name}"; }
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = "Choose a folder to analyze" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) == true) FolderPath.Text = dialog.FolderName; }
        finally { _dialogOpen = false; }
    }
    private async void AnalyzeClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return; var folder = FolderPath.Text;
        await RunOperation(async token =>
        {
            StorageSummary.Text = "Reading file sizes…";
            var result = await Task.Run(() => SystemTools.AnalyzeFolder(folder, token), token);
            SetActivityResult(result.Truncated ? "Partial / limit reached" : result.SkippedCount > 0 ? "Completed with skips" : "Completed", $"{result.FileCount:N0} files; {FormatBytes(result.TotalBytes)}; {result.SkippedCount:N0} skipped. Read-only storage scan.");
            StorageGrid.ItemsSource = result.Files.Select(f => new { Path = f.FullPath, Size = FormatBytes(f.SizeBytes), Detail = f.LastWriteUtc.ToLocalTime().ToString("g") }).ToArray();
            StorageSummary.Text = $"{result.FileCount:N0} files · {FormatBytes(result.TotalBytes)} · {result.SkippedCount:N0} skipped · largest {result.Files.Count:N0} shown" + (result.Truncated ? " · scan limit reached" : "");
            StatusText.Text = "Storage analysis complete. No files changed.";
        });
    }
    private async void DuplicatesClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return; var folder = FolderPath.Text;
        await RunOperation(async token =>
        {
            StorageSummary.Text = "Comparing file content with SHA-256…";
            var result = await Task.Run(() => SystemTools.FindDuplicates(folder, token), token);
            SetActivityResult(result.Truncated ? "Partial / limit reached" : result.SkippedCount > 0 ? "Completed with skips" : "Completed", $"{result.Groups.Count:N0} duplicate groups; {result.ScannedFiles:N0} files scanned; {result.SkippedCount:N0} skipped. No deletion requested.");
            StorageGrid.ItemsSource = result.Groups.SelectMany((g, index) => g.Paths.Select(path => new { Path = path, Size = FormatBytes(g.SizeBytes), Detail = $"Group {index + 1} · {g.Paths.Count} copies" })).ToArray();
            StorageSummary.Text = $"{result.Groups.Count:N0} duplicate groups · {result.ScannedFiles:N0} scanned · {result.SkippedCount:N0} skipped" + (result.Truncated ? " · scan limit reached" : "");
            StatusText.Text = "Identical content found by SHA-256. Hard links may also appear. No files changed.";
        });
    }
    private async void LoadStartup(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RunOperation(async _ =>
        {
            var entries = await Task.Run(SystemTools.GetStartupEntries);
            SystemGrid.ItemsSource = entries.Select(s => new { s.Name, Details = s.Command, s.Source }).ToArray();
            SetActivityResult("Completed", $"{entries.Count:N0} startup entries inventoried. Presence does not imply enabled status; no settings changed.");
            SystemSummary.Text = $"{entries.Count:N0} Run/RunOnce and startup-folder entries. Presence does not imply enabled status.";
            StatusText.Text = "Startup inventory loaded. Windows settings controls enabled state.";
        });
    }
    private async void LoadApps(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RunOperation(async _ =>
        {
            var entries = await Task.Run(SystemTools.GetInstalledApplications);
            SystemGrid.ItemsSource = entries.Select(a => new { a.Name, Details = a.Version, Source = a.Publisher }).ToArray();
            SetActivityResult("Completed", $"{entries.Count:N0} desktop applications inventoried. Store apps excluded; no software changed.");
            SystemSummary.Text = $"{entries.Count:N0} installed desktop applications. Store apps are not included in this inventory.";
            StatusText.Text = "Installed app inventory loaded.";
        });
    }
    private void OpenStartup(object s, RoutedEventArgs e) => Launch("ms-settings:startupapps");
    private void OpenApps(object s, RoutedEventArgs e) => Launch("ms-settings:appsfeatures");
    private void OpenUpdates(object s, RoutedEventArgs e) => Launch("ms-settings:windowsupdate");
    private void TaskManagerClick(object s, RoutedEventArgs e) => Launch(Path.Combine(Environment.SystemDirectory, "Taskmgr.exe"));
    private void Launch(string destination)
    {
        try { Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open Windows tool"); }
    }

    private PortableSettings? ReadEffectiveSettings(bool migrate)
    {
        var legacyPath = Path.Combine(_dataFolder, "preferences.json");
        var stored = PortableSettingsStore.Read(_dataFolder);
        var preferences = stored is null ? new Preferences() : ToPreferences(stored);
        if (stored is null && File.Exists(legacyPath))
        {
            if (PathSafety.HasReparseAncestor(legacyPath)) throw new IOException("Legacy preferences cannot be linked.");
            using var stream = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > PortableSettings.MaximumBytes) throw new InvalidDataException("Legacy preferences are too large.");
            preferences = JsonSerializer.Deserialize<Preferences>(stream) ?? throw new InvalidDataException("Empty legacy preferences.");
        }
        if (preferences.MinimumAgeHours is not (24 or 168) || preferences.ExcludedPaths is null ||
            !TimeOnly.TryParseExact(preferences.ScheduleTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("Invalid preferences");
        foreach (var exclusion in preferences.ExcludedPaths) ValidateExclusion(exclusion, requireExists: false);
        if (stored is not null || (!File.Exists(legacyPath) && !File.Exists(Path.Combine(_dataFolder, "cookie-keep-lists.json"))))
            return stored;
        var legacy = PortableSettings.Parse(ToPortableSettings(preferences, LoadLegacyCookieKeepLists()).Serialize());
        return migrate ? PortableSettingsStore.Save(_dataFolder, current => current ?? legacy) : legacy;
    }

    private void LoadPreferences()
    {
        try
        {
            var stored = ReadEffectiveSettings(migrate: true);
            _preferences = stored is null ? new() : ToPreferences(stored);
            _policyRevision = stored?.Serialize();
            _policyUnreadable = false;
            _canResetDamagedPolicy = false;
        }
        catch (Exception ex)
        {
            _preferences = new();
            _policyUnreadable = true;
            _canResetDamagedPolicy = ex is InvalidDataException or JsonException or ArgumentException;
            StatusText.Text = "Cleaning is paused. Import a settings backup or reset settings to restore your cleanup policy.";
        }
        ResetSettingsButton.Visibility = _canResetDamagedPolicy ? Visibility.Visible : Visibility.Collapsed;
        AgeSelect.SelectedIndex = _preferences.MinimumAgeHours == 168 ? 1 : 0;
        ExclusionsBox.Text = string.Join(Environment.NewLine, _preferences.ExcludedPaths);
        ApplyPromptSetting();
        MonitorEnabled.IsChecked = _preferences.MonitorEnabled;
        ScheduleEnabled.IsChecked = _preferences.ScheduleEnabled;
        ScheduleTime.Text = _preferences.ScheduleTime;
        ScheduleAction.SelectedIndex = _preferences.AutoClean ? 1 : 0;
    }
    private bool CheckCurrentPolicy()
    {
        try
        {
            if (!_policyUnreadable && PortableSettingsStore.Read(_dataFolder)?.Serialize() == _policyRevision) return true;
        }
        catch (Exception) { }
        LoadPreferences();
        InvalidateScan();
        InvalidateBrowserScan();
        _browserProfilesLoaded = false;
        if (BrowserPage.Visibility == Visibility.Visible) RefreshBrowserProfiles();
        UpdateSchedule();
        if (!_policyUnreadable) StatusText.Text = "Portable settings changed. Review the refreshed settings and scan again.";
        return false;
    }

    private void SavePreferences(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!TimeOnly.TryParseExact(ScheduleTime.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        { MessageBox.Show(this, "Enter the daily time as HH:mm, for example 18:30.", "Check schedule time"); return; }
        var exclusions = ExclusionsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        try { exclusions = exclusions.Select(path => ValidateExclusion(path, requireExists: true)).ToArray(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check exclusions"); return; }
        var autoClean = ScheduleEnabled.IsChecked == true && ScheduleAction.SelectedIndex == 1;
        if (autoClean && (!_preferences.ScheduleEnabled || !_preferences.AutoClean))
        {
            if (!Confirm("Enable unattended daily cleaning while ForgeSweeper is open?\n\nOnly default cache categories will be permanently deleted after the scheduled scan. Your exclusions and minimum age apply. A report will be saved beside the app. Privacy categories will not be included.", "Enable scheduled cleaning")) return;
        }
        var preferences = new Preferences
        {
            MinimumAgeHours = int.Parse(((ComboBoxItem)AgeSelect.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture),
            CleanupPromptMiB = int.Parse((string)PromptThreshold.SelectedValue, CultureInfo.InvariantCulture),
            ExcludedPaths = exclusions, MonitorEnabled = MonitorEnabled.IsChecked == true,
            ScheduleEnabled = ScheduleEnabled.IsChecked == true, ScheduleTime = time.ToString("HH:mm", CultureInfo.InvariantCulture), AutoClean = autoClean
        };
        try
        {
            if (!CheckCurrentPolicy()) return;
            var saved = PortableSettingsStore.Save(_dataFolder, current =>
            {
                PortableSettingsStore.RequireRevision(current, _policyRevision);
                return ToPortableSettings(preferences, current?.CookieKeepLists ?? LoadLegacyCookieKeepLists());
            });
            _policyRevision = saved.Serialize();
            _preferences = preferences; ApplyPromptSetting(); InvalidateScan(); InvalidateBrowserScan(); UpdateSchedule(); _nextMonitor = DateTime.Now.AddMinutes(15);
            StatusText.Text = "Preferences saved beside the app. Scan again to apply the new rules.";
        }
        catch (Exception ex) { MessageBox.Show(this, "Preferences were not saved: " + ex.Message, "Portable folder is not writable"); }
    }
    private void ApplyPromptSetting()
    {
        PromptThreshold.SelectedValue = _preferences.CleanupPromptMiB.ToString(CultureInfo.InvariantCulture);
        CleanupPrompt.Visibility = Visibility.Collapsed;
    }

    private void ShowCleanupPrompt(ScanResult scan, long eligibleBytes, int thresholdMiB, DateTime nowUtc)
    {
        if (HasReviewablePlan || thresholdMiB <= 0 || eligibleBytes < thresholdMiB * 1024L * 1024 || nowUtc < _promptSnoozedUntilUtc)
        {
            CleanupPrompt.Visibility = Visibility.Collapsed;
            return;
        }
        CleanupPromptText.Text = $"{FormatBytes(eligibleBytes)} of eligible caches found. Review a fresh scan?";
        var details = scan.Files.GroupBy(file => file.Category)
            .Select(group => (Category: group.Key, Count: group.Count(), Bytes: group.Sum(file => file.SizeBytes)))
            .OrderByDescending(group => group.Bytes)
            .Select(group => $"{group.Category} · {group.Count:N0} files · {FormatBytes(group.Bytes)}");
        CleanupPromptDetails.Text = string.Join(Environment.NewLine, details.Concat(
            scan.Notices.Select(note => $"{note.Category} · {note.Message}")));
        CleanupPromptWhen.Text = $"Scan details · {scan.CompletedUtc.ToLocalTime():g}";
        CleanupPrompt.Visibility = Visibility.Visible;
    }

    internal bool VerifyCleanupPrompt()
    {
        const long threshold = 1024L * 1024 * 1024;
        var now = DateTime.UtcNow;
        var candidate = new FileCandidate("cache", "Test cache", @"C:\fixture\cache", @"C:\fixture", threshold, now, now);
        var sample = new ScanResult([candidate], [new ScanNotice("Test cache", "Skipped a fixture location.")], now, now);
        ShowCleanupPrompt(sample, threshold, 0, now);
        if (CleanupPrompt.Visibility != Visibility.Collapsed) return false;
        ShowCleanupPrompt(sample, threshold - 1, 1024, now);
        if (CleanupPrompt.Visibility != Visibility.Collapsed) return false;
        ShowCleanupPrompt(sample, threshold, 1024, now);
        if (CleanupPrompt.Visibility != Visibility.Visible || CleanButton.IsEnabled) return false;
        SnoozeThresholdClick(this, new RoutedEventArgs());
        ShowCleanupPrompt(sample, threshold, 1024, now.AddMinutes(59));
        if (CleanupPrompt.Visibility != Visibility.Collapsed) return false;
        ShowCleanupPrompt(sample, threshold, 1024, now.AddMinutes(61));
        return CleanupPrompt.Visibility == Visibility.Visible && _scan is null && !CleanButton.IsEnabled
            && CleanupPromptDetails.Text.Contains("Test cache") && CleanupPromptDetails.Text.Contains("Skipped a fixture location.");
    }

    internal bool VerifyCleanupReview()
    {
        // Exercise the same grid, selection logic and reminder guards as a fresh manual scan.
        var now = DateTime.UtcNow;
        var item = new FileCandidate("cache", "Cache", @"C:\fixture\a.tmp", @"C:\fixture", 256L * 1024 * 1024, now, now);
        var populated = new ScanResult([item], [], now, now);
        var options = CreateOptions(defaultsOnly: true);
        _promptSnoozedUntilUtc = default;
        FileSearch.Text = "a previous path";
        LoadReviewRows(populated, options);
        if (FileSearch.Text != "" || FilesGrid.Items.Count != 1 || !CleanButton.IsEnabled) return false;
        FileSearch.Text = "unrelated";
        if (_hiddenSelected != 1 || FilesGrid.Items.Count != 0 || CleanButton.IsEnabled) return false;
        FileSearch.Clear();
        if (_hiddenSelected != 0 || !CleanButton.IsEnabled) return false;
        DiscardReviewClick(this, new RoutedEventArgs());
        if (HasReviewablePlan || CleanButton.IsEnabled) return false;
        LoadReviewRows(new ScanResult([], [], now, now), options);
        ShowCleanupPrompt(populated, item.SizeBytes, 256, now);
        return !HasReviewablePlan && CleanupPrompt.Visibility == Visibility.Visible && !CleanButton.IsEnabled;
    }

    private void SnoozeThresholdClick(object sender, RoutedEventArgs e)
    {
        _promptSnoozedUntilUtc = DateTime.UtcNow.AddHours(1);
        CleanupPrompt.Visibility = Visibility.Collapsed;
    }

    private async void ReviewThresholdClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogOpen || CleanupPrompt.Visibility != Visibility.Visible) return;
        Navigate(CleanNav, e);
        await ScanForReview(true);
    }

    private void UpdateSchedule()
    {
        _nextSchedule = DateTime.MaxValue;
        if (_preferences.ScheduleEnabled && TimeOnly.TryParseExact(_preferences.ScheduleTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            _nextSchedule = DailySchedule.GetNextRun(DateTime.Now, time);
        }
        ScheduleStatus.Text = _preferences.ScheduleEnabled ? $"Next job: {_nextSchedule:g} · app must remain open" : "No schedule active.";
    }
    private async void TimerTick(object? sender, EventArgs e)
    {
        if (OverviewPage.Visibility == Visibility.Visible) ShowOverviewResults();
        if (_dialogOpen || _softwareWorkspace || _softwareBusy) return;
        if (MonitorPage.Visibility == Visibility.Visible) await RefreshMonitor();
        if (_busy || _dialogOpen) return;
        var now = DateTime.Now;
        var scheduled = _preferences.ScheduleEnabled && now >= _nextSchedule;
        var monitoring = (_preferences.MonitorEnabled || _preferences.CleanupPromptMiB > 0) && now >= _nextMonitor;
        // The metadata hint keeps idle windows in sync without parsing a settings file every tick.
        // Scheduled work and every destructive entry point still check the full policy.
        DateTime settingsWriteUtc;
        try { settingsWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(_dataFolder, PortableSettingsStore.FileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { settingsWriteUtc = DateTime.MinValue; }
        var fullCheckDue = Stopwatch.GetElapsedTime(_lastFullPolicyCheck) >= TimeSpan.FromMinutes(1);
        if (!scheduled && !monitoring && !fullCheckDue && settingsWriteUtc == _observedSettingsWriteUtc) return;
        _observedSettingsWriteUtc = settingsWriteUtc;
        _lastFullPolicyCheck = Stopwatch.GetTimestamp();
        if (!CheckCurrentPolicy() || (!scheduled && !monitoring)) return;
        var autoClean = scheduled && _preferences.AutoClean;
        if (autoClean && HasReviewablePlan)
        {
            // Never let an unattended cleanup delete files while the user is editing a
            // reviewed plan. Defer to the next scheduled occurrence instead.
            UpdateSchedule();
            ScheduleStatus.Text = "Scheduled cleanup postponed: a reviewed cleanup plan is open. Review or discard it; the job will run at its next scheduled time.";
            return;
        }
        if (scheduled) UpdateSchedule();
        _nextMonitor = now.AddMinutes(15);
        var options = CreateOptions(defaultsOnly: true);
        // A scheduled operation must never replace a review the user is editing.
        await RunOperation(async token =>
        {
            if (autoClean) EnsureReportsWritable();
            var result = await Task.Run(() => _engine.Scan(options, Progress(), token), token);
            if (!autoClean)
            {
                token.ThrowIfCancellationRequested();
                if (!CheckCurrentPolicy())
                {
                    SetActivityResult("Refresh required", "Cleanup settings changed during the scan.");
                    return;
                }
                var totalBytes = result.TotalBytes;
                ShowCleanupPrompt(result, totalBytes, _preferences.CleanupPromptMiB, DateTime.UtcNow);
                SetActivityResult(result.Notices.Count > 0 ? "Completed with notes" : "Completed", $"{result.Files.Count:N0} eligible files; {FormatBytes(totalBytes)}; {result.Notices.Count:N0} notes. Scan only.");
                StatusText.Text = $"{(scheduled ? "Scheduled scan" : "Monitor")}: {FormatBytes(totalBytes)} eligible in default cache categories. Open Cleaner and scan to review.";
                ScheduleStatus.Text = $"Last check {DateTime.Now:t}: {FormatBytes(totalBytes)} found. Next job: {(_nextSchedule == DateTime.MaxValue ? "none" : _nextSchedule.ToString("g"))}";
                return;
            }
            CleanupPrompt.Visibility = Visibility.Collapsed;
            // Invalidate a manual plan before any background deletion.
            InvalidateScan();
            _lastCleanup = await Task.Run(() => PortableSettingsStore.WithReviewedPolicy(_dataFolder, _policyRevision, () => _engine.Clean(result, result.Files.Select(f => f.FullPath).ToArray(), options, Progress(), token)));
            _sessionBytes += _lastCleanup.DeletedBytes; SessionCleaned.Text = FormatBytes(_sessionBytes);
            ExportButton.IsEnabled = true;
            StatusText.Text = await SaveCleanupReportAsync(_lastCleanup);
            ScheduleStatus.Text = $"Last scheduled clean {DateTime.Now:t}: {FormatBytes(_lastCleanup.DeletedBytes)} deleted, {_lastCleanup.SkippedCount:N0} skipped. Next: {_nextSchedule:g}";
            await RefreshDrives();
        }, autoClean ? "Scheduled cleanup" : scheduled ? "Scheduled scan" : "Monitoring scan", scheduled ? "Scheduled while open" : "Monitoring while open");
    }

    private static string ValidateExclusion(string path, bool requireExists)
    {
        if (path.IndexOfAny(['*', '?']) >= 0) throw new ArgumentException("Exclusions must be absolute local paths without wildcards.");
        var normalized = PathSafety.Normalize(path);
        // Saving a mistyped or short-name exclusion would silently protect nothing, so
        // resolve it against the existing filesystem before it is stored.
        return requireExists ? PathSafety.GetExistingCanonicalPath(normalized) : normalized;
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"]; double amount = bytes; var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{amount.ToString(unit == 0 ? "N0" : "0.0", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}

public sealed class Preferences
{
    public int MinimumAgeHours { get; set; } = 24;
    public string[] ExcludedPaths { get; set; } = [];
    public bool MonitorEnabled { get; set; }
    public int CleanupPromptMiB { get; set; }
    public bool ScheduleEnabled { get; set; }
    public string ScheduleTime { get; set; } = "18:00";
    public bool AutoClean { get; set; }
}
public abstract class ObservableRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
internal sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
public sealed class CategoryRow(CleanupTarget target) : ObservableRow
{
    private bool _selected = target.SelectedByDefault;
    private string _summary = "—";
    public CleanupTarget Target { get; } = target;
    public string Name => Target.Name;
    public string Description => Target.Description;
    public string Group => Target.Group.ToUpperInvariant();
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Changed(); } }
    public string Summary { get => _summary; set { _summary = value; Changed(); } }
}
public sealed class FileRow(FileCandidate file) : ObservableRow
{
    private bool _selected = true;
    public FileCandidate File { get; } = file;
    public string Size => MainWindow.FormatBytes(File.SizeBytes);
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Changed(); } }
}
