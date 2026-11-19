using System.IO;
using System.Windows;
using System.Windows.Controls;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly ActivityHistory _history = new(Path.Combine(AppContext.BaseDirectory, "Data", "Activity"));
    private ActivityRecord? _activeActivity;
    private string? _activityReportFile;
    private string _activityOutcome = "Completed", _activityDetail = "Operation finished. Review its page for findings.";
    private string? _activityWarning;
    private bool _activityRefreshing, _activityRefreshPending;
    private ActivitySnapshot _activitySnapshot = new([], 0, false);

    private void BeginActivity(string operation, string trigger)
    {
        _activeActivity = null; _activityWarning = null; _activityReportFile = null;
        _activityOutcome = "Completed"; _activityDetail = "Operation finished. Review its page for findings.";
        var label = operation switch
        {
            "RecyclePreviewClick" => "Recycle Bin preview", "RecycleEmptyClick" => "Reviewed Recycle Bin cleaning",
            "ScanClick" => "Cleanup scan", "CleanClick" => "Reviewed cleanup",
            "DriverCheckClick" => "Driver update check", "DriverRefreshClick" => "Installed driver inventory",
            "DriverInstallClick" => "Reviewed driver installation", "DriverRollbackClick" => "Reviewed driver rollback",
            "SoftwareCheckClick" => "Software update check", "SoftwareInstallClick" => "Reviewed software update",
            "BrowserPreviewClick" => "Browser privacy preview", "BrowserCleanClick" => "Reviewed browser cleanup",
            "AnalyzeClick" => "Storage scan", "DuplicatesClick" => "Duplicate scan",
            "LoadStartup" => "Startup inventory", "LoadApps" => "Application inventory",
            "RepairDiagnoseClick" => "Windows diagnostics", "RepairReviewClick" => "Reviewed Windows repair",
            _ => operation
        };
        try { _activeActivity = _history.Start(label, trigger); }
        catch (Exception) { _activityWarning = "Activity history could not be saved. The operation result remains on its page."; }
    }

    private void WriteActivityReport(string path, string json)
    {
        try { File.WriteAllText(path, json); _activityReportFile = Path.GetFileName(path); }
        catch { _activityDetail += " The detailed report could not be saved."; throw; }
    }

    private void SetActivityResult(string outcome, string detail) { _activityOutcome = outcome; _activityDetail = detail; }

    private void FinishActivity()
    {
        try { if (_activeActivity is not null) _history.Complete(_activeActivity, _activityOutcome, _activityDetail, _activityReportFile); }
        catch (Exception) { _activityWarning = "Activity history could not record the final outcome. Review the operation page and its report."; }
        finally { _activeActivity = null; }
        if (_activityWarning is not null) StatusText.Text += " " + _activityWarning;
        if (ActivityPage.Visibility == Visibility.Visible) _ = RefreshActivity();
    }

    private async Task RefreshActivity()
    {
        _activityRefreshPending = true;
        if (_activityRefreshing) return;
        _activityRefreshing = true;
        try
        {
            while (_activityRefreshPending)
            {
                _activityRefreshPending = false;
                try
                {
                    var snapshot = await Task.Run(() => _history.Read());
                    if (_activityRefreshPending) continue;
                    ShowActivity(snapshot);
                }
                catch (Exception ex)
                {
                    if (_activityRefreshPending) continue;
                    _activitySnapshot = new([], 0, false);
                    ActivityGrid.ItemsSource = null;
                    ActivitySummary.Text = "History unavailable: " + ex.Message;
                }
            }
        }
        finally { _activityRefreshing = false; }
    }

    private void ShowActivity(ActivitySnapshot snapshot)
    {
        _activitySnapshot = snapshot;
        ActivityGrid.ItemsSource = snapshot.Records.Select(r => new ActivityRow(r)).ToArray();
        ActivitySummary.Text = $"{_activitySnapshot.Records.Count:N0} entries displayed · {_activitySnapshot.Unreadable:N0} unreadable records skipped." +
            (snapshot.Limited ? " Limited snapshot; older or additional files remain in Data/Activity. Exports contain only displayed entries." : "");
    }

    private async void ActivityRefreshClick(object sender, RoutedEventArgs e) => await RefreshActivity();
    private void ActivitySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ActivityGrid.SelectedItem is not ActivityRow row) { ActivityDetails.Text = "Select an activity to review its result."; return; }
        var r = row.Record;
        ActivityDetails.Text = $"{r.Activity} · {r.Trigger}\nStarted: {r.StartedUtc.ToLocalTime():g}\nFinished: {(r.CompletedUtc is DateTime completed ? completed.ToLocalTime().ToString("g") : "No final outcome recorded")}\nResult: {r.Outcome}\n\n{r.Summary}\nDetailed report: {r.ReportFile ?? "None recorded"}";
    }
    private void ActivityExportClick(object sender, RoutedEventArgs e) => ExportActivity(_activitySnapshot);
    private async void ActivityExportDetailClick(object sender, RoutedEventArgs e)
    {
        if (ActivityGrid.SelectedItem is not ActivityRow row) { ActivitySummary.Text = "Select an activity first."; return; }
        try
        {
            if (_busy) return;
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export detailed operation report", Filter = "JSON report (*.json)|*.json", FileName = row.Record.ReportFile ?? "operation-report.json" };
            _dialogOpen = true;
            try { if (dialog.ShowDialog(this) != true) return; }
            finally { _dialogOpen = false; }
            await RunOperation(async _ =>
            {
                await Task.Run(() =>
                {
                    using var source = ActivityHistory.OpenDetailedReport(Path.Combine(_dataFolder, "Reports"), row.Record);
                    WriteExportFile(dialog.FileName, target => source.CopyTo(target));
                });
                StatusText.Text = "Detailed report exported. It can contain device, software and local path information.";
            }, "Detailed report export");
        }
        catch (Exception ex) { ActivitySummary.Text = "Detailed report unavailable: " + ex.Message; }
    }
    private void ActivityExportSelectedClick(object sender, RoutedEventArgs e)
    {
        if (ActivityGrid.SelectedItem is ActivityRow row) ExportActivity(new([row.Record], 0, false));
        else ActivitySummary.Text = "Select an activity first.";
    }
    private void ExportActivity(ActivitySnapshot snapshot)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export activity report", Filter = "JSON report (*.json)|*.json", FileName = $"ForgeSweeper-activity-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; File.WriteAllText(dialog.FileName, ActivityHistory.Export(snapshot)); StatusText.Text = "Activity report exported."; }
        catch (Exception ex) { ActivitySummary.Text = "Export failed: " + ex.Message; }
        finally { _dialogOpen = false; }
    }
}

public sealed record ActivityRow(ActivityRecord Record)
{
    public string Started => Record.StartedUtc.ToLocalTime().ToString("g");
}
