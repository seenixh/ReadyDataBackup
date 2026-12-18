using System.Windows;
using System.Windows.Threading;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandled;
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        EngineLog.Error("Unhandled UI exception", e.Exception);
        MessageBox.Show(e.Exception.Message + "\n\nThis was written to the log. To report it, use Settings › Logs and problem reports › Save logs…",
            "Ready Data Backup", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
