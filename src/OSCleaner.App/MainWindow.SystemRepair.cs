using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly SystemRepairEngine _repairEngine = new();
    private readonly bool _repairWorkspace = Environment.GetCommandLineArgs().Skip(1).SequenceEqual(["--system-repair"]);
    private SystemRepairReadiness? _repairReadiness;
    private SystemRepairReport? _repairReport;
    private readonly List<RepairResultRow> _repairRows = [];
    private bool _repairBusy, _readinessBusy;
    private DateTime _repairStarted;
    private readonly System.Windows.Threading.DispatcherTimer _repairClock = new() { Interval = TimeSpan.FromSeconds(1) };

    private void InitializeRepairControls()
    {
        _repairClock.Tick += (_, _) => RepairElapsed.Text = $"Elapsed {DateTime.UtcNow - _repairStarted:hh\\:mm\\:ss} · Windows commands can take a long time. Keep the app open.";
        if (_repairWorkspace)
        {
            foreach (var button in MainNavigation.Children.OfType<Button>()) button.IsEnabled = button.Tag?.ToString() == "Repair";
            Title = "ForgeSweeper · Repair workspace";
            Loaded += (_, _) => Navigate(RepairNav, new RoutedEventArgs());
        }
        UpdateRepairButtons();
    }

    private async Task RefreshRepairReadiness()
    {
        if (_readinessBusy) return;
        _readinessBusy = true;
        try
        {
            _repairReadiness = await Task.Run(_repairEngine.Inspect);
            RepairAccess.Text = _repairReadiness.IsElevated ? "Administrator access active" : "Standard access · diagnostics need administrator permission";
            RepairReadiness.Text = $"{_repairReadiness.WindowsVersion}\n" +
                (_repairReadiness.RestartPending switch { true => "Restart pending: restart Windows before diagnostics or repairs.", false => "No pending restart found in the checked indicators.", null => "Restart status unknown: repair actions are blocked." }) +
                $"\nWindows drive free space: {(_repairReadiness.SystemDriveFreeBytes is long bytes ? FormatBytes(bytes) : "unavailable")}";
            RepairReadinessNotes.Text = string.Join(" ", _repairReadiness.Notices);
            if (_repairReadiness.SystemDriveFreeBytes is null || _repairReadiness.SystemDriveFreeBytes < SystemRepairEngine.MinimumRepairFreeBytes)
                RepairReadinessNotes.Text += " Repairs are blocked until at least 2 GiB of Windows-drive free space can be confirmed; Windows may need more.";
        }
        catch (Exception ex) { _repairReadiness = null; RepairReadiness.Text = "Readiness could not be checked: " + ex.Message; }
        finally { _readinessBusy = false; UpdateRepairButtons(); }
    }

    private async void RepairRefreshClick(object sender, RoutedEventArgs e)
    {
        if (!_busy) await RefreshRepairReadiness();
    }

    private void UpdateRepairButtons()
    {
        if (RepairDiagnoseButton is null) return;
        RepairDiagnoseButton.IsEnabled = !_busy && !_readinessBusy && _repairReadiness is { IsElevated: true, RestartPending: not true };
        RepairMode.IsEnabled = !_busy;
        RepairRefreshButton.IsEnabled = !_busy && !_readinessBusy;
        RepairElevateButton.Visibility = _repairReadiness?.IsElevated == true ? Visibility.Collapsed : Visibility.Visible;
        RepairElevateButton.IsEnabled = !_busy && !_readinessBusy;
        RepairResultsGrid.IsEnabled = !_repairBusy;
        RepairReviewButton.IsEnabled = !_busy && !_readinessBusy && _repairReadiness is { IsElevated: true, RestartPending: false, SystemDriveFreeBytes: >= SystemRepairEngine.MinimumRepairFreeBytes } &&
            _repairReport is not null && RepairResultsGrid.SelectedItem is RepairResultRow row &&
            row.Result.Tool.Operation is RepairOperation.ScanComponentStore or RepairOperation.VerifySystemFiles &&
            row.Result.Tool.ExitCode == 0 && !row.Result.Tool.OutputTruncated &&
            row.Result.Assessment.Finding is RepairFinding.IssuesFound or RepairFinding.NeedsReview;
        RepairExportButton.IsEnabled = !_busy && _repairRows.Count > 0;
        RepairStopButton.Visibility = _repairBusy ? Visibility.Visible : Visibility.Collapsed;
        RepairStopButton.IsEnabled = _repairBusy && _cancellation?.IsCancellationRequested != true;
    }

    private void RepairElevateClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _dialogOpen = true;
        try
        {
            using var elevation = Elevation.Prepare();
            if (elevation.UnsignedWarning is not null && !Confirm(elevation.UnsignedWarning, "Unsigned portable build")) return;
            using var process = elevation.Start("--system-repair", AppContext.BaseDirectory);
            StatusText.Text = "Opened a separate repair workspace. It starts no checks or repairs automatically; schedules are disabled there.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { StatusText.Text = "Administrator access was cancelled. No diagnostic or repair was started."; }
        catch (Exception ex) { StatusText.Text = "Could not open administrator workspace: " + ex.Message; }
        finally { _dialogOpen = false; }
    }

    private IProgress<RepairProgress> RepairProgressUpdates() => new CallbackProgress<RepairProgress>(p =>
    {
        _ = Dispatcher.InvokeAsync(() => { if (_repairBusy) { RepairRunStatus.Text = p.Message; StatusText.Text = RepairCatalog.Get(p.Operation).DisplayCommand; } });
    });

    private void StartRepairActivity()
    {
        _repairBusy = true; _repairStarted = DateTime.UtcNow;
        RepairElapsed.Text = "Starting Windows command…"; _repairClock.Start();
        ReleasePausesForSessionChange();
    }

    private async Task EndRepairActivity()
    {
        _repairClock.Stop(); _repairBusy = false;
        RepairElapsed.Text = $"Finished after {DateTime.UtcNow - _repairStarted:hh\\:mm\\:ss}. Review the result and Windows output.";
        await RefreshRepairReadiness(); UpdateRepairButtons();
    }

    private async void RepairDiagnoseClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        RepairOperation[] operations = RepairMode.SelectedIndex switch
        {
            1 => [RepairOperation.ScanComponentStore],
            2 => [RepairOperation.VerifySystemFiles],
            3 => [RepairOperation.CheckComponentStore],
            _ => [RepairOperation.ScanComponentStore, RepairOperation.VerifySystemFiles]
        };
        _repairReport = null; _repairRows.Clear(); RepairResultsGrid.ItemsSource = null; RepairOutput.Text = "";
        StartRepairActivity();
        try
        {
            await RunOperation(async token =>
            {
                EnsureReportsWritable();
                RepairRunStatus.Text = "Running selected diagnostics. No repair command has been requested.";
                _repairReport = await _repairEngine.DiagnoseAsync(operations, RepairProgressUpdates(), token);
                _repairRows.AddRange(_repairReport.Results.Select(r => new RepairResultRow(r)));
                ShowRepairResults();
                RepairRunStatus.Text = _repairReport.StoppedEarly ? "Sequence stopped. Completed findings remain available; some checks did not run." : "Diagnostics finished. Select a result to read the Windows output.";
                StatusText.Text = SaveRepairReport();
            });
            if (_repairReport is null) RepairRunStatus.Text = "Diagnostics did not finish. " + StatusText.Text;
        }
        finally { await EndRepairActivity(); }
    }

    private void ShowRepairResults()
    {
        RepairResultsGrid.ItemsSource = null; RepairResultsGrid.ItemsSource = _repairRows;
        if (_repairRows.Count > 0) RepairResultsGrid.SelectedIndex = _repairRows.Count - 1;
        UpdateRepairButtons();
    }

    private void RepairSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RepairResultsGrid.SelectedItem is RepairResultRow row)
        {
            RepairOutput.Text = row.Result.Assessment.Summary + "\n\n" + row.Command +
                $"\nStarted: {row.Result.Tool.StartedUtc.ToLocalTime():g}\nFinished: {row.Result.Tool.CompletedUtc.ToLocalTime():g}" +
                $"\nExit code: {row.ExitCode}\n\n" + (row.Result.Tool.StartError ?? row.Result.Tool.Output);
        }
        UpdateRepairButtons();
    }

    private async void RepairReviewClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _repairReport is null || RepairResultsGrid.SelectedItem is not RepairResultRow row) return;
        var operation = row.Result.Tool.Operation == RepairOperation.ScanComponentStore
            ? RepairOperation.RestoreComponentStore : RepairOperation.RepairSystemFiles;
        SystemRepairPlan plan;
        try { plan = _repairEngine.CreatePlan(_repairReport, operation); }
        catch (Exception ex) { StatusText.Text = ex.Message; MessageBox.Show(this, ex.Message, "Repair is not ready", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var command = RepairCatalog.Get(operation);
        var message = $"Run this Windows repair?\n\n{command.DisplayCommand}\n\nDiagnostic finding: {row.Result.Assessment.Summary}\n\n{command.Description}\n\n" +
            (row.Result.Assessment.Finding == RepairFinding.NeedsReview ? "The app could not interpret the result. Confirm only after reviewing the Windows output.\n\n" : "") +
            "Windows may replace system components or protected files. Save your work and have a current backup. This app provides no automatic undo or restore point. A restart may be required; ForgeSweeper will not restart Windows.\n\n" +
            "Once started, this command will be allowed to finish. Review the result and run diagnostics again afterward.";
        if (!Confirm(message, "Review system repair")) return;
        if (_busy) return;
        var previousResultCount = _repairRows.Count;
        StartRepairActivity();
        try
        {
            await RunOperation(async token =>
            {
                EnsureReportsWritable();
                _repairReport = null;
                RepairRunStatus.Text = "Running the reviewed repair. Windows will be allowed to finish.";
                var result = await _repairEngine.RepairAsync(plan, RepairProgressUpdates(), token);
                _repairRows.Add(new(result)); ShowRepairResults();
                RepairRunStatus.Text = "Repair command finished. Review its output, restart if requested, then run fresh diagnostics.";
                StatusText.Text = SaveRepairReport();
            });
            if (_repairRows.Count == previousResultCount) RepairRunStatus.Text = "No confirmed repair result was returned. " + StatusText.Text;
        }
        finally { await EndRepairActivity(); }
    }

    private string RepairReportJson() => JsonSerializer.Serialize(new
    {
        ExportedUtc = DateTime.UtcNow, Readiness = _repairReadiness,
        Results = _repairRows.Select(r => new { r.Command, r.Result }),
        Note = "Windows output may contain local paths. A completed command is not proof that every Windows problem was fixed."
    }, JsonOptions);

    private string SaveRepairReport()
    {
        var findings = _repairRows.Select(r => r.Result.Assessment.Finding.ToString()).Distinct().ToArray();
        SetActivityResult(_repairReport?.StoppedEarly == true ? "Stopped / partial" : findings.Any(f => f is "Failed" or "NeedsReview" or "Unrepairable") ? "Review required" : "Completed with findings", string.Join(", ", findings) + ". Review the saved Windows output; command completion alone does not establish health.");
        try
        {
            var folder = AppPaths.EnsureDataDirectory("Reports");
            WriteActivityReport(Path.Combine(folder, $"system-repair-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json"), RepairReportJson());
            return "Results and Windows output saved beside the app in Data\\Reports.";
        }
        catch (Exception ex) { return "The command finished, but its report could not be saved. Use Export results. " + ex.Message; }
    }

    private void RepairExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _repairRows.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export system repair results", Filter = "JSON report (*.json)|*.json", FileName = $"system-repair-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        try { File.WriteAllText(dialog.FileName, RepairReportJson()); StatusText.Text = "Repair results exported to " + dialog.FileName; }
        catch (Exception ex) { StatusText.Text = "Export failed: " + ex.Message; }
    }
}

public sealed class RepairResultRow(RepairDiagnosticResult result)
{
    public RepairDiagnosticResult Result { get; } = result;
    public string Name => RepairCatalog.Get(Result.Tool.Operation).Name;
    public string Finding => Result.Assessment.Finding switch
    {
        RepairFinding.Healthy => Result.Tool.Operation == RepairOperation.CheckComponentStore ? "No existing flag" : "No issue detected",
        RepairFinding.IssuesFound => "Issues detected",
        RepairFinding.NeedsReview => "Review output",
        RepairFinding.RestartRequired => "Restart required",
        _ => Result.Assessment.Finding.ToString()
    };
    public string Command => RepairCatalog.Get(Result.Tool.Operation).DisplayCommand;
    public string ExitCode => Result.Tool.ExitCode is int code ? $"{code} (0x{unchecked((uint)code):X8})" : "Not started";
}
