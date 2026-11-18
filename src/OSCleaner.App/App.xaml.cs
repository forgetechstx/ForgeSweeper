using System.Windows;

namespace OSCleaner.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 1 && e.Args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            // Non-interactive mode for CI and the Windows Sandbox harness; no window is created.
            Shutdown(SelfTest.Run(e.Args.Length > 1 ? e.Args[1] : null));
            return;
        }
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
