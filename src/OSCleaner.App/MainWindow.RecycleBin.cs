using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly RecycleBinEngine _recycleEngine = new(new WindowsRecycleBinBackend());
    private RecycleBinPreview? _recyclePreview;
    private RecycleBinResult? _recycleResult;
    private bool _recycleBusy;

    private void UpdateRecycleButtons()
    {
        if (RecyclePreviewButton is null) return;
        RecyclePreviewButton.IsEnabled = !_busy; RecycleOpenButton.IsEnabled = !_busy;
        RecycleGrid.IsEnabled = !_busy; RecycleAcknowledge.IsEnabled = !_busy;
        RecycleEmptyButton.IsEnabled = !_busy && _recyclePreview is not null && RecycleAcknowledge.IsChecked == true &&
            RecycleGrid.SelectedItem is RecycleRow row && RecycleBinEngine.Eligible(row.Drive);
        RecycleExportButton.IsEnabled = !_busy && _recycleResult is not null;
    }
    private void RecycleSelectionChanged(object sender, SelectionChangedEventArgs e)
    { if (RecycleAcknowledge is not null) RecycleAcknowledge.IsChecked = false; UpdateRecycleButtons(); }
    private void RecycleAcknowledgementChanged(object sender, RoutedEventArgs e) => UpdateRecycleButtons();
    private void RecycleOpenClick(object sender, RoutedEventArgs e) => Launch("shell:RecycleBinFolder");

    private async void RecyclePreviewClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _recyclePreview = null; RecycleGrid.ItemsSource = null; RecycleAcknowledge.IsChecked = false;
        await RunOperation(async token =>
        {
            RecycleSummary.Text = "Reading current-user Recycle Bin counts from Windows…";
            _recyclePreview = await _recycleEngine.PreviewAsync(token);
            RecycleGrid.ItemsSource = _recyclePreview.Drives.Select(d => new RecycleRow(d)).ToArray();
            var readable = _recyclePreview.Drives.Where(d => d.Error is null).ToArray();
            RecycleSummary.Text = $"{readable.Length} drives read · {_recyclePreview.Drives.Count - readable.Length} unavailable. Select one drive. Preview expires after five minutes. Reported sizes are not guaranteed recovered space.";
            SetActivityResult(readable.Length == _recyclePreview.Drives.Count ? "Completed" : "Completed with skips", $"{readable.Length} local drive bins read; {_recyclePreview.Drives.Count - readable.Length} unavailable. Preview only; nothing deleted.");
            StatusText.Text = "Recycle Bin preview complete. No deletion requested.";
        });
        if (_recyclePreview is null) RecycleSummary.Text = "Preview unavailable. " + StatusText.Text;
        UpdateRecycleButtons();
    }

    private async void RecycleEmptyClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _recyclePreview is null || RecycleGrid.SelectedItem is not RecycleRow row || RecycleAcknowledge.IsChecked != true) return;
        var preview = _recyclePreview;
        RecycleBinPlan plan;
        try { plan = _recycleEngine.Review(preview, row.Drive.Root, true); }
        catch (Exception ex) { RecycleResultText.Text = ex.Message; return; }
        if (!Confirm($"Permanently empty the entire Recycle Bin on {row.Drive.Root}?\n\nWindows reported {row.Drive.Items:N0} items ({FormatBytes(row.Drive.Bytes)}).\n\nThere is no undo. Restore needed items first. This applies to the whole bin on this drive, including items present when Windows empties it; it is not an exact file snapshot. Cleaner exclusions and age limits do not apply. Other drives are not requested.\n\nWindows confirmation/progress UI remains enabled. Allow an entered Windows operation to finish; completed deletions cannot be cancelled or rolled back.", "Review permanent Recycle Bin deletion")) return;
        if (_busy || !ReferenceEquals(preview, _recyclePreview)) return;
        var owner = new WindowInteropHelper(this).Handle;
        _recycleResult = null;
        RecycleResultText.Text = "No final outcome recorded for this request yet.";
        _recycleBusy = true; ReleasePausesForSessionChange();
        try
        {
            await RunOperation(async token =>
            {
                EnsureReportsWritable();
                _recyclePreview = null; RecycleGrid.ItemsSource = null; RecycleAcknowledge.IsChecked = false;
                RecycleSummary.Text = "Waiting for Windows. The selected drive is rechecked before the request.";
                _recycleResult = await _recycleEngine.EmptyAsync(plan, owner, token);
                RecycleResultText.Text = $"{_recycleResult.Outcome} (0x{_recycleResult.HResult:X8})\n{_recycleResult.Detail}";
                SetActivityResult(_recycleResult.Outcome, $"Drive {_recycleResult.Before.Root}; reviewed count {_recycleResult.Before.Items:N0}; result {_recycleResult.Outcome}. Review the detailed report; no automatic retry.");
                try
                {
                    var folder = AppPaths.EnsureDataDirectory("Reports");
                    WriteActivityReport(Path.Combine(folder, $"recycle-bin-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(_recycleResult, JsonOptions));
                    StatusText.Text = "Recycle Bin result saved in Data/Reports. Preview again before another request.";
                }
                catch (Exception ex) { StatusText.Text = "The operation returned, but its report could not be saved. Use Export last result. " + ex.Message; }
            });
        }
        finally
        {
            _recycleBusy = false;
            if (_recycleResult is null) RecycleResultText.Text = "The request returned no final result. " + StatusText.Text + " Preview again before another attempt.";
            UpdateRecycleButtons();
        }
    }

    private void RecycleExportClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _recycleResult is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export Recycle Bin result", Filter = "JSON report (*.json)|*.json", FileName = "ForgeSweeper-recycle-bin.json" };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_recycleResult, JsonOptions)); }
        catch (Exception ex) { RecycleResultText.Text = "Export failed: " + ex.Message; }
        finally { _dialogOpen = false; }
    }
}

public sealed record RecycleRow(RecycleBinDrive Drive)
{
    public string Size => Drive.Error is null ? MainWindow.FormatBytes(Drive.Bytes) : "Unknown";
    public string Availability => Drive.Error ?? (Drive.Items == 0 ? "Empty; no deletion available" : "Available for whole-bin review");
}
