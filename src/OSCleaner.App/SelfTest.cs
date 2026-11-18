using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using OSCleaner.Core;

namespace OSCleaner.App;

/// <summary>Non-interactive smoke test for CI, Windows Sandbox, and a quick local check.</summary>
internal static class SelfTest
{
    public static int Run(string? reportPath)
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

        Check("sqlite", () => Version.TryParse(BrowserPrivacyEngine.SqliteVersion, out var version) &&
            version >= new Version(3, 51, 3));
        Check("cleanup-catalog", () => CleanupCatalog.CreateDefault().Count >= 6);
        Check("personal-root-rejected", () => !PathSafety.IsValidCleanupRoot(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OSCleanerSelfTest")));
        Check("temp-root", () => PathSafety.IsValidCleanupRoot(Path.GetTempPath()) ||
            PathSafety.IsValidCleanupRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")));
        Check("cookie-keep", () => CookieKeepList.Normalize(["example.com"]).Length == 1);
        Check("system-restore-api", () =>
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (!NativeLibrary.TryLoad("srclient.dll", out var library)) return false;
            try { return NativeLibrary.TryGetExport(library, "SRSetRestorePointW", out _); }
            finally { NativeLibrary.Free(library); }
        });
        Check("activity-history", () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "OSCleanerSelfTest-" + Guid.NewGuid().ToString("N"));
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
