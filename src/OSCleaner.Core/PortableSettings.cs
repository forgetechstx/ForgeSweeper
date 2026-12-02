using System.Globalization;
using System.Text.Json;

namespace OSCleaner.Core;

/// <summary>A self-contained export of portable preferences and cookie keep lists.</summary>
public sealed record PortableSettings(
    int FormatVersion,
    int MinimumAgeHours,
    string[] ExcludedPaths,
    bool MonitorEnabled,
    bool ScheduleEnabled,
    string ScheduleTime,
    bool AutoClean,
    Dictionary<string, string[]> CookieKeepLists)
{
    public int CleanupPromptMiB { get; init; }

    public const int CurrentFormatVersion = 1;
    public const int MaximumBytes = 1024 * 1024;

    public static PortableSettings Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The settings file is empty.");
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw new InvalidDataException("The settings file exceeds the supported size.");
        PortableSettings? value;
        try { value = JsonSerializer.Deserialize<PortableSettings>(json); }
        catch (JsonException ex) { throw new InvalidDataException("The settings file is not valid JSON. " + ex.Message, ex); }
        if (value is null) throw new InvalidDataException("The settings file is empty.");
        if (value.FormatVersion != CurrentFormatVersion)
            throw new InvalidDataException("The settings file uses an unsupported format version: " + value.FormatVersion + ".");
        if (value.CleanupPromptMiB is not (0 or 256 or 1024 or 5120))
            throw new InvalidDataException("Unsupported cleanup prompt threshold.");
        if (value.MinimumAgeHours is not (24 or 168))
            throw new InvalidDataException("The file-age setting must be 24 or 168 hours.");
        if (!TimeOnly.TryParseExact(value.ScheduleTime ?? "", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("The schedule time must use HH:mm.");
        if (value.ExcludedPaths is null) throw new InvalidDataException("The settings file has no exclusion list.");
        if (value.ExcludedPaths.Length > 256) throw new InvalidDataException("The settings file has too many exclusions.");
        string[] exclusions;
        try { exclusions = value.ExcludedPaths.Select(PathSafety.Normalize).Distinct(PathSafety.Comparer).ToArray(); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("An excluded path is not a valid local absolute path: " + ex.Message, ex); }
        var lists = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (value.CookieKeepLists is null) throw new InvalidDataException("The settings file has no cookie keep lists.");
        if (value.CookieKeepLists.Count > 256) throw new InvalidDataException("The settings file has too many cookie keep lists.");
        foreach (var pair in value.CookieKeepLists)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) throw new InvalidDataException("A cookie keep list has no profile identity.");
            try { lists[pair.Key] = CookieKeepList.Normalize(pair.Value ?? throw new InvalidDataException("A cookie keep list has no entries array.")); }
            catch (ArgumentException ex) { throw new InvalidDataException("Cookie keep list for '" + pair.Key + "' is invalid: " + ex.Message, ex); }
        }
        return value with { ExcludedPaths = exclusions, CookieKeepLists = lists };
    }

    public string Serialize() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
}
