using System.IO;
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
            var settings = PortableSettingsStore.Read(_dataFolder)
                ?? ToPortableSettings(_preferences, LoadLegacyCookieKeepLists());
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
        string replacementRevision;
        try
        {
            replacementRevision = PortableSettingsStore.CaptureReplacementRevision(_dataFolder);
            var info = new FileInfo(dialog.FileName);
            if (info.Length > PortableSettings.MaximumBytes) throw new InvalidDataException("The settings file exceeds the supported size.");
            imported = PortableSettings.Parse(File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "The settings file could not be read");
            return;
        }
        var schedule = !imported.ScheduleEnabled ? "Disabled" :
            $"Daily at {imported.ScheduleTime} while ForgeSweeper is open · {(imported.AutoClean ? "permanently clean default cache categories" : "scan only")}";
        if (!Confirm($"Replace the current cleaning preferences and cookie keep lists with this file?\n\n" +
            $"Excluded paths: {imported.ExcludedPaths.Length:N0}\nCookie keep lists: {imported.CookieKeepLists.Count:N0}\n\n" +
            $"Cache review prompt: {(imported.CleanupPromptMiB == 0 ? "Off" : imported.CleanupPromptMiB + " MiB")}\n" +
            $"Schedule: {schedule}\n\n" +
            "Existing preferences and keep lists in the portable Data folder will be replaced. The previous settings file will be retained as a .bak copy.",
            "Import settings")) return;
        if (imported.ScheduleEnabled && imported.AutoClean &&
            !Confirm($"Enable permanent scheduled cleanup daily at {imported.ScheduleTime} while ForgeSweeper is open?\n\nOnly eligible default cache files will be cleaned. Age limits and exclusions apply.",
                "Enable scheduled cleaning")) return;
        try
        {
            foreach (var exclusion in imported.ExcludedPaths) ValidateExclusion(exclusion, requireExists: false);
            var saved = PortableSettingsStore.ReplaceReviewed(_dataFolder, imported, replacementRevision);
            _policyRevision = saved.Serialize();
            _policyUnreadable = false;
            _canResetDamagedPolicy = false;
            ResetSettingsButton.Visibility = Visibility.Collapsed;
            var preferences = ToPreferences(saved);
            _preferences = preferences;
            AgeSelect.SelectedIndex = preferences.MinimumAgeHours == 168 ? 1 : 0;
            ExclusionsBox.Text = string.Join(Environment.NewLine, preferences.ExcludedPaths);
            ApplyPromptSetting();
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

    private void ResetSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_busy || !_canResetDamagedPolicy) return;
        try
        {
            var revision = PortableSettingsStore.CaptureReplacementRevision(_dataFolder);
            // A different portable window may already have recovered this policy.
            CheckCurrentPolicy();
            if (!_canResetDamagedPolicy || !Confirm("Reset exclusions and cookie keep lists to empty and disable scheduling? The previous settings file will be preserved beside its replacement.", "Recover settings")) return;
            PortableSettingsStore.ReplaceReviewed(_dataFolder, ToPortableSettings(new(), new()), revision,
                () => ReadEffectiveSettings(migrate: false));
            LoadPreferences();
            InvalidateScan();
            RefreshBrowserProfiles();
            UpdateSchedule();
            StatusText.Text = "Defaults restored. Review your exclusions and kept sites before cleaning.";
        }
        catch (Exception ex)
        {
            CheckCurrentPolicy();
            MessageBox.Show(this, ex.Message, "Could not restore settings");
        }
    }

    private static Preferences ToPreferences(PortableSettings settings) => new()
    {
        MinimumAgeHours = settings.MinimumAgeHours,
        ExcludedPaths = settings.ExcludedPaths,
        MonitorEnabled = settings.MonitorEnabled,
        CleanupPromptMiB = settings.CleanupPromptMiB,
        ScheduleEnabled = settings.ScheduleEnabled,
        ScheduleTime = settings.ScheduleTime,
        AutoClean = settings.AutoClean
    };

    private static PortableSettings ToPortableSettings(Preferences preferences, Dictionary<string, string[]> lists) =>
        new(PortableSettings.CurrentFormatVersion, preferences.MinimumAgeHours, preferences.ExcludedPaths,
            preferences.MonitorEnabled, preferences.ScheduleEnabled, preferences.ScheduleTime, preferences.AutoClean, lists)
        { CleanupPromptMiB = preferences.CleanupPromptMiB };
}
