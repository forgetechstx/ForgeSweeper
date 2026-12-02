using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using OSCleaner.Core;

namespace OSCleaner.App;

/// <summary>Non-interactive smoke test for CI, Windows Sandbox, and a quick local check.</summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync(string? reportPath)
    {
        var checks = new List<object>();
        var failures = 0;
        void Check(string name, Func<bool> action)
        {
            try
            {
                var ok = action();
                checks.Add(new { name, ok, error = (string?)null });
                if (!ok) failures++;
            }
            catch (Exception error)
            {
                checks.Add(new { name, ok = false, error = error.Message });
                failures++;
            }
        }

        Check("product-identity", () =>
            typeof(App).Assembly.GetName().Name == "ForgeSweeper" &&
            System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyProductAttribute>(typeof(App).Assembly)?.Product == "ForgeSweeper" &&
            string.Equals(Path.GetFileName(Environment.ProcessPath), "ForgeSweeper.exe", StringComparison.OrdinalIgnoreCase));
        Check("startup-branding", () => new StartupSplash().HasBranding);
        MainWindow? window = null;
        try
        {
            window = new MainWindow();
            var rendered = await window.VerifyMaintenanceOverviewAsync();
            Check("maintenance-overview", () => rendered);
            Check("cleanup-threshold-prompt", window.VerifyCleanupPrompt);
            Check("cleanup-review-selection", window.VerifyCleanupReview);
        }
        catch (Exception error)
        {
            checks.Add(new { name = "maintenance-overview", ok = false, error = error.Message });
            failures++;
        }
        finally { window?.Close(); }

        Check("sqlite", () => Version.TryParse(BrowserPrivacyEngine.SqliteVersion, out var version) &&
            version >= new Version(3, 51, 3));
        Check("cleanup-catalog", () => CleanupCatalog.CreateDefault().Count >= 6);
        Check("personal-root-rejected", () => !PathSafety.IsValidCleanupRoot(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ForgeSweeperSelfTest")));
        Check("temp-root", () => PathSafety.IsValidCleanupRoot(Path.GetTempPath()) ||
            PathSafety.IsValidCleanupRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")));
        Check("cookie-keep", () => CookieKeepList.Normalize(["example.com"]).Length == 1);
        // System Restore is an optional client-Windows capability, not supported
        // on Windows Server (including GitHub-hosted Windows runners). Report its
        // absence explicitly rather than treating it as a broken portable build.
        try
        {
            var available = false;
            if (OperatingSystem.IsWindows() && NativeLibrary.TryLoad("srclient.dll", out var library))
            {
                try { available = NativeLibrary.TryGetExport(library, "SRSetRestorePointW", out _); }
                finally { NativeLibrary.Free(library); }
            }
            checks.Add(new { name = "system-restore-api", ok = (bool?) (available ? true : null),
                optional = true, skipped = !available,
                note = available ? "API available; no restore point was requested." : "Optional API unavailable on this platform; restore-point support is not established." });
        }
        catch (Exception error)
        {
            checks.Add(new { name = "system-restore-api", ok = (bool?)null, optional = true, skipped = true, note = error.Message });
        }
        Check("activity-history", () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "ForgeSweeperSelfTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var history = new ActivityHistory(directory);
                var record = history.Start("self-test", "local");
                history.Complete(record, "Completed", "In-memory self-test completed.");
                return history.Read(1).Records.Count == 1;
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch { }
            }
        });

        var report = new
        {
            ok = failures == 0,
            version = typeof(SelfTest).Assembly.GetName().Version?.ToString(),
            os = Environment.OSVersion.VersionString,
            utc = DateTime.UtcNow,
            failures,
            checks
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            try { File.WriteAllText(reportPath, json); }
            catch { return 2; }
        }
        return failures == 0 ? 0 : 1;
    }
}
