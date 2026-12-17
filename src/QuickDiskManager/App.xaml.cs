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
