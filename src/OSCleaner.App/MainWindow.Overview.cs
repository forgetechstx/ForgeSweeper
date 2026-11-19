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

    private async Task ReadOverviewStorage()
    {
        try
        {
            var drives = await Task.Run(SystemTools.GetDrives);
            var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            OverviewDrives.ItemsSource = drives.Select(d => new
            {
                Label = string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase) ? $"{d.Name}  Windows" : d.Name,
                Space = $"{FormatBytes(d.FreeBytes)} available of {FormatBytes(d.TotalBytes)}"
            }).ToArray();
            OverviewStorageStamp.Text = drives.Count == 0 ? "No ready local drives could be read."
                : $"Read at {DateTime.Now:g} · Ready local drives";
        }
        catch (Exception)
        {
            OverviewDrives.ItemsSource = null;
            OverviewStorageStamp.Text = "Local storage status is unavailable.";
        }
    }

    private async Task ReadOverviewRestart()
    {
        try
        {
            var readiness = await Task.Run(_repairEngine.Inspect);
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
        return OverviewCleanupStamp.Text == "No active cleanup scan"
            && OverviewSoftware.Text.StartsWith("No current check", StringComparison.Ordinal)
            && OverviewDrivers.Text.StartsWith("No current check", StringComparison.Ordinal)
            && OverviewStorageStamp.Text is not ("Waiting for local status" or "Reading local drives…")
            && OverviewRestartStamp.Text != "Checking Windows restart indicators…"
            && !string.IsNullOrWhiteSpace(OverviewRestart.Text)
            && OverviewRefresh.IsEnabled;
    }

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
