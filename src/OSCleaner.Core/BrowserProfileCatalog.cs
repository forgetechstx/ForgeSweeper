using System.Security.Cryptography;
using System.Text;

namespace OSCleaner.Core;

/// <summary>Discovers only standard local profile directories; it never opens browser databases.</summary>
public static class BrowserProfileCatalog
{
    public static IReadOnlyList<BrowserProfile> Discover()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var profiles = new List<BrowserProfile>();
        AddChromium(profiles, "chrome", "Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"), "chrome");
        AddChromium(profiles, "edge", "Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"), "msedge");
        AddChromium(profiles, "brave", "Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"), "brave");
        foreach (var directory in SafeDirectories(Path.Combine(roaming, "Mozilla", "Firefox", "Profiles")))
            profiles.Add(Create("firefox", "Firefox", directory, BrowserFamily.Firefox, ["firefox"]));
        return profiles.OrderBy(p => p.BrowserName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProfileName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Maps a requested data category to its exact known database filename.</summary>
    public static string GetDatabasePath(BrowserProfile profile, BrowserDataKind kind)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var root = PathSafety.Normalize(profile.RootPath);
        if (!PathSafety.IsValidCleanupRoot(root)) throw new ArgumentException("The browser profile directory is too broad.", nameof(profile));
        return (profile.Family, kind) switch
        {
            (BrowserFamily.Chromium, BrowserDataKind.History) => Path.Combine(root, "History"),
            (BrowserFamily.Chromium, BrowserDataKind.Cookies) => ChromiumCookiesPath(root),
            (BrowserFamily.Firefox, BrowserDataKind.History) => Path.Combine(root, "places.sqlite"),
            (BrowserFamily.Firefox, BrowserDataKind.Cookies) => Path.Combine(root, "cookies.sqlite"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), "This browser data category is not supported.")
        };
    }

    private static string ChromiumCookiesPath(string root)
    {
        var network = Path.Combine(root, "Network");
        try
        {
            var attributes = File.GetAttributes(network);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new InvalidOperationException("The browser Network location is not a directory.");
            // Never fall back to stale legacy cookies if a modern Network directory exists.
            return Path.Combine(network, "Cookies");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return Path.Combine(root, "Cookies");
    }

    private static void AddChromium(List<BrowserProfile> profiles, string id, string browserName, string userData, string processName)
    {
        foreach (var directory in SafeDirectories(userData))
        {
            var name = Path.GetFileName(directory);
            if (name.Equals("Default", StringComparison.Ordinal) || name.StartsWith("Profile ", StringComparison.Ordinal))
                profiles.Add(Create(id, browserName, directory, BrowserFamily.Chromium, [processName]));
        }
    }

    private static BrowserProfile Create(string browserId, string browserName, string root, BrowserFamily family, string[] processNames)
    {
        root = PathSafety.Normalize(root);
        // Key keep lists to the browser and profile directory name, not the absolute
        // path: moving or restoring a profile must not silently drop its policy.
        var name = Path.GetFileName(root);
        var identifier = string.IsNullOrEmpty(name)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))
            : name;
        return new(browserId + ":" + identifier, browserName, Path.GetFileName(root), family, root, processNames);
    }

    /// <summary>The pre-0.10 profile key (browser id plus SHA-256 of the absolute path).
    /// Used only to carry an existing keep list across the upgrade.</summary>
    public static string LegacyId(BrowserProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var separator = profile.Id.IndexOf(':');
        var browserId = separator > 0 ? profile.Id[..separator] : "browser";
        var root = PathSafety.Normalize(profile.RootPath);
        var oldIdentifier = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        return browserId + ":" + oldIdentifier;
    }

    private static IEnumerable<string> SafeDirectories(string parent)
    {
        string[] directories;
        try
        {
            parent = PathSafety.Normalize(parent);
            if (!Directory.Exists(parent) || PathSafety.HasReparseAncestor(parent)) return [];
            directories = Directory.GetDirectories(parent);
        }
        catch (Exception ex) when (IsFileError(ex)) { return []; }
        var result = new List<string>();
        foreach (var directory in directories)
        {
            try
            {
                if (PathSafety.IsValidCleanupRoot(directory) && !PathSafety.HasReparseAncestor(directory)) result.Add(directory);
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
        return result;
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
