using System.Windows;

namespace TabScreen.Host;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // DPI awareness is declared in app.manifest (PerMonitorV2), which keeps
        // capture and input coordinates aligned on scaled displays.

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "TabScreen", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }
}
