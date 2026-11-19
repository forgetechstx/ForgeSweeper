using System.Reflection;
using System.Windows;

namespace OSCleaner.App;

public partial class StartupSplash : Window
{
    internal static string BuildVersion =>
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(App).Assembly.GetName().Version?.ToString(3)
        ?? "";

    internal bool HasBranding =>
        CompanyLogo.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: > 0 } &&
        VersionText.Text.EndsWith("Version " + BuildVersion, StringComparison.Ordinal) &&
        !string.IsNullOrEmpty(BuildVersion);

    public StartupSplash()
    {
        InitializeComponent();
        VersionText.Text = $"Portable Windows maintenance · Version {BuildVersion}";
    }
}
