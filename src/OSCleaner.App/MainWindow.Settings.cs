using System.IO;
using System.Text.Json;
using System.Windows;
using OSCleaner.Core;

namespace OSCleaner.App;

public partial class MainWindow
{
    private void ExportSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export ForgeSweeper settings",
            Filter = "ForgeSweeper settings (*.json)|*.json",
            FileName = $"ForgeSweeper-settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        try
        {
            var settings = new PortableSettings(PortableSettings.CurrentFormatVersion,
                _preferences.MinimumAgeHours, _preferences.ExcludedPaths, _preferences.MonitorEnabled,
                _preferences.ScheduleEnabled, _preferences.ScheduleTime, _preferences.AutoClean,
                LoadCookieKeepLists());
            File.WriteAllText(dialog.FileName, settings.Serialize());
            StatusText.Text = "Settings exported to " + dialog.FileName + ". The file can include excluded paths and kept domains.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not export settings"); }
    }

    private void ImportSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import ForgeSweeper settings",
            Filter = "ForgeSweeper settings (*.json)|*.json",
            CheckFileExists = true
        };
        _dialogOpen = true;
        try { if (dialog.ShowDialog(this) != true) return; }
        finally { _dialogOpen = false; }
        PortableSettings imported;
        try
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length > 1024 * 1024) throw new InvalidDataException("The settings file exceeds the supported size.");
            imported = PortableSettings.Parse(File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "The settings file could not be read");
            return;
        }
        if (!Confirm($"Replace the current cleaning preferences and cookie keep lists with this file?\n\n" +
            $"Excluded paths: {imported.ExcludedPaths.Length:N0}\nCookie keep lists: {imported.CookieKeepLists.Count:N0}\n\n" +
            "Existing preferences and keep lists in the portable Data folder will be overwritten.",
            "Import settings")) return;
        try
        {
            var preferences = new Preferences
            {
                MinimumAgeHours = imported.MinimumAgeHours,
                ExcludedPaths = imported.ExcludedPaths,
                MonitorEnabled = imported.MonitorEnabled,
                ScheduleEnabled = imported.ScheduleEnabled,
                ScheduleTime = imported.ScheduleTime,
                AutoClean = imported.AutoClean
            };
            var folder = AppPaths.EnsureDataDirectory();
            WritePreferences(folder, preferences);
            CookieKeepListStore.Replace(Path.Combine(folder, "cookie-keep-lists.json"), imported.CookieKeepLists);
            _preferences = preferences;
            AgeSelect.SelectedIndex = preferences.MinimumAgeHours == 168 ? 1 : 0;
            ExclusionsBox.Text = string.Join(Environment.NewLine, preferences.ExcludedPaths);
            MonitorEnabled.IsChecked = preferences.MonitorEnabled;
            ScheduleEnabled.IsChecked = preferences.ScheduleEnabled;
            ScheduleTime.Text = preferences.ScheduleTime;
            ScheduleAction.SelectedIndex = preferences.AutoClean ? 1 : 0;
            InvalidateScan(); InvalidateBrowserScan(); UpdateSchedule();
            _nextMonitor = DateTime.Now.AddMinutes(15);
            _browserProfilesLoaded = false;
            RefreshBrowserProfiles();
            StatusText.Text = "Settings imported. Scan and preview again to apply them.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not import settings"); }
    }

    private static void WritePreferences(string folder, Preferences preferences)
    {
        var path = Path.Combine(folder, "preferences.json");
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(preferences, JsonOptions));
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
