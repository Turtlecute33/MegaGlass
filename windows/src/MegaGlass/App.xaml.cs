// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Features.Preview;
using MegaGlass.Features.Tray;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace MegaGlass;

public partial class App : Application
{
    /// Started at sign-in (Settings > Start MegaGlass when I sign in): only the tray icon shows.
    public const string BackgroundArgument = "--background";

    public static AppModel Model { get; private set; } = null!;
    public static MainWindow? MainWindow { get; private set; }

    private TrayIcon? tray;
    private bool quitting;

    public App()
    {
        InitializeComponent();
        // The app ends in Quit, after the engines had their time to write their state: not when
        // its last window closes (Quit closes the window first, and the tray icon needs no window).
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) => CrashLog.Write("UI", e.Message, e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("AppDomain", null, e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write("Task", null, e.Exception);
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        MainThread.Initialize(DispatcherQueue.GetForCurrentThread());
        // The files and folders inside a folder download get clean names, as single downloads do.
        FolderDownloadNames.Register();
        Model = new AppModel();
        // "Start MegaGlass when I sign in" follows the app when its folder moved.
        try { Features.Settings.StartupRegistration.ForThisApp()?.Synchronize(Model.Settings); }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        Model.OpenMainWindow = ShowMainWindow;
        Model.MainWindowHandle = () => MainWindow?.Handle ?? 0;
        Model.OpenPreview = request => PreviewWindow.Open(Model, request);

        MainWindow = new MainWindow(Model);
        WindowAttention.MainWindow = MainWindow.Handle;
        tray = new TrayIcon(Model, ShowMainWindow, () => Quit().Forget());
        tray.SetVisible(Model.Settings.ShowTrayIcon);
        Model.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Model.Settings.ShowTrayIcon)) tray?.SetVisible(Model.Settings.ShowTrayIcon);
        };

        RegisterLinkSchemes();
        // MegaGlass as a browser that you can choose in Default apps (this user only), and the
        // default browser before it.
        Task.Run(BrowserRouter.Register).Forget();
        BrowserRouter.RememberDefault(Model.Settings);
        var current = AppInstance.GetCurrent();
        var activation = current.GetActivatedEventArgs();
        current.Activated += (_, e) => MainThread.Post(() => Receive(e, fromOtherLaunch: true));
        bool background = Environment.GetCommandLineArgs().Contains(BackgroundArgument) && Model.Settings.ShowTrayIcon;
        if (!background) MainWindow.Activate();
        Receive(activation, fromOtherLaunch: false);
        Model.StartOnce().Forget();
    }

    /// Links from other apps and the browser router: mega:// links (like magnet links for a
    /// torrent app), and http(s) links when MegaGlass is the default browser: MEGA and protector
    /// links stay here, every other link goes on to the real browser.
    private void Receive(AppActivationArguments activation, bool fromOtherLaunch)
    {
        var urls = new List<Uri>();
        switch (activation.Kind)
        {
            case ExtendedActivationKind.Protocol when activation.Data is IProtocolActivatedEventArgs protocol:
                urls.Add(protocol.Uri);
                break;
            case ExtendedActivationKind.Launch when activation.Data is ILaunchActivatedEventArgs launch:
                urls.AddRange(UrlsIn(launch.Arguments));
                break;
        }
        if (urls.Count == 0)
        {
            // A plain second launch (Start menu, taskbar): the window comes to the front.
            if (fromOtherLaunch) ShowMainWindow();
            return;
        }
        var forward = new List<Uri>();
        var incoming = new LinkSorter.Result();
        bool empty = false;
        var hosts = Model.Settings.ProtectorHosts.ToHashSet();
        foreach (var url in urls)
        {
            var sorted = LinkSorter.Incoming(url, hosts);
            switch (url.Scheme.ToLowerInvariant())
            {
                case "mega":
                    if (sorted.IsEmpty) empty = true;
                    incoming.Add(sorted);
                    break;
                case "http" or "https":
                    if (sorted.IsEmpty) forward.Add(url);
                    else incoming.Add(sorted);
                    break;
                default:
                    // Web pages and files: the real browser opens them.
                    forward.Add(url);
                    break;
            }
        }
        if (!incoming.IsEmpty || empty) Model.ReceiveFromOtherApp(incoming);
        if (forward.Count > 0) BrowserRouter.Forward(forward, Model.Settings);
    }

    /// The URLs in a command line: each argument that is a mega:, http: or https: address.
    internal static IEnumerable<Uri> UrlsIn(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) yield break;
        foreach (var part in SplitArguments(commandLine))
        {
            string value = part.Trim().Trim('"');
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "mega" or "http" or "https") yield return uri;
        }
    }

    private static IEnumerable<string> SplitArguments(string commandLine)
    {
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (char c in commandLine)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    /// mega:// links open in this copy of MegaGlass (for this user, no administrator rights).
    private static void RegisterLinkSchemes()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) return;
            ActivationRegistrationManager.RegisterForProtocolActivation("mega", $"{exe},0", "MegaGlass", exe);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"mega:// registration: {error}");
        }
    }

    public void ShowMainWindow()
    {
        if (quitting || MainWindow is null) return;
        MainWindow.BringToFront();
    }

    /// Quits after a question when transfers or syncs run: they stop when MegaGlass quits.
    public async Task Quit()
    {
        if (quitting || MainWindow is null) return;
        if (Model.Transfers.HasActivity || Model.Syncs.IsSyncing)
        {
            ShowMainWindow();
            bool quit = await MainWindow.Confirm("Quit with active transfers or syncs?",
                "Transfers and syncs stop when MegaGlass quits. Files already transferred are kept.", "Quit", "Keep running");
            if (!quit) return;
        }
        quitting = true;
        try
        {
            tray?.Dispose();
            PreviewWindow.CloseAll();
            // The open folder links keep their caches for the next start (a Close would delete them).
            var links = Model.Links.Shutdown();
            Model.Shutdown();
            MainWindow.CloseForQuit();
            // The engines write their state and stop their threads; they get a few seconds.
            await Task.WhenAny(Task.WhenAll(Model.Engine.Destroy(), links), Task.Delay(TimeSpan.FromSeconds(5)));
        }
        catch (Exception error)
        {
            CrashLog.Write("Quit", null, error);
        }
        finally
        {
            // Always: with no window and no tray icon, nothing else can end the process.
            Exit();
        }
    }

    public static new App Current => (App)Application.Current;
}

/// The local names of the files and folders inside a folder download, for all engines.
internal static unsafe class FolderDownloadNames
{
    public static void Register()
        => Native.mg_set_folder_download_name_filter((nint)(delegate* unmanaged<nint, nint>)&Filter);

    [UnmanagedCallersOnly]
    private static nint Filter(nint name)
    {
        try
        {
            string value = Native.Utf8(name) ?? "";
            string filtered = LocalFileSafety.Filename(value);
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(filtered + "\0");
            fixed (byte* bytes = utf8) return Native.mg_alloc_string((nint)bytes);
        }
        catch (Exception)
        {
            return 0;
        }
    }
}

/// The last crashes, for a bug report: in the app data folder, on this PC only. Nothing is sent.
internal static class CrashLog
{
    public static void Write(string source, string? message, Exception? error)
    {
        try
        {
            string path = Path.Combine(AppPaths.Ensure(AppPaths.Support), "crash.log");
            // Keeps the file small: a new log starts when it passes 256 KB.
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:u}] {source}: {message}\r\n{error}\r\n\r\n");
        }
        catch (Exception)
        {
        }
        System.Diagnostics.Debug.WriteLine($"{source}: {message} {error}");
    }
}
