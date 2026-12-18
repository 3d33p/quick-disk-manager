using System.Windows;
using System.Windows.Threading;
using QuickDiskManager.UI;

namespace QuickDiskManager
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Elevated helper mode: apply a list of changes and exit, without any window.
            if (e.Args.Length == 3 && e.Args[0] == "--apply")
            {
                Shutdown(Elevation.RunHelper(e.Args[1], e.Args[2]));
                return;
            }
            if (e.Args.Length == 3 && e.Args[0] == "--health" && int.TryParse(e.Args[1], out int disk))
            {
                Shutdown(Elevation.RunHealthHelper(disk, e.Args[2]));
                return;
            }

            DispatcherUnhandledException += OnUnhandled;
            ThemeManager.Init(this);
            var main = new QuickDiskManager.MainWindow();
            MainWindow = main;
            main.Show();
        }

        void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            Dialogs.Info(MainWindow, "Unexpected error", e.Exception.Message, danger: true);
        }
    }
}
