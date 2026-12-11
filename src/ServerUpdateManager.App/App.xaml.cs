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

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "Neočakávaná chyba", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
