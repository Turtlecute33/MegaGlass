// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Features.Preview;
using MegaGlass.Features.Security;
using MegaGlass.Features.Settings;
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
    private AutoLock? autoLock;
    private bool quitting;
    /// The model and the main window exist: with the app lock on, after the password is correct.
    private bool started;
    private UnlockWindow? unlockWindow;
    /// The stop of the engines, started one time: by a quit, a lock or the end of the session.
    private Task? engineStop;
    /// Locked: removes the clear files one more time, a moment after the start.
    private DispatcherQueueTimer? cleanupTimer;
    /// Locked: the start fields of the settings (the browsers, the count of wrong passwords).
    private AppSettings? startSettings;
    /// Links from other apps that came while the app was locked.
    private readonly List<Uri> waiting = [];
    private const int WaitingLimit = 1000;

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
        // Before anything else: the log file of older versions and the crash dumps and reports
        // that Windows kept of MegaGlass.
        AppPaths.RemoveDiagnostics();
        // The files and folders inside a folder download get clean names, as single downloads do.
        FolderDownloadNames.Register();
        var current = AppInstance.GetCurrent();
        var urls = UrlsOf(current.GetActivatedEventArgs());
        current.Activated += (_, e) => MainThread.Post(() => Receive(UrlsOf(e), fromOtherLaunch: true));
        if (Vault.Shared.State == VaultState.Locked)
        {
            // With the app lock on, nothing of the account exists before the password is correct:
            // the engine opens its databases as soon as it is made. Also at a start with no window.
            // The removal of clear text needs no key: it does not wait for the unlock.
            AppPaths.RemoveClearData();
            // A write of the clear list of open links that did not end (the links have their keys).
            AppPaths.RemoveAll(LinkCenter.SavedFile.Plain + ".tmp");
            ShowUnlockWindow();
            Receive(urls, fromOtherLaunch: false);
            // One more time, a moment later: a part of the last copy that ends late (a web view
            // process) can still have a file open.
            var again = cleanupTimer = MainThread.Queue.CreateTimer();
            again.Interval = TimeSpan.FromSeconds(4);
            again.IsRepeating = false;
            again.Tick += (_, _) =>
            {
                if (!started && !quitting && Vault.Shared.State == VaultState.Locked) AppPaths.RemoveClearData();
            };
            again.Start();
            return;
        }
        Start(urls, background: Environment.GetCommandLineArgs().Contains(BackgroundArgument));
    }

    /// Makes the model, the main window and the notification icon, and starts the session.
    private void Start(List<Uri> urls, bool background)
    {
        Model = new AppModel();
        started = true;
        // "Start MegaGlass when I sign in" follows the app when its folder moved.
        try { Features.Settings.StartupRegistration.ForThisApp()?.Synchronize(Model.Settings); }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        Model.OpenMainWindow = ShowMainWindow;
        Model.MainWindowHandle = () => MainWindow?.Handle ?? 0;
        Model.OpenPreview = request => PreviewWindow.Open(Model, request);

        MainWindow = new MainWindow(Model);
        WindowAttention.MainWindow = MainWindow.Handle;
        bool locks = Vault.Shared.State == VaultState.Unlocked;
        // A lock that does not end in time ends the process; the clear files go first.
        Relaunch.BeforeEnd = RemoveClearFiles;
        // Also without the app lock: it removes the decrypted files when Windows ends the session.
        autoLock = new AutoLock(Model.Settings, locks, LockNow, LockAtOnce, OnSessionEnd);
        tray = new TrayIcon(Model, ShowMainWindow, () => Quit().Forget(), locks ? () => LockNow() : null);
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
        if (!(background && Model.Settings.ShowTrayIcon)) MainWindow.Activate();
        Receive(urls, fromOtherLaunch: false);
        Model.StartOnce().Forget();
    }

    private void ShowUnlockWindow()
    {
        var settings = startSettings = AppSettings.ForApp();
        var window = unlockWindow = new UnlockWindow(new AppLock(Vault.Shared, settings));
        window.Unlocked += OnUnlocked;
        window.EraseConfirmed += () => EraseLocalData(settings);
        // Nothing else runs yet: no window, no app.
        window.Closed += (_, _) =>
        {
            if (started || quitting) return;
            quitting = true;
            // The second removal of clear text did not run yet: it runs now, not never.
            if (cleanupTimer is { IsRunning: true } timer)
            {
                timer.Stop();
                AppPaths.RemoveClearData();
            }
            Exit();
        };
        window.Activate();
    }

    private void OnUnlocked()
    {
        var urls = waiting.ToList();
        waiting.Clear();
        Start(urls, background: false);
        var window = unlockWindow;
        unlockWindow = null;
        window?.Close();
    }

    /// For a forgotten app password: the data of MegaGlass on this PC goes, and the app starts
    /// again with no app lock.
    private void EraseLocalData(AppSettings settings)
    {
        if (started) return;
        try
        {
            AppModel.EraseLocalData(settings);
        }
        catch (CredentialStore.Failure error)
        {
            // The data is gone, but the lock stays on: say how to remove it, and stay here.
            unlockWindow?.ShowEraseFailure("The app lock was not removed: the Credential Manager did not remove the sign that it is on. "
                                           + $"In Credential Manager > Windows Credentials, remove the item “{VaultMarker.Service}/{VaultMarker.Account}”, "
                                           + $"then erase again. {error.Message}");
            return;
        }
        Restart();
    }

    /// The URLs of a launch or of a link from another app.
    private static List<Uri> UrlsOf(AppActivationArguments activation)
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
        return urls;
    }

    /// Links from other apps and the browser router: mega:// links (like magnet links for a
    /// torrent app), and http(s) links when MegaGlass is the default browser: MEGA and protector
    /// links stay here, every other link goes on to the real browser.
    private void Receive(List<Uri> urls, bool fromOtherLaunch)
    {
        if (!started)
        {
            ReceiveLocked(urls, fromOtherLaunch);
            return;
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
        if (forward.Count > 0)
        {
            BrowserRouter.Forward(forward, Model.Settings, () => MainThread.Post(() =>
            {
                Model.Alert = new AlertItem("The link did not open",
                    "MegaGlass could not start your web browser for a link that is not for MegaGlass. "
                    + "Choose the browser for other links in the settings, or choose another default browser in Windows.");
                ShowMainWindow();
            }));
        }
    }

    /// Locked: your list of protector hosts is sealed, so the default list decides. Links for
    /// MegaGlass wait for the password; all other links go on to the real browser now.
    private void ReceiveLocked(List<Uri> urls, bool fromOtherLaunch)
    {
        var hosts = LinkSorter.DefaultProtectorHosts.ToHashSet();
        var forward = new List<Uri>();
        foreach (var url in urls)
        {
            string scheme = url.Scheme.ToLowerInvariant();
            bool forApp = scheme == "mega" || ((scheme == "http" || scheme == "https") && !LinkSorter.Incoming(url, hosts).IsEmpty);
            // A page can send links without end while the app waits for the password.
            if (forApp) { if (waiting.Count < WaitingLimit) waiting.Add(url); }
            else forward.Add(url);
        }
        if (forward.Count > 0 && startSettings is not null) BrowserRouter.Forward(forward, startSettings);
        if (fromOtherLaunch && (urls.Count == 0 || forward.Count < urls.Count)) unlockWindow?.BringToFront();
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

    /// Locks the app now: it starts again, locked. False when the lock must wait: a change of
    /// the password or of the lock runs, and a lock in the middle of it would leave its work
    /// half done.
    public bool LockNow()
    {
        if (!started || Vault.Shared.State != VaultState.Unlocked) return true;
        if (Model.IsLockBusy) return false;
        Restart();
        return true;
    }

    /// The PC goes to sleep or hibernates: locks on this thread and does not return. There is no
    /// time for the usual quit, and a hibernation writes the memory to the disk. The new copy
    /// starts locked; the engines get a moment to write their state.
    private void LockAtOnce()
    {
        if (!started || Vault.Shared.State != VaultState.Unlocked) return;
        Relaunch.Start();
        EndNow(TimeSpan.FromMilliseconds(1200));
    }

    /// Windows ends the session (sign-out, restart, shutdown) and then ends the app with no quit:
    /// the decrypted files of this run must not stay on the disk of a PC that is off.
    private void OnSessionEnd()
    {
        if (!started) return;
        EndNow(TimeSpan.FromSeconds(3));
    }

    /// Stops the engines (they get `engineTime`), removes the clear files and ends the process,
    /// all on this thread.
    private void EndNow(TimeSpan engineTime)
    {
        quitting = true;
        try
        {
            tray?.Dispose();
            // The windows let their files go.
            PreviewWindow.CloseAll();
        }
        catch (Exception) { }
        try
        {
            StopEngines().Wait(engineTime);
        }
        catch (Exception) { }
        // Removes the clear files, then ends the process.
        Relaunch.End();
    }

    private Task StopEngines()
    {
        if (engineStop is not null) return engineStop;
        // The open folder links keep their caches for the next start (a Close would delete them).
        var links = Model.Links.Shutdown();
        Model.Shutdown();
        return engineStop = Task.WhenAll(Model.Engine.Destroy(), links);
    }

    /// With the app lock on, no clear text stays after a quit or a lock: the preview files, the
    /// streamed media, and (at the end of the run that turned the lock on) the clear databases
    /// and thumbnails. Without the app lock, the preview files and the streamed media go too:
    /// they are decrypted content, and the next run does not need them. A file that a writer
    /// still has open goes at the next start. Only file work: for any thread.
    private static void RemoveClearFiles()
    {
        if (Vault.Shared.State == VaultState.Unlocked) AppPaths.RemoveClearData();
        else AppPaths.RemoveClearCaches();
    }

    /// Starts MegaGlass again and quits with no question. This is how the app locks: the keys,
    /// the file names and the images leave the memory with the process, also inside the engine.
    public void Restart()
    {
        if (Relaunch.IsRunning) return;
        Relaunch.Start();
        if (started)
        {
            Quit().Forget();
            return;
        }
        // Locked: no engine runs, so there is nothing to save.
        quitting = true;
        unlockWindow?.Close();
        Exit();
    }

    /// Quits after a question when transfers or syncs run: they stop when MegaGlass quits. A lock
    /// asks nothing: they continue after the unlock.
    public async Task Quit()
    {
        if (quitting || MainWindow is null) return;
        if (!Relaunch.IsRunning && (Model.Transfers.HasActivity || Model.Syncs.IsSyncing))
        {
            ShowMainWindow();
            bool quit = await MainWindow.Confirm("Quit with active transfers or syncs?",
                "Transfers and syncs stop when MegaGlass quits. Files already transferred are kept.", "Quit", "Keep running");
            if (!quit) return;
        }
        quitting = true;
        try
        {
            autoLock?.Dispose();
            tray?.Dispose();
            PreviewWindow.CloseAll();
            var engines = StopEngines();
            MainWindow.CloseForQuit();
            // The engines write their state and stop their threads; they get a few seconds.
            await Task.WhenAny(engines, Task.Delay(TimeSpan.FromSeconds(5)));
            RemoveClearFiles();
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
/// Errors go to the debugger only. The app writes no log file: an error text can hold file
/// names, paths and links, and a log tells when the app ran.
internal static class CrashLog
{
    public static void Write(string source, string? message, Exception? error)
        => System.Diagnostics.Debug.WriteLine($"{source}: {message} {error}");
}
