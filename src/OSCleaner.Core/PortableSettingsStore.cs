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
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));
        var acquired = CrossProcessMutex.TryAcquire(@"Local\ForgeSweeper.Settings." + identity, out var lease);
        using (lease)
        {
            if (!acquired) throw new IOException("Another ForgeSweeper window is saving settings. Try again.");
            var settings = update(Read(directory));
            var json = settings.Serialize();
            var validated = PortableSettings.Parse(json);
            var path = Path.Combine(directory, FileName);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(directory);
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
                File.Move(staging, path, overwrite: true);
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
}
