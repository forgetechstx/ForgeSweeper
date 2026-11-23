using System.IO;
using System.Windows;
using System.Windows.Controls;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private bool _overviewRefreshing;

    private async void OverviewRefreshClick(object sender, RoutedEventArgs e) => await RefreshOverview();

    private async Task RefreshOverview()
    {
        ShowOverviewResults();
        if (_overviewRefreshing) return;
        _overviewRefreshing = true;
        OverviewRefresh.IsEnabled = false;
        OverviewStorageStamp.Text = "Reading local drives…";
        OverviewRestartStamp.Text = "Checking Windows restart indicators…";
        var storage = ReadOverviewStorage();
        var restart = ReadOverviewRestart();
        try { await Task.WhenAll(storage, restart); }
        finally
        {
            _overviewRefreshing = false;
            OverviewRefresh.IsEnabled = true;
        }
    }

    private async Task ReadOverviewStorage(Func<IReadOnlyList<DriveSummary>>? read = null)
    {
        try
        {
            var drives = await Task.Run(read ?? SystemTools.GetDrives);
            var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            OverviewDrives.ItemsSource = drives.Select(d => new OverviewDriveRow(
                string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase) ? $"{d.Name}  Windows" : d.Name,
                $"{FormatBytes(d.FreeBytes)} available of {FormatBytes(d.TotalBytes)}")).ToArray();
            OverviewStorageStamp.Text = drives.Count == 0 ? "No ready local drives could be read."
                : $"Read at {DateTime.Now:g} · Ready local drives";
        }
        catch (Exception)
        {
            OverviewDrives.ItemsSource = null;
            OverviewStorageStamp.Text = "Local storage status is unavailable.";
        }
    }

    private async Task ReadOverviewRestart(Func<SystemRepairReadiness>? read = null)
    {
        try
        {
            var readiness = await Task.Run(read ?? _repairEngine.Inspect);
            OverviewRestart.Text = readiness.RestartPending switch
            {
                true => "Restart pending",
                false => "No pending restart indicator found",
                null => "Restart status unknown"
            };
            OverviewRestartStamp.Text = $"Checked {readiness.CheckedUtc.ToLocalTime():g} · Common Windows restart indicators";
        }
        catch (Exception)
        {
            OverviewRestart.Text = "Restart status unavailable";
            OverviewRestartStamp.Text = "Try refreshing local status.";
        }
    }

    private void ShowOverviewResults()
    {
        OverviewCleanup.Text = _scan is null
            ? "Run a cleanup scan to see eligible files."
            : $"{_files.Count:N0} candidates · {_selectedCount:N0} selected ({FormatBytes(_selectedBytes)})";
        OverviewCleanupStamp.Text = _scan is null ? "No active cleanup scan"
            : $"Scanned {_scan.CompletedUtc.ToLocalTime():g} · {_scan.Notices.Count:N0} notes";
        OverviewCleaned.Text = $"Files deleted this session: {FormatBytes(_sessionBytes)}";
        var now = DateTime.UtcNow;
        OverviewDrivers.Text = DescribeUpdate(MaintenanceOverview.Drivers(_driverScan, now));
        OverviewSoftware.Text = DescribeUpdate(MaintenanceOverview.Software(_softwareCheck, now));
    }

    internal async Task<bool> VerifyMaintenanceOverviewAsync()
    {
        await RefreshOverview();
        await ReadOverviewStorage(() => [new DriveSummary(@"Z:\", 4096, 1024)]);
        if (OverviewDrives.ItemsSource is not OverviewDriveRow[] { Length: 1 } rows ||
            !rows[0].Label.StartsWith(@"Z:\") || rows[0].Space != $"{FormatBytes(1024)} available of {FormatBytes(4096)}") return false;
        await ReadOverviewStorage(() => []);
        if (OverviewDrives.Items.Count != 0 || OverviewStorageStamp.Text != "No ready local drives could be read.") return false;
        await ReadOverviewStorage(() => throw new IOException());
        if (OverviewDrives.ItemsSource is not null || OverviewStorageStamp.Text != "Local storage status is unavailable.") return false;
        foreach (var (pending, label) in new (bool?, string)[] {
            (true, "Restart pending"), (false, "No pending restart indicator found"), (null, "Restart status unknown") })
        {
            await ReadOverviewRestart(() => new(false, pending, null, "", [], DateTime.UtcNow));
            if (OverviewRestart.Text != label) return false;
        }
        await ReadOverviewRestart(() => throw new IOException());
        if (OverviewRestart.Text != "Restart status unavailable") return false;
        return OverviewCleanupStamp.Text == "No active cleanup scan"
            && OverviewSoftware.Text.StartsWith("No current check", StringComparison.Ordinal)
            && OverviewDrivers.Text.StartsWith("No current check", StringComparison.Ordinal)
            && OverviewStorageStamp.Text is not ("Waiting for local status" or "Reading local drives…")
            && OverviewRestartStamp.Text != "Checking Windows restart indicators…"
            && !string.IsNullOrWhiteSpace(OverviewRestart.Text)
            && OverviewRefresh.IsEnabled;
    }

    private sealed record OverviewDriveRow(string Label, string Space);

    private static string DescribeUpdate(UpdateOverview status)
    {
        if (status.CheckedUtc is not DateTime checkedUtc)
            return "No current check. Open the update page to check.";
        var summary = status.State switch
        {
            UpdateOverviewState.Incomplete => $"{status.Offers:N0} offers returned · Check incomplete",
            UpdateOverviewState.SourceUnverified => $"{status.Offers:N0} offers returned · Source unverified",
            UpdateOverviewState.RefreshRequired => $"{status.Offers:N0} offers on last check · Check again",
            _ when status.Offers == 0 => "No supported updates returned",
            _ => $"{status.Offers:N0} offers · {status.ReviewableOffers:N0} eligible for review"
        };
        return $"{summary}\nChecked {checkedUtc.ToLocalTime():g}";
    }

    private void OverviewNavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var destination = button.Tag switch
        {
            "Cleaner" => CleanNav,
            "Storage" => StorageNav,
            "Drivers" => DriverNav,
            "Software" => SoftwareNav,
            "Repair" => RepairNav,
            _ => null
        };
        if (destination is not null) Navigate(destination, e);
    }
}
