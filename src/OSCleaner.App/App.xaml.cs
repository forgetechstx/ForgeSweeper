using System.Windows;

namespace OSCleaner.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 1 && e.Args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            // Exercise compiled views without opening an interactive window.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await SelfTest.RunAsync(e.Args.Length > 1 ? e.Args[1] : null));
            return;
        }
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var splash = new StartupSplash();
        splash.ContentRendered += InitializeMainWindow;
        splash.Show();
    }

    private async void InitializeMainWindow(object? sender, EventArgs e)
    {
        if (sender is not StartupSplash splash) return;
        splash.ContentRendered -= InitializeMainWindow;
        try
        {
            await Task.WhenAll(Task.Run(Elevation.CaptureStartupImage), Task.Delay(500));
            var window = new MainWindow();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
            splash.Close();
        }
        catch (Exception error)
        {
            splash.Close();
            MessageBox.Show(error.Message, "ForgeSweeper could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
