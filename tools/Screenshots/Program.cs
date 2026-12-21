using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ServerUpdateManager.App;
using ServerUpdateManager.App.ViewModels;
using ServerUpdateManager.App.Views;
using ServerUpdateManager.Core.Models;
using ServerUpdateManager.Core.Storage;

namespace ServerUpdateManager.Screenshots;

/// <summary>
/// Opens the real SUM windows against the scripted <see cref="DemoWorld"/>, runs the real commands
/// (Check status, Install updates, Restart, AD search) and saves PNG screenshots for the User Guide.
/// Usage: SumScreenshots &lt;output folder&gt;
/// </summary>
internal static class Program
{
    private static int _exitCode;

    [STAThread]
    private static int Main(string[] args)
    {
        var outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "screenshots");
        Directory.CreateDirectory(outDir);
        var en = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = en;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = en;

        // The real application object: it brings the shared styles and converters from App.xaml.
        // Its OnStartup (sign-in dialog) is not used: the dispatcher runs without Application.Run.
        var app = new ServerUpdateManager.App.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Never hang a CI runner: give up after a few minutes.
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMinutes(6));
            Console.Error.WriteLine("Watchdog: screenshots did not finish in time.");
            Environment.Exit(2);
        }) { IsBackground = true };
        watchdog.Start();

        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try
            {
                await new Script(outDir).RunAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                _exitCode = 1;
            }
            finally
            {
                Console.Out.Flush();
                Environment.Exit(_exitCode);
            }
        });
        Dispatcher.Run();
        return _exitCode;
    }
}

internal sealed class DemoDialogs : IUiDialogs
{
    public bool Confirm(string title, string text) => true;
    public string? AskText(string title, string prompt, string initial = "") => null;
    public string? PickSaveFile(string defaultName, string filter) => null;
    public string? PickOpenFile(string filter) => null;
    public void ShowServerDetail(ServerRowViewModel row) { }
    public void ShowAdBrowser(MainViewModel main) { }
    public void ShowError(string text) => Console.WriteLine("Dialog: " + text);
}

internal sealed class Script(string outDir)
{
    private readonly DemoWorld _world = new();

    public async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "sum-screenshots-" + Guid.NewGuid().ToString("N")[..8]);
        var paths = new AppPaths(Path.Combine(root, "roaming"), Path.Combine(root, "local"));
        var time = new FastTimeProvider(20);
        using var services = new AppServices(paths, _world, _world, time);

        var s = services.Settings;
        s.Domain = DemoWorld.Domain;
        s.UserName = DemoWorld.User;
        s.MaxParallel = 10;
        s.DetectIis = true;
        s.CheckIis2Bleed = s.CheckNemesIis = s.CheckCve2026105519 = true;
        s.InstallPollSeconds = 10;
        s.HiddenColumns = ["Time zone"];
        services.SaveSettings();
        services.Groups.Save(DemoWorld.Groups());

        Shots.Step($"Screen {SystemParameters.PrimaryScreenWidth}x{SystemParameters.PrimaryScreenHeight}");
        // ---- 1. Sign-in ----
        Shots.Step("1. Sign-in");
        var login = new LoginWindow(services) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
        Shots.PrepareLarge(login);
        login.Show();
        ((PasswordBox)login.FindName("PasswordBox")).Password = "demo-password-123";
        await Shots.Save(login, Path.Combine(outDir, "01-sign-in.png"));
        login.Close();

        using (var pw = new SecureString())
        {
            foreach (var ch in "demo") pw.AppendChar(ch);
            services.SetCredential(new AdminCredential(DemoWorld.Domain, DemoWorld.User, pw));
        }
        services.Log.Write(services.OperatorName, "-", "Sign-in", "OK");

        // ---- 2. Main window after Check status ----
        Shots.Step("2. Main window after Check status");
        var vm = new MainViewModel(services);
        var main = new MainWindow { DataContext = vm, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1910, Height = 640 };
        vm.Dialogs = new DemoDialogs();
        DeferLogAutoScroll(main, vm);
        Shots.PrepareLarge(main);
        main.Show();
        main.Activate();
        var groupList = (ListBox)main.FindName("GroupList");
        var grid = (DataGrid)main.FindName("ServerGrid");
        groupList.SelectedItems.Add(vm.Groups.First(g => g.Name.StartsWith("Web")));
        await Shots.Settle();

        await vm.ScanCommand.ExecuteAsync(null);
        await Shots.Settle();
        await Shots.Save(main, Path.Combine(outDir, "02-main-window.png"));

        // ---- 3. Install on two servers while a status check runs on the others ----
        Shots.Step("3. Install on two servers while a status check runs on the others");
        var web02 = vm.Row("web02.corp.example.com");
        var web06 = vm.Row("web06.corp.example.com");
        Select(grid, web02, web06);
        await Shots.Settle(200);
        var install = vm.InstallCommand.ExecuteAsync(null);
        await Shots.WaitUntil(() => web02.Progress >= 15 && web06.Progress >= 5, TimeSpan.FromSeconds(60));
        grid.SelectedItems.Clear();
        foreach (var h in new[] { "web01", "web03", "web04", "web05" })
            _world[$"{h}.corp.example.com"].LatencyMs = 4000;
        var scan = vm.ScanCommand.ExecuteAsync(null);
        await Shots.WaitUntil(() => web02.Progress >= 40, TimeSpan.FromSeconds(60));
        await Shots.Save(main, Path.Combine(outDir, "03-install-in-progress.png"));

        // ---- 4. Server details of a server that is installing ----
        Shots.Step("4. Server details of a server that is installing");
        var detail = new ServerDetailWindow { DataContext = web06, WindowStartupLocation = WindowStartupLocation.Manual, Left = 60, Top = 60, Width = 1180, Height = 600 };
        Shots.PrepareLarge(detail);
        detail.Show();
        await Shots.WaitUntil(() => web06.Updates.Any(u => u.EvaluationState == UpdateEvaluationState.Installing && u.PercentComplete >= 45), TimeSpan.FromSeconds(60));
        await Shots.Settle();
        await Shots.Save(detail, Path.Combine(outDir, "04-server-details-installing.png"));
        detail.Close();

        await install;
        await scan;
        foreach (var h in new[] { "web01", "web03", "web04", "web05" })
            _world[$"{h}.corp.example.com"].LatencyMs = 250;
        await Shots.Settle();

        // ---- 5. Select pending restart ----
        Shots.Step("5. Select pending restart");
        grid.SelectedItems.Clear();
        vm.SelectPendingRebootCommand.Execute(null);
        grid.Focus();
        await Shots.Settle();
        await Shots.Save(main, Path.Combine(outDir, "05-select-pending-restart.png"));

        // ---- 6. Server details after install: restart reasons and history ----
        Shots.Step("6. Server details after install: restart reasons and history");
        detail = new ServerDetailWindow { DataContext = web02, WindowStartupLocation = WindowStartupLocation.Manual, Left = 60, Top = 60, Width = 1180, Height = 600 };
        Shots.PrepareLarge(detail);
        detail.Show();
        await Shots.Settle();
        await Shots.Save(detail, Path.Combine(outDir, "06-server-details-pending-restart.png"));
        detail.Close();

        // ---- 7. Restart one by one ----
        Shots.Step("7. Restart one by one");
        main.Activate();
        vm.Parallel = false;
        vm.StopOnError = true;
        await Shots.Settle(200);
        var restart = vm.RestartCommand.ExecuteAsync(null);
        await Shots.WaitUntil(() => web02.Message.StartsWith("Waiting for the server") || web02.Message.Contains("rescanning"), TimeSpan.FromSeconds(60));
        await Shots.Settle(150);
        await Shots.Save(main, Path.Combine(outDir, "07-restart-one-by-one.png"));
        await restart;
        grid.SelectedItems.Clear();
        vm.Parallel = true;
        vm.StopOnError = false;
        await Shots.Settle(200);
        await vm.ScanCommand.ExecuteAsync(null);
        await Shots.Settle();
        await Shots.Save(main, Path.Combine(outDir, "08-after-restart.png"));

        // ---- 9. AD browser ----
        Shots.Step("9. AD browser");
        var adVm = new AdBrowserViewModel(services, vm);
        var ad = new AdBrowserWindow { DataContext = adVm, WindowStartupLocation = WindowStartupLocation.Manual, Left = 30, Top = 30, Width = 1480, Height = 640 };
        Shots.PrepareLarge(ad);
        ad.Show();
        await adVm.LoadOusCommand.ExecuteAsync(null);
        await adVm.SearchCommand.ExecuteAsync(null);
        adVm.HideInactive = true;
        await Shots.Settle();
        var results = (DataGrid)ad.FindName("ResultGrid");
        adVm.TargetGroup = vm.Groups.First(g => g.Name.StartsWith("Application"));
        foreach (var c in adVm.Results.Where(c => c.Name is "APP02" or "APP03"))
            results.SelectedItems.Add(c);
        results.Focus();
        await Shots.Settle();
        await Shots.Save(ad, Path.Combine(outDir, "09-ad-browser.png"));
        ad.Close();

        main.Close();
        try { Directory.Delete(root, true); } catch { /* temp */ }
    }

    /// <summary>
    /// MainWindow scrolls the log inside LogLines.CollectionChanged, before the ListBox has seen the new line.
    /// With the fast scripted jobs that can make WPF report an inconsistent ItemsControl, so for the screenshots
    /// the window's handler is replaced by the same scroll, posted after the ListBox has processed the change.
    /// </summary>
    private static void DeferLogAutoScroll(MainWindow main, MainViewModel vm)
    {
        var field = typeof(System.Collections.ObjectModel.ObservableCollection<string>)
            .GetField("CollectionChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (field?.GetValue(vm.LogLines) is System.Collections.Specialized.NotifyCollectionChangedEventHandler handlers)
        {
            foreach (var d in handlers.GetInvocationList())
            {
                if (d.Method.DeclaringType?.FullName?.StartsWith("ServerUpdateManager.App.Views.MainWindow") == true)
                    vm.LogLines.CollectionChanged -= (System.Collections.Specialized.NotifyCollectionChangedEventHandler)d;
            }
        }
        var log = (ListBox)main.FindName("LogList");
        vm.LogLines.CollectionChanged += (_, _) => main.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (log.Items.Count > 0) log.ScrollIntoView(log.Items[log.Items.Count - 1]);
        });
    }

    private static void Select(DataGrid grid, params ServerRowViewModel[] rows)
    {
        grid.SelectedItems.Clear();
        foreach (var r in rows) grid.SelectedItems.Add(r);
        grid.Focus();
    }
}

internal static class Shots
{
    public const double Scale = 1.0;

    public static async Task Settle(int ms = 500)
    {
        await Task.Delay(ms);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    public static void Step(string text) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");

    public static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("Demo state not reached in time.");
            await Task.Delay(50);
        }
    }

    public static async Task Save(Window w, string path)
    {
        w.Activate();
        await Settle(300);
        Step($"Saving {Path.GetFileName(path)} ({w.ActualWidth}x{w.ActualHeight})");
        try
        {
            // The real window with its Windows title bar. PrintWindow sends messages to the window's
            // (this) thread, so call it from another thread.
            var hwnd = new WindowInteropHelper(w).Handle;
            await Task.Run(() => SaveFrame(hwnd, path)).WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"PrintWindow failed for {path} ({ex.Message}); saving the client area instead.");
            SaveContent(w, path);
        }
        Console.WriteLine("Saved " + path);
    }

    /// <summary>Renders the window's client area at <see cref="Scale"/>x through WPF (crisp, no title bar).</summary>
    private static void SaveContent(Window w, string path)
    {
        var root = (FrameworkElement)w.Content;
        root.UpdateLayout();
        var width = root.ActualWidth;
        var height = root.ActualHeight;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(width * Scale), (int)Math.Ceiling(height * Scale),
            96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(w.Background ?? Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, width, height));
        }
        rtb.Render(dv);
        WritePng(rtb, path);
    }

    private static void WritePng(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }

    /// <summary>Real window including the Windows title bar, through PrintWindow (1x).</summary>
    private static void SaveFrame(IntPtr hwnd, string path)
    {
        if (!Native.GetWindowRect(hwnd, out var wr)) throw new InvalidOperationException("GetWindowRect failed");
        var fr = wr;
        Native.DwmGetWindowAttribute(hwnd, 9, out fr, Marshal.SizeOf<Native.RECT>());
        var width = wr.Right - wr.Left;
        var height = wr.Bottom - wr.Top;
        var screen = Native.GetDC(IntPtr.Zero);
        var mem = Native.CreateCompatibleDC(screen);
        var bmp = Native.CreateCompatibleBitmap(screen, width, height);
        var old = Native.SelectObject(mem, bmp);
        try
        {
            if (!Native.PrintWindow(hwnd, mem, 2)) throw new InvalidOperationException("PrintWindow returned false");
            Native.SelectObject(mem, old);
            var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var crop = new Int32Rect(Math.Max(0, fr.Left - wr.Left), Math.Max(0, fr.Top - wr.Top),
                Math.Min(width, fr.Right - fr.Left), Math.Min(height, fr.Bottom - fr.Top));
            if (crop.Width <= 0 || crop.Height <= 0 || crop.X + crop.Width > width || crop.Y + crop.Height > height)
                crop = new Int32Rect(0, 0, width, height);
            WritePng(new CroppedBitmap(src, crop), path);
        }
        finally
        {
            Native.DeleteObject(bmp);
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>Lets windows be larger than the (small) CI screen.</summary>
    public static void PrepareLarge(Window w)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        HwndSource.FromHwnd(hwnd)!.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            const int WM_GETMINMAXINFO = 0x0024;
            if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
            var mmi = Marshal.PtrToStructure<Native.MINMAXINFO>(lParam);
            mmi.ptMaxTrackSize = new Native.POINT { X = 4000, Y = 3000 };
            mmi.ptMaxSize = new Native.POINT { X = 4000, Y = 3000 };
            Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
            return IntPtr.Zero;
        });
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
}
