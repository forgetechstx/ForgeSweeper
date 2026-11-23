using System.IO;
using OSCleaner.Core;

namespace OSCleaner.App;

/// <summary>
/// Guards every portable Data read/write against a junction or symbolic link planted
/// between the application folder and a privileged location. Core writers already do
/// this; the WPF layer writes reports and settings directly.
/// </summary>
internal static class AppPaths
{
    public static string DataFolder { get; } = Path.Combine(AppContext.BaseDirectory, "Data");

    public static string EnsureDataDirectory(params string[] segments)
    {
        var path = DataFolder;
        PathSafety.EnsureSafeDirectory(path);
        AssertSafe(path);
        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);
            PathSafety.EnsureSafeDirectory(path);
            AssertSafe(path);
        }
        return path;
    }

    private static void AssertSafe(string path)
    {
        // A network copy has no local junction semantics and still remains usable.
        if (!PathSafety.TryNormalize(path, out _)) return;
        if (PathSafety.HasReparseAncestor(path))
            throw new IOException("The portable Data folder cannot be a symbolic link or junction.");
    }
}
