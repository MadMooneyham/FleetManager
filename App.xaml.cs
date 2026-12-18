using System.Windows;
using System.Windows.Threading;

namespace FleetConsole;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // A background fault should surface as a message, not a silent process exit.
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            MessageBox.Show((args.ExceptionObject as Exception)?.Message ?? "Unknown fatal error.",
                            "Mad Mooney's Magic Management Console TM", MessageBoxButton.OK, MessageBoxImage.Error);
        base.OnStartup(e);
    }

    private static void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "Mad Mooney's Magic Management Console TM", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
