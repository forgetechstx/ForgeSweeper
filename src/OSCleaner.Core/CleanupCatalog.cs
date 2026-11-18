namespace OSCleaner.Core;

public static class CleanupCatalog
{
    public static IReadOnlyList<CleanupTarget> CreateDefault()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        // Use the ambient temp directory only when it is a safe cleanup root. A TEMP
        // redirected into Documents/Desktop would otherwise turn the default category
        // into a recursive personal-file deleter; fall back to the standard location.
        var ambientTemp = Path.GetTempPath();
        var userTemp = PathSafety.IsValidCleanupRoot(ambientTemp)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(ambientTemp))
            : Path.Combine(local, "Temp");
        var targets = new List<CleanupTarget>
        {
            new("user-temp", "User temporary files", "Temporary files older than 24 hours in your user temp folder. Files in use are skipped.", "Windows", [userTemp]),
            new("windows-temp", "Windows temporary files", "System temporary files older than 24 hours. Some files require administrator access.", "Windows", [Path.Combine(windows, "Temp")]),
            new("directx-cache", "DirectX shader cache", "Cached shaders are rebuilt by games and Windows when needed.", "Windows", [Path.Combine(local, "D3DSCache")]),
            new("error-reports", "Windows error reports", "Archived and queued diagnostic reports. Removes information useful for troubleshooting.", "Windows", [Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"), Path.Combine(local, "Microsoft", "Windows", "WER", "ReportQueue"), Path.Combine(common, "Microsoft", "Windows", "WER", "ReportArchive"), Path.Combine(common, "Microsoft", "Windows", "WER", "ReportQueue")], false),
            new("crash-dumps", "Application crash dumps", "Old crash dumps in your profile. Removes information useful for troubleshooting.", "Windows", [Path.Combine(local, "CrashDumps")], false, SearchPattern: "*.dmp"),
            new("recent-shortcuts", "Recent document shortcuts", "Clears Explorer's recent-file shortcuts. Original documents are preserved.", "Privacy", [Path.Combine(roaming, "Microsoft", "Windows", "Recent")], false, SearchPattern: "*.lnk", Recursive: false)
        };
        AddChromium(targets, "chrome", "Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"), "chrome");
        AddChromium(targets, "edge", "Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"), "msedge");
        AddChromium(targets, "brave", "Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"), "brave");
        var firefoxRoots = SafeDirectories(Path.Combine(local, "Mozilla", "Firefox", "Profiles"))
            .Select(p => Path.Combine(p, "cache2", "entries")).ToArray();
        targets.Add(new("firefox-cache", "Firefox cache", "Cached web content only. Close Firefox before scanning and cleaning.", "Browsers", firefoxRoots, true, ["firefox"]));
        return targets;
    }

    private static void AddChromium(List<CleanupTarget> targets, string id, string name, string userData, string process)
    {
        var roots = new List<string>();
        var profiles = SafeDirectories(userData).Where(p => Path.GetFileName(p) == "Default" || Path.GetFileName(p).StartsWith("Profile ", StringComparison.Ordinal)).ToArray();
        foreach (var profile in profiles)
        {
            roots.Add(Path.Combine(profile, "Cache", "Cache_Data"));
            roots.Add(Path.Combine(profile, "Code Cache"));
            roots.Add(Path.Combine(profile, "GPUCache"));
        }
        targets.Add(new(id + "-cache", name + " cache", $"Cached web content only. Close {name} before scanning and cleaning.", "Browsers", roots, true, [process]));
    }

    private static string[] SafeDirectories(string path)
    {
        try { return Directory.Exists(path) && !PathSafety.HasReparseAncestor(path) ? Directory.GetDirectories(path) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }
}
