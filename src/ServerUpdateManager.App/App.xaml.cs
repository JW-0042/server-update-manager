using System.Windows;
using System.Windows.Threading;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.App.Views;

namespace ServerUpdateManager.App;

public partial class App : Application
{
    public static AppServices Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        Services = new AppServices();

        var login = new LoginWindow(Services);
        if (login.ShowDialog() != true)
        {
            Shutdown();
            return;
        }

        var main = new MainWindow { DataContext = new MainViewModel(Services) };
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Dispose();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { Services?.Log.Write(Services.OperatorName, "-", "Unhandled", e.Exception.ToString()); } catch { /* best effort */ }
        MessageBox.Show(e.Exception.Message, "Unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        if (MainWindow is null) Shutdown(1);
    }
}
