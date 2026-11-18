using System.Text.Json;

namespace OSCleaner.Core;

/// <summary>Explicitly saved per-profile settings beside the portable executable.</summary>
public static class CookieKeepListStore
{
    private const long MaximumBytes = 256 * 1024;

    public static Dictionary<string, string[]> Load(string path)
    {
        if (!File.Exists(path)) return new(StringComparer.Ordinal);
        if (PathSafety.HasReparseAncestor(path))
            throw new IOException("Cookie keep lists cannot be read through a symbolic link or junction.");
        var info = new FileInfo(path);
        if (info.Length > MaximumBytes)
            throw new InvalidDataException("Cookie keep lists exceed the supported " + MaximumBytes / 1024 + " KiB size.");
        var lists = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Cookie keep lists could not be read.");
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var pair in lists)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
                throw new InvalidDataException("Cookie keep lists contain an empty profile identity.");
            try { result[pair.Key] = CookieKeepList.Normalize(pair.Value ?? throw new InvalidDataException("A cookie keep list is invalid.")); }
            catch (ArgumentException ex)
            {
                // Name the offending entry so the file can be repaired without guesswork.
                throw new InvalidDataException("Cookie keep list for '" + pair.Key + "' is invalid: " + ex.Message, ex);
            }
        }
        return result;
    }

    public static void Save(string path, string profileId, IEnumerable<string> domains, string? legacyProfileId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        var normalized = CookieKeepList.Normalize(domains);
        var lists = Load(path); // Never silently replace unreadable preservation settings.
        if (legacyProfileId is not null && !string.Equals(legacyProfileId, profileId, StringComparison.Ordinal))
            lists.Remove(legacyProfileId);
        lists[profileId] = normalized;
        Replace(path, lists);
    }

    /// <summary>Replaces every profile's list in one atomic write (settings import).</summary>
    public static void Replace(string path, IReadOnlyDictionary<string, string[]> lists)
    {
        ArgumentNullException.ThrowIfNull(lists);
        var normalized = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var pair in lists)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) throw new InvalidDataException("A cookie keep list has no profile identity.");
            normalized[pair.Key] = CookieKeepList.Normalize(pair.Value);
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        if (PathSafety.HasReparseAncestor(directory))
            throw new IOException("Cookie keep lists cannot be written through a symbolic link or junction.");
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
