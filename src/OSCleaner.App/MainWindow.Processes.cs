using System.Globalization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private readonly ProcessPauseController _pauses = new();
    private readonly ObservableCollection<ProcessRow> _processRows = [];
    private bool _pauseActionBusy, _closeRequestedDuringPause, _processControlsDisposed;
    private int _pauseRecoveryEpoch;

    private void InitializeProcessControls()
    {
        MonitorGrid.ItemsSource = _processRows;
        PauseSupportText.Text = ProcessPauseController.IsSupported
            ? "Resumes on the timer, when ForgeSweeper closes, or if it crashes. No service is installed."
            : ProcessPauseController.UnavailableReason ?? "Process pausing is unavailable on this Windows version.";
        SystemEvents.PowerModeChanged += PowerModeChanged;
        SystemEvents.SessionSwitch += SessionSwitch;
        UpdateProcessButtons();
    }

    private void PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) ReleasePausesForSessionChange();
    }
    private void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect) ReleasePausesForSessionChange();
    }
    private void ReleasePausesForSessionChange()
    {
        Interlocked.Increment(ref _pauseRecoveryEpoch);
        _pauses.ResumeAll();
    }
    private void DisposeProcessControls()
    {
        _processControlsDisposed = true;
        SystemEvents.PowerModeChanged -= PowerModeChanged;
        SystemEvents.SessionSwitch -= SessionSwitch;
        _pauses.Dispose();
    }

    private async Task RefreshMonitor()
    {
        if (_monitorBusy || _pauseActionBusy || _dialogOpen || _processControlsDisposed) return;
        _monitorBusy = true;
        var previous = MonitorGrid.SelectedItem as ProcessRow;
        try
        {
            var paused = _pauses.GetPausedProcesses();
            var includedIds = paused.Select(p => p.ProcessId).Concat(previous is null ? [] : new[] { previous.Id }).ToArray();
            var snapshot = await Task.Run(() => _monitor.GetSnapshot(includedIds));
            if (_processControlsDisposed || _pauseActionBusy || _dialogOpen) return;
            paused = _pauses.GetPausedProcesses();
            var rows = snapshot.Processes.Select(process => new ProcessRow(process,
                paused.FirstOrDefault(p => p.ProcessId == process.Id && p.StartTimeUtcTicks == process.StartTimeUtcTicks))).ToList();
            // A paused process stays reachable even if normal monitoring cannot read it.
            foreach (var pause in paused.Where(p => !rows.Any(r => r.Id == p.ProcessId && r.StartTimeUtcTicks == p.StartTimeUtcTicks)))
                rows.Add(new(new(pause.ProcessId, pause.Name, 0, false, null, pause.StartTimeUtcTicks, 0, pause.ExecutablePath), pause));
            // Update existing row objects so refreshes do not recycle the row a user
            // is about to select. New arrivals append; column headings offer sorting.
            foreach (var existing in _processRows.ToArray())
            {
                var updated = rows.FirstOrDefault(r => r.Id == existing.Id && r.StartTimeUtcTicks == existing.StartTimeUtcTicks);
                if (updated is null) _processRows.Remove(existing);
                else existing.UpdateFrom(updated);
            }
            foreach (var row in rows)
                if (!_processRows.Any(r => r.Id == row.Id && r.StartTimeUtcTicks == row.StartTimeUtcTicks)) _processRows.Add(row);
            var pinnedIndex = 0;
            foreach (var row in _processRows.Where(r => r.IsPaused).ToArray())
                _processRows.Move(_processRows.IndexOf(row), pinnedIndex++);
            MonitorSummary.Text = $"{rows.Count} processes · {paused.Count} paused · updated {DateTime.Now:T}";
            UpdateProcessButtons();
        }
        catch (Exception ex) { MonitorSummary.Text = "Could not refresh: " + ex.Message; }
        finally { _monitorBusy = false; }
    }

    private void ProcessSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateProcessButtons();

    private void UpdateProcessButtons()
    {
        if (PauseButton is null || _processControlsDisposed) return;
        var row = MonitorGrid.SelectedItem as ProcessRow;
        PauseButton.IsEnabled = !_busy && !_pauseActionBusy && ProcessPauseController.IsSupported && row is { CanPause: true, IsPaused: false };
        ResumeButton.IsEnabled = !_pauseActionBusy && row is { IsPaused: true };
        var count = _pauses.GetPausedProcesses().Count;
        ResumeAllButton.IsEnabled = !_pauseActionBusy && count > 0;
        ResumeAllButton.Content = count > 0 ? $"Resume all ({count})" : "Resume all";
        PauseDuration.IsEnabled = !_pauseActionBusy;
        ProcessSelectionText.Text = row is null ? "Select a process to see whether it can be paused."
            : row.IsPaused ? $"{row.Name} is paused by ForgeSweeper. {row.State} · {row.ExecutablePath}"
            : !ProcessPauseController.IsSupported ? ProcessPauseController.UnavailableReason
            : row.CanPause ? $"{row.Name} · {row.ExecutablePath}"
            : $"{row.Name}: {row.BlockReason}";
    }

    private async void PauseSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_pauseActionBusy || _busy || MonitorGrid.SelectedItem is not ProcessRow { CanPause: true, IsPaused: false } row) return;
        var minutes = int.Parse(((ComboBoxItem)PauseDuration.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture);
        if (!Confirm($"Pause {row.Name} (PID {row.Id}) for up to {minutes} minutes?\n\n{row.ExecutablePath}\n\nIts windows and work will stop responding until resumed. Downloads, calls and other connected work may time out. Only this process is paused; its helper processes keep running. Pausing does not guarantee that RAM is freed.\n\nYou can resume it at any time. ForgeSweeper will also release the pause when the timer expires or the app closes.", "Pause selected process")) return;
        _pauseActionBusy = true; _closeRequestedDuringPause = false; UpdateProcessButtons();
        var requestEpoch = Volatile.Read(ref _pauseRecoveryEpoch);
        try
        {
            var pause = await Task.Run(() =>
            {
                if (requestEpoch != Volatile.Read(ref _pauseRecoveryEpoch)) return null;
                var acquired = _pauses.Pause(row.Id, row.StartTimeUtcTicks, TimeSpan.FromMinutes(minutes));
                if (requestEpoch == Volatile.Read(ref _pauseRecoveryEpoch)) return acquired;
                _pauses.Resume(row.Id, row.StartTimeUtcTicks);
                return null;
            });
            if (_closeRequestedDuringPause) { _pauses.ResumeAll(); StatusText.Text = "All app pauses released. You can now close ForgeSweeper."; }
            else if (pause is null || requestEpoch != Volatile.Read(ref _pauseRecoveryEpoch)) StatusText.Text = "Pause cancelled because the desktop session changed. ForgeSweeper's pauses have been released.";
            else StatusText.Text = $"Paused {pause.Name}. Automatic resume at {pause.ResumeAtUtc.ToLocalTime():t}.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Process was not paused", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { _pauseActionBusy = false; UpdateProcessButtons(); await RefreshMonitor(); }
    }

    private async void ResumeSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_pauseActionBusy || MonitorGrid.SelectedItem is not ProcessRow { IsPaused: true } row) return;
        try
        {
            StatusText.Text = _pauses.Resume(row.Id, row.StartTimeUtcTicks)
                ? $"Released ForgeSweeper's pause on {row.Name}." : "That process has already resumed or exited.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not resume process"); }
        await RefreshMonitor();
    }

    private async void ResumeAllClick(object sender, RoutedEventArgs e)
    {
        var count = _pauses.ResumeAll();
        StatusText.Text = $"Released {count} ForgeSweeper process pause(s).";
        UpdateProcessButtons();
        await RefreshMonitor();
    }
}

public sealed class ProcessRow : ObservableRow
{
    private ProcessUsage process;
    private PausedProcessInfo? pause;
    public ProcessRow(ProcessUsage process, PausedProcessInfo? pause) { this.process = process; this.pause = pause; }
    public void UpdateFrom(ProcessRow updated) { process = updated.process; pause = updated.pause; Changed(string.Empty); }
    public int Id => process.Id;
    public string Name => process.Name;
    public long StartTimeUtcTicks => process.StartTimeUtcTicks;
    public string ExecutablePath => process.ExecutablePath;
    public string? BlockReason => process.BlockReason;
    public bool CanPause => process.CanControl;
    public bool IsPaused => pause is not null;
    public long MemoryBytes => process.MemoryBytes;
    public string Memory => MainWindow.FormatBytes(process.MemoryBytes);
    public double? CpuPercent => process.CpuPercent;
    public string Cpu => process.CpuPercent.HasValue ? $"{process.CpuPercent.Value:0.0}%" : "Sampling…";
    public string State => pause is not null ? $"Paused until {pause.ResumeAtUtc.ToLocalTime():t}"
        : !ProcessPauseController.IsSupported ? "Monitor only" : process.CanControl ? "Available" : "Protected";
}
