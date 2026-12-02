using System.Security.Cryptography;
using System.Text;

namespace OSCleaner.Core;

/// <summary>Commits preferences and cookie rules as one portable file.</summary>
public static class PortableSettingsStore
{
    public const string FileName = "settings.json";

    public static PortableSettings? Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (Directory.Exists(directory) && PathSafety.HasReparseAncestor(directory))
            throw new IOException("Settings cannot be read through a linked directory.");
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (stream)
        {
            if (PathSafety.HasReparseAncestor(path) || stream.Length > PortableSettings.MaximumBytes)
                throw new InvalidDataException("The settings file is linked or exceeds the supported size.");
            using var reader = new StreamReader(stream);
            return PortableSettings.Parse(reader.ReadToEnd());
        }
    }

    public static PortableSettings Save(string directory, Func<PortableSettings?, PortableSettings> update)
    {
        using var lease = Acquire(directory);
        return Write(directory, update(Read(directory)), preservePrevious: false);
    }

    // A replacement review also works with damaged JSON and pre-migration preferences.
    public static string CaptureReplacementRevision(string directory)
    {
        if (Directory.Exists(directory) && PathSafety.HasReparseAncestor(directory))
            throw new IOException("Settings cannot be recovered through a linked directory.");
        string Fingerprint(string name)
        {
            var path = Path.Combine(directory, name);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (PathSafety.HasReparseAncestor(path)) throw new IOException("Settings cannot be recovered through a linked file.");
                // Oversized files are always invalid. Bound UI-thread I/O for the recovery prompt.
                if (stream.Length > PortableSettings.MaximumBytes)
                    return $"oversized:{stream.Length}:{File.GetLastWriteTimeUtc(path).Ticks}";
                return Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (FileNotFoundException) { return "missing"; }
            catch (DirectoryNotFoundException) { return "missing"; }
        }

        var current = Fingerprint(FileName);
        return current != "missing" ? current : "legacy:" + Fingerprint("preferences.json") + ":" + Fingerprint("cookie-keep-lists.json");
    }

    public static PortableSettings ReplaceReviewed(string directory, PortableSettings replacement, string expectedRevision,
        Action? validateResetSource = null)
    {
        using var lease = Acquire(directory);
        if (CaptureReplacementRevision(directory) != expectedRevision)
            throw new InvalidOperationException("Settings changed after the review. Reload them before replacing anything.");
        if (validateResetSource is not null)
        {
            try { validateResetSource(); }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or ArgumentException)
            {
                return Write(directory, replacement, preservePrevious: true);
            }
            throw new InvalidOperationException("A readable settings policy is already available. Reload it before making changes.");
        }
        return Write(directory, replacement, preservePrevious: true);
    }

    public static T WithReviewedPolicy<T>(string directory, string? revision, Func<T> action)
    {
        using var lease = Acquire(directory);
        RequireRevision(Read(directory), revision);
        return action();
    }

    public static void RequireRevision(PortableSettings? current, string? revision)
    {
        if (current?.Serialize() != revision)
            throw new InvalidOperationException("Portable settings changed. Refresh the settings and review again.");
    }

    private static IDisposable Acquire(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));
        if (CrossProcessMutex.TryAcquire(@"Local\ForgeSweeper.Settings." + identity, out var lease)) return lease!;
        lease?.Dispose();
        throw new IOException("Another ForgeSweeper window is using the cleanup settings. Try again.");
    }

    private static PortableSettings Write(string directory, PortableSettings settings, bool preservePrevious)
    {
        var json = settings.Serialize();
        var validated = PortableSettings.Parse(json);
        var path = Path.Combine(directory, FileName);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        PathSafety.EnsureSafeDirectory(directory);
        if (PathSafety.HasReparseAncestor(directory))
            throw new IOException("Settings cannot be saved through a linked directory.");
        var created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Encoding.UTF8.GetBytes(json));
                stream.Flush(flushToDisk: true);
            }
            if (PathSafety.HasReparseAncestor(staging))
                throw new IOException("The settings staging path changed.");
            if (File.Exists(path) && PathSafety.HasReparseAncestor(path))
                throw new IOException("The existing settings file is linked.");
            if (preservePrevious && File.Exists(path))
                File.Replace(staging, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else File.Move(staging, path, overwrite: true);
            created = false;
            return validated;
        }
        finally
        {
            if (created && File.Exists(staging) && !PathSafety.HasReparseAncestor(staging))
                File.Delete(staging);
        }
    }
}
