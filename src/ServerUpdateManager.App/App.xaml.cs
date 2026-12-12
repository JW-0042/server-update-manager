using System.IO;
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
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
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
        LogCrash("DispatcherUnhandled", e.Exception);
        MessageBox.Show(e.Exception.Message, "Unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        if (MainWindow is null) Shutdown(1);
    }

    private void OnDomainUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash("AppDomainUnhandled", ex);
        else
            LogCrash("AppDomainUnhandled", new Exception(e.ExceptionObject?.ToString() ?? "Unknown fatal error"));
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("UnobservedTask", e.Exception);
        e.SetObserved();
    }

    private static readonly object CrashLogLock = new();

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            Services?.Log.Write(Services.OperatorName, "-", source, ex.ToString());
            if (Services is not null)
            {
                lock (CrashLogLock)
                {
                    Directory.CreateDirectory(Services.Paths.LogDirectory);
                    var crashFile = Path.Combine(Services.Paths.LogDirectory, "crash.log");
                    File.AppendAllText(crashFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
                }
            }
        }
        catch { /* best effort */ }
    }
}
