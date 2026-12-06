// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Links;
using MegaGlass.Features.Session;
using MegaGlass.Features.Settings;
using MegaGlass.Features.Sync;
using MegaGlass.Features.Transfers;
using MegaGlass.UI;

namespace MegaGlass.Model;

public sealed record Toast(string Text, string Glyph)
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed record AlertItem(string Title, string Message)
{
    public Guid Id { get; } = Guid.NewGuid();
}

/// Opens a preview window for one node of one engine.
public sealed record PreviewRequest(string EngineId, ulong Handle)
{
    /// The media files of the folder, in browser order, for the viewer's previous and next.
    public IReadOnlyList<ulong> Siblings { get; init; } = [];
}

/// The account reloads (the engine asked for it): an action stops between two steps.
public sealed class AccountReloading() : Exception(
    "The account was reloading, so the action stopped. Some items can be done already: check them, then try again.");

public enum LinkSource { Clipboard, Scheme, Drop, Paste }

public sealed record PendingLinks(LinkSorter.Result Sorted, LinkSource Source);

/// App-wide state and the node operations that views share.
public sealed partial class AppModel : ObservableObject
{
    public AppSettings Settings { get; }
    public MegaEngine Engine { get; }
    public Session Session { get; }
    public TransferCenter Transfers { get; }
    public SyncCenter Syncs { get; }
    public LinkCenter Links { get; }
    public BypassCenter Bypass { get; }
    public ClipboardWatcher Clipboard { get; } = new();

    [ObservableProperty] public partial Toast? Toast { get; set; }
    [ObservableProperty] public partial AlertItem? Alert { get; set; }
    /// A folder that the main window must show (for example after "Show in MEGA").
    [ObservableProperty] public partial ulong? RevealRequest { get; set; }
    [ObservableProperty] public partial bool ShowOpenLinks { get; set; }
    /// Set by the transfer status; the main window shows the transfers.
    [ObservableProperty] public partial bool TransfersRequested { get; set; }
    /// Set when links go to Bypass; the main window shows the Bypass section.
    [ObservableProperty] public partial bool BypassRequested { get; set; }
    /// A link session that the main window must select after it opens.
    [ObservableProperty] public partial Guid? LinkToShow { get; set; }
    /// Many links from a copy or from another app: they open after you say yes.
    [ObservableProperty] public partial PendingLinks? PendingLinks { get; set; }
    /// The preview windows that stream from the local HTTP server of each engine. The server of
    /// an engine stops with its last window: it serves decrypted data.
    public Dictionary<MegaEngine, int> StreamingEngines { get; } = [];
    /// Open preview windows for each engine ID. A folder link with one keeps its engine.
    public Dictionary<string, int> PreviewEngines { get; } = [];
    /// Opens the main window, or brings it to the front (set by the app).
    public Action? OpenMainWindow { get; set; }
    /// The main window's handle, for pickers and dialogs.
    public Func<nint>? MainWindowHandle { get; set; }
    /// Opens a preview window (set by the app).
    public Action<PreviewRequest>? OpenPreview { get; set; }

    private CancellationTokenSource? toastTimer;
    private LinkSorter.Result schemeLinks = new();
    /// The most links that wait for the 500 ms window or for your answer.
    private const int PendingLimit = 1000;
    private CancellationTokenSource? schemeTimer;
    private bool started;
    /// A sealed file was changed, and was removed at this unlock: the app says so.
    private readonly bool sealedDataRemoved;

    /// With the app lock on, the vault must be unlocked: the model reads the sealed data.
    public AppModel(AppSettings? settings = null)
    {
        var vault = Vault.Shared;
        if (vault.State == VaultState.Locked) throw new VaultException(VaultError.Locked);
        if (vault.State == VaultState.Unlocked)
        {
            sealedDataRemoved = RemoveChangedSealedData();
            FinishLockMigration();
        }
        Settings = settings ?? AppSettings.ForApp();
        PrepareEngineData(vault);
        Engine = new MegaEngine(MegaEngine.EngineKind.Account, "account", AppPaths.AccountEngine, Settings.WorkerThreads);
        Session = new Session(Engine, new CredentialSessionCredentials(Settings), localCache: AppPaths.AccountEngine);
        Transfers = new TransferCenter(Engine);
        Syncs = new SyncCenter(Engine);
        Links = new LinkCenter();
        Bypass = new BypassCenter(Settings);
        Links.IsInUse = id => PreviewEngines.GetValueOrDefault(id) > 0;
        Links.Failed = (title, message) => Alert = new AlertItem(title, message);

        Session.OnError = error => Show(error, "Session operation failed");
        Transfers.OnError = error => Show(error, "Transfer operation failed");
        Bypass.OnError = (error, title) => Show(error, title);
        Transfers.ApplyLimits(Settings);
        Bypass.OnLinks = async (found, all) =>
        {
            int keep = all || Settings.BypassKeepLargest == 0 ? LinkCenter.OpenLimit : Settings.BypassKeepLargest;
            var chosen = await LinkCenter.Largest(found, keep, Engine);
            var shown = chosen.Links.Take(LinkCenter.OpenLimit).ToList();
            // In the background: the window stays on Bypass while the links open.
            var opened = Links.Open(string.Join("\n", shown), Engine, Settings.WorkerThreads);
            Notify(BypassOpenedText(found, shown, opened.Count, chosen.BySize), Glyphs.Link);
        };
        Bypass.OnNeedsYou = host =>
        {
            // Only after every automatic service failed.
            Notify($"Bypass needs you for {host}", Glyphs.Attention);
            BypassRequested = true;
            WindowAttention.Request();
        };
        Clipboard.OnText = text => HandleIncoming(text, LinkSource.Clipboard);
        Clipboard.SetEnabled(Settings.ClipboardWatch);
        Session.OnSignedIn = () =>
        {
            Syncs.Reload();
            Transfers.LoadExisting().Forget();
        };
        Session.OnSignedOut = () =>
        {
            Syncs.Reload();
            Transfers.Reset();
            // Decoded thumbnails of the old account must not stay in memory.
            MegaGlass.UI.ImageCache.Clear();
        };
        Session.OnLoggedOut = Settings.ClearFolderViews;
        Session.OnSessionEnded = ShowMainWindow;
        Transfers.OnFinished = item =>
        {
            if (item.State == TransferState.Failed && item.ErrorMessage is { } message)
                Notify($"{item.Name}: {message}", Glyphs.Warning);
        };
        Engine.OnAccountNotice = reason =>
        {
            const string title = "Your MEGA account needs verification";
            // Each failed request can repeat the notice: one alert at a time.
            if (Alert?.Title == title) return;
            Alert = new AlertItem(title, reason ?? "MEGA suspended your account until you verify it. Follow the steps in the email from MEGA.");
            ShowMainWindow();
        };
        Engine.OnFatalError = reason =>
        {
            if (MegaFailure.FatalErrorMessage(reason) is not { } message) return;
            Alert = new AlertItem("Syncs stopped", message);
            ShowMainWindow();
        };
        Transfers.PropertyChanged += (_, _) => TrackActivity();
        Syncs.PropertyChanged += (_, _) => TrackActivity();
        Settings.OnSaveError = error => Show(error, "The settings were not saved");
    }

    /// Transfers and syncs go on when the window is closed or in the background: Windows must
    /// not slow the app down (power throttling, EcoQoS) while they run. The PC can still sleep.
    private void TrackActivity() => PowerThrottling.SetBusy(Transfers.HasActivity || Syncs.IsSyncing);

    public async Task StartOnce()
    {
        if (started) return;
        started = true;
        if (sealedDataRemoved)
        {
            Alert = new AlertItem("Saved data of MegaGlass was changed",
                "The sealed settings or the saved login on this PC could not be opened: the file was changed or damaged. "
                + "MegaGlass removed it. The settings are the defaults again, and you must log in again. If you did not "
                + "change these files, another person or app did.");
        }
        else if (Settings.SealedError is { } settingsError) Show(settingsError, "The settings could not be read");
        // Recover plaintext cache leftovers from a crash before starting any writers. Off the UI
        // thread: the folder can hold large files.
        await Task.Run(() => AppPaths.RemoveAll(AppPaths.Previews));
        // The login first: the engine ends the requests that wait when a login starts ("You do
        // not have access"), and the links of the last run ask the account engine for their file
        // or their name. Start sends the login before it waits.
        var login = Session.Start();
        Links.Restore(Engine, Settings.WorkerThreads);
        await login;
        // Without an account, the restored links open as a guest; say why the login failed.
        if (!Session.IsSignedIn && Links.Sessions.Count > 0)
        {
            Session.IsGuest = true;
            if (Session.StartupMessage is { } message) Alert = new AlertItem("You are not logged in", message);
        }
    }

    /// The toast after Bypass opens `opened` links: `shown` of the `links` it found.
    public static string BypassOpenedText(IReadOnlyList<string> links, IReadOnlyList<string> shown, int opened, bool bySize)
    {
        if (shown.Count >= links.Count) return opened == 1 ? "1 MEGA link opens in Open Links" : $"{opened} MEGA links open in Open Links";
        if (!bySize) return $"{opened} of {links.Count} MEGA links open in Open Links";
        // Links with a password have no size: they open apart from the largest.
        int locked = shown.Count(LinkParser.IsPasswordProtected);
        return $"The {opened - locked} largest of {links.Count - locked} MEGA links"
            + (locked > 0 ? $", and {locked} with a password," : "") + " open in Open Links";
    }

    public MegaEngine? EngineWithId(string id)
    {
        if (id == Engine.Id) return Engine;
        return Links.Sessions.Select(s => s.Engine).FirstOrDefault(e => e?.Id == id);
    }

    // MARK: Feedback

    public void Notify(string text, string glyph = Glyphs.Checkmark)
    {
        toastTimer?.Cancel();
        var timer = toastTimer = new CancellationTokenSource();
        Toast = new Toast(text, glyph);
        _ = Task.Delay(TimeSpan.FromSeconds(2.4), timer.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) MainThread.Post(() => { if (toastTimer == timer) Toast = null; });
        }, TaskScheduler.Default);
    }

    public void Show(Exception error, string title = "The action failed") => Alert = new AlertItem(title, error.Message);

    /// Requests, toasts and alerts show in the main window: it opens when it is closed.
    public void ShowMainWindow() => OpenMainWindow?.Invoke();

    private async Task<bool> Perform(string title, Func<Func<Task>, Task> work)
    {
        var generation = Session.Generation;
        // After a logout or another login, the action stops with no message.
        Task Validate()
        {
            if (generation != Session.Generation || Session.IsSigningOut || Session.Phase == SessionPhase.SignedOut)
                throw new OperationCanceledException();
            if (!Session.IsSignedIn) throw new AccountReloading();
            return Task.CompletedTask;
        }
        try
        {
            await Validate();
            await work(Validate);
            await Validate();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception error)
        {
            Show(error, title);
            return false;
        }
    }

    /// The engine sends a maximum of 10 000 commands in one message, and a move to the Rubbish
    /// Bin is two commands.
    private const int RequestBatch = 256;

    /// Starts one request for each item, up to RequestBatch at a time, and waits for them. The
    /// engine puts the requests that wait into one message to the server: one request at a time
    /// is a server round trip for each item. The first error stops the next batches; the
    /// requests already sent can still finish. `check` runs right before each batch goes.
    private static async Task SendAll<T>(IReadOnlyList<T> items, Func<Task> validate, Func<T, Task<RequestResult>> start,
                                         Func<IReadOnlyList<T>, Task>? check = null)
    {
        for (int first = 0; first < items.Count; first += RequestBatch)
        {
            await validate();
            var batch = items.Skip(first).Take(RequestBatch).ToList();
            if (check is not null) await check(batch);
            await Task.WhenAll(batch.Select(start).ToList());
        }
    }

    public void Shutdown()
    {
        Clipboard.SetEnabled(false);
        Bypass.Shutdown();
        Transfers.Shutdown();
        Syncs.Shutdown();
        Engine.Shutdown();
        foreach (var link in Links.Sessions.ToList()) link.Close();
        // Preview files are cleaned at the next cold start, after all old writers exit.
    }

    // MARK: Links

    public IReadOnlyList<LinkSession> OpenLinks(string text)
    {
        var opened = Links.Open(text, Engine, Settings.WorkerThreads);
        if (opened.Count == 0)
            Alert = new AlertItem("No MEGA link found", "Paste one or more file or folder links, one for each line.");
        LinkToShow = opened.FirstOrDefault()?.Id;
        return opened;
    }

    /// Entry point for links from outside: MEGA links open, protector links go to Bypass.
    /// `forceBypass` sends every non-MEGA web link to Bypass (explicit requests).
    public void HandleIncoming(string text, LinkSource source, bool forceBypass = false)
        => HandleIncoming(LinkSorter.Sort(text, Settings.ProtectorHosts.ToHashSet(), forceBypass), source);

    /// `confirmed`: you said yes to many links from a copy or from another app.
    public void HandleIncoming(LinkSorter.Result sorted, LinkSource source, bool confirmed = false)
    {
        if (sorted.IsEmpty)
        {
            if (source != LinkSource.Clipboard)
            {
                Alert = new AlertItem("No MEGA link found", "There are no MEGA links or link-protector links in the text.");
                if (source == LinkSource.Scheme) ShowMainWindow();
            }
            return;
        }
        // Links that are open already do not count: the same text again opens the next ones.
        var open = Links.Sessions.Select(s => LinkParser.Identity(s.Link)).ToHashSet();
        var fresh = sorted with { Mega = sorted.Mega.Where(l => !open.Contains(LinkParser.Identity(l))).ToList() };
        if (!confirmed && source is LinkSource.Clipboard or LinkSource.Scheme && fresh.Mega.Count > LinkCenter.AskAbove)
        {
            // A question that does not show yet takes these links too: one question for all.
            if (PendingLinks is { } waiting)
            {
                var all = new LinkSorter.Result();
                all.Add(waiting.Sorted);
                if (all.Mega.Count + all.Protected.Count < PendingLimit) all.Add(fresh);
                fresh = all;
            }
            PendingLinks = new PendingLinks(fresh, source);
            ShowMainWindow();
            return;
        }
        var mega = fresh.Mega.Take(LinkCenter.OpenLimit).ToList();
        if (sorted.Mega.FirstOrDefault() is { } first)
        {
            Guid? show = mega.Count == 0
                ? Links.Sessions.FirstOrDefault(s => LinkParser.Identity(s.Link) == LinkParser.Identity(first))?.Id
                : Links.Open(string.Join("\n", mega), Engine, Settings.WorkerThreads).FirstOrDefault()?.Id;
            // With no account, the links show in guest mode, not behind the login screen. Before
            // LinkToShow: the sidebar takes the request and clears it as soon as it is set.
            if (Session.Phase == SessionPhase.SignedOut && show is not null) Session.IsGuest = true;
            LinkToShow = show;
        }
        if (mega.Count < fresh.Mega.Count && !confirmed)
        {
            Alert = new AlertItem($"{mega.Count} of {fresh.Mega.Count} new MEGA links open",
                                  $"One action opens up to {LinkCenter.OpenLimit} links. To open the others, paste them in Open Links.");
        }
        if (sorted.Protected.Count > 0)
        {
            Bypass.Enqueue(sorted.Protected);
            if (sorted.Mega.Count == 0) BypassRequested = true;
        }
        var parts = new List<string>();
        if (mega.Count > 0) parts.Add(mega.Count == 1 ? "1 MEGA link" : $"{mega.Count} MEGA links");
        else if (sorted.Mega.Count > 0) parts.Add(sorted.Mega.Count == 1 ? "The MEGA link is open already" : "The MEGA links are open already");
        if (sorted.Protected.Count > 0) parts.Add(sorted.Protected.Count == 1 ? "1 link to bypass" : $"{sorted.Protected.Count} links to bypass");
        Notify(string.Join(", ", parts), source == LinkSource.Clipboard ? Glyphs.Clipboard : Glyphs.Link);
        if (source != LinkSource.Paste) ShowMainWindow();
    }

    /// Links from another app (mega:// links, the browser router). A web page sends each
    /// mega:// link as its own launch: the links of launches less than half a second apart count
    /// together, for the question and the limit.
    public void ReceiveFromOtherApp(LinkSorter.Result sorted)
    {
        // A page can send links without end: the links above the limit do not count.
        if (schemeLinks.Mega.Count + schemeLinks.Protected.Count < PendingLimit) schemeLinks.Add(sorted);
        schemeTimer?.Cancel();
        var timer = schemeTimer = new CancellationTokenSource();
        _ = Task.Delay(500, timer.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            MainThread.Post(() =>
            {
                if (schemeTimer != timer) return;
                var links = schemeLinks;
                schemeLinks = new LinkSorter.Result();
                schemeTimer = null;
                HandleIncoming(links, LinkSource.Scheme);
            });
        }, TaskScheduler.Default);
    }

    /// The command reads the clipboard itself.
    public async Task OpenLinksFromClipboard()
    {
        if (await Pasteboard.ReadText() is { Length: > 0 } text) HandleIncoming(text, LinkSource.Paste);
        else Alert = new AlertItem("No text in the clipboard",
                                   $"The clipboard has no text, or more than {Pasteboard.MaxPasteLength / 1_000_000} million characters of it. "
                                   + "You can paste the links in Open Links.");
    }

    // MARK: Transfers

    public async Task Download(IReadOnlyList<ulong> handles, MegaEngine source)
    {
        if (handles.Count == 0 || await DownloadFolder() is not { } folder) return;
        var generation = Session.Generation;
        bool account = source == Engine;
        handles = await WithoutNested(handles, source);
        var nodes = await EngineQueue.Run(() => handles
            .Select(h => account ? source.NodeNow(h) : source.AuthorizedNodeNow(h))
            .OfType<NodeRef>().ToList());
        try
        {
            if (account)
            {
                if (generation != Session.Generation || Session.IsSigningOut || Session.Phase == SessionPhase.SignedOut) return;
                if (!Session.IsSignedIn) { Show(new AccountReloading(), "The download did not start"); return; }
            }
            if (nodes.Count == 0)
            {
                Show(MegaFailure.Missing("The items are no longer available. Refresh and try again."), "The download did not start");
                return;
            }
            var names = new List<string>();
            foreach (var node in nodes)
            {
                string name = node.Snapshot().Name;
                names.Add(name);
                Engine.StartDownload(node, folder, LocalFileSafety.Filename(name));
            }
            Notify(nodes.Count == 1 ? $"Downloading {names[0]}" : $"Downloading {nodes.Count} items", Glyphs.Download);
        }
        catch (Exception error)
        {
            Show(error, "The download did not start");
        }
        finally
        {
            foreach (var node in nodes) node.Dispose();
        }
    }

    /// Downloads a public file node (from a file link).
    public async Task Download(NodeRef node)
    {
        if (await DownloadFolder() is not { } folder) return;
        try
        {
            string name = node.Snapshot().Name;
            Engine.StartDownload(node, folder, LocalFileSafety.Filename(name));
            Notify($"Downloading {name}", Glyphs.Download);
        }
        catch (Exception error)
        {
            Show(error, "The download did not start");
        }
    }

    private async Task<string?> DownloadFolder()
    {
        string folder;
        if (Settings.AskWhereToDownload)
        {
            if (await Pickers.PickFolder(MainWindowHandle?.Invoke() ?? 0, "Download here") is not { } selected) return null;
            folder = selected;
        }
        else
        {
            folder = Settings.DownloadFolder;
        }
        try
        {
            await Task.Run(() => LocalFileSafety.ValidateDownloadDirectory(folder));
            return folder;
        }
        catch (Exception error)
        {
            Show(error, "The download folder is unavailable");
            return null;
        }
    }

    public async Task Upload(IReadOnlyList<string> paths, ulong folder)
    {
        if (paths.Count == 0) return;
        if (!paths.All(Path.IsPathFullyQualified))
        {
            Alert = new AlertItem("Choose local files to upload", "Only files and folders on this PC can be uploaded.");
            return;
        }
        try
        {
            // The engine reads each file (its fingerprint) before the upload starts: slow disks
            // and cloud placeholders (OneDrive) must not block the UI thread.
            await EngineQueue.Run(() => { foreach (var path in paths) Engine.StartUploadNow(path, folder); });
            Notify(paths.Count == 1 ? $"Uploading {Path.GetFileName(paths[0].TrimEnd('\\'))}" : $"Uploading {paths.Count} items",
                   Glyphs.Upload);
        }
        catch (Exception error)
        {
            Show(error, "The upload did not start");
        }
    }

    public async Task ChooseAndUpload(ulong folder, bool folders)
    {
        nint window = MainWindowHandle?.Invoke() ?? 0;
        IReadOnlyList<string> paths = folders
            ? (await Pickers.PickFolder(window, "Upload") is { } picked ? [picked] : [])
            : await Pickers.PickFiles(window);
        await Upload(paths, folder);
    }

    // MARK: Node operations

    public async Task CreateFolder(string name, ulong folder, MegaEngine source)
        => await Perform("The folder was not created", async validate =>
        {
            await validate();
            await source.CreateFolder(name, folder);
        });

    public async Task Rename(ulong handle, string name, MegaEngine source)
        => await Perform("The item was not renamed", async validate =>
        {
            await validate();
            await source.Rename(handle, name);
        });

    public async Task MoveToRubbish(IReadOnlyList<ulong> handles)
    {
        if (await Engine.RubbishHandle() is not { } rubbish)
        {
            Show(MegaFailure.Missing("The Rubbish Bin is not available. Refresh and try again."), "The item was not moved");
            return;
        }
        handles = await WithoutNested(handles, Engine);
        if (!await Move(handles, rubbish, quiet: true)) return;
        Notify(handles.Count == 1 ? "Moved to Rubbish Bin" : $"Moved {handles.Count} items to Rubbish Bin", Glyphs.Delete);
    }

    /// `fromRubbish`: the items come from a Rubbish Bin listing, which can be old.
    public async Task DeletePermanently(IReadOnlyList<ulong> handles, MegaEngine source, bool fromRubbish = false)
        => await Perform("The item was not deleted", async validate =>
        {
            if (fromRubbish) await RequireInRubbish(handles, source);
            // Again, right before each batch goes: another device can restore an item while the
            // items before it are deleted.
            await SendAll(await WithoutNested(handles, source), validate, handle => source.Remove(handle),
                          batch => fromRubbish ? RequireInRubbish(batch, source) : Task.CompletedTask);
        });

    /// Moves items from the Rubbish Bin back to where they were.
    public async Task Restore(IReadOnlyList<NodeItem> items)
    {
        bool succeeded = await Perform("The item was not restored", async validate =>
        {
            var ids = items.Select(i => i.Id).ToList();
            await RequireInRubbish(ids, Engine);
            var top = (await WithoutNested(ids, Engine)).ToHashSet();
            foreach (var item in items.Where(i => top.Contains(i.Id)))
            {
                ulong previous = item.RestoreHandle;
                ulong? target = await EngineQueue.Run<ulong?>(() =>
                {
                    using var node = Engine.NodeNow(previous);
                    if (node is not null && !Engine.IsInRubbishNow(previous)) return previous;
                    ulong root = Engine.RootHandleNow;
                    return root == Native.InvalidHandle ? null : root;
                });
                if (target is not { } destination) throw new MegaFailure(MegaError.NoEnt, "The destination is unavailable.");
                await validate();
                await Engine.Move(item.Id, destination);
            }
        });
        if (succeeded) Notify("Restored", Glyphs.Restore);
    }

    /// Another device can restore an item first. Then a permanent delete or a restore must not
    /// act on the live item.
    private static async Task RequireInRubbish(IReadOnlyList<ulong> handles, MegaEngine source)
    {
        bool all = await EngineQueue.Run<bool>(() => handles.All(source.IsInRubbishNow));
        if (!all) throw new MegaFailure(MegaError.Args, "An item is no longer in the Rubbish Bin. Refresh and try again.");
    }

    /// The handles that have no ancestor in `handles`. A folder and an item in it can be selected
    /// together (in search, Favourites, Links and shares): the action then goes to the folder only.
    /// `parents`: the parent handles of a handle, up to its root.
    public static List<ulong> WithoutNested(IReadOnlyList<ulong> handles, Func<ulong, IEnumerable<ulong>> parents)
    {
        var chosen = handles.ToHashSet();
        return handles.Where(handle => !parents(handle).Any(chosen.Contains)).ToList();
    }

    private static async Task<IReadOnlyList<ulong>> WithoutNested(IReadOnlyList<ulong> handles, MegaEngine source)
    {
        if (handles.Count < 2) return handles;
        return await EngineQueue.Run(() => WithoutNested(handles, handle => source.AncestorsNow(handle).Skip(1).Select(a => a.Id)));
    }

    public async Task<bool> Move(IReadOnlyList<ulong> handles, ulong folder, bool quiet = false)
    {
        bool succeeded = await Perform("The item was not moved", async validate =>
        {
            await SendAll(handles.Where(h => h != folder).ToList(), validate, handle => Engine.Move(handle, folder));
        });
        if (succeeded && !quiet) Notify("Moved", Glyphs.Folder);
        return succeeded;
    }

    /// Copies inside the account, or imports from an open folder link.
    public async Task Copy(IReadOnlyList<ulong> handles, MegaEngine source, ulong folder)
    {
        bool account = source == Engine;
        handles = await WithoutNested(handles, source);
        bool succeeded = await Perform(account ? "The item was not copied" : "The item was not imported", async validate =>
        {
            var nodes = await EngineQueue.Run(() => handles
                .Select(h => account ? source.NodeNow(h) : source.AuthorizedNodeNow(h))
                .ToList());
            try
            {
                if (nodes.Any(n => n is null))
                {
                    throw account ? MegaFailure.Missing()
                                  : new MegaFailure(MegaError.Access, "This link no longer allows importing the item.");
                }
                await SendAll(nodes.OfType<NodeRef>().ToList(), validate, node => Engine.Copy(node, folder));
            }
            finally
            {
                foreach (var node in nodes) node?.Dispose();
            }
        });
        if (succeeded) Notify(account ? "Copied" : "Imported to your Cloud Drive", Glyphs.Copy);
    }

    public async Task ImportPublicNode(NodeRef node, ulong folder)
        => await Perform("The file was not imported", async validate =>
        {
            await validate();
            await Engine.Copy(node, folder);
            Notify("Imported to your Cloud Drive", Glyphs.Download);
        });

    /// Makes public links and puts them on the clipboard, one for each line.
    public async Task CopyLinks(IReadOnlyList<ulong> handles, DateTimeOffset? expires = null)
    {
        var result = new List<string>();
        bool succeeded = await Perform("The link was not created", async validate =>
        {
            foreach (var handle in handles)
            {
                await validate();
                // Keep the expiry of an existing link: an export without a date makes it permanent.
                // A date that is already past is not kept: the copied link would not work.
                long current = await EngineQueue.Run<long>(() => Engine.LinkExpiryNow(handle));
                bool keep = current > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var request = await Engine.Export(handle, expires ?? (keep ? DateTimeOffset.FromUnixTimeSeconds(current) : (DateTimeOffset?)null));
                if (request.Link is not { } link)
                {
                    string name = (await Engine.Item(handle))?.Name ?? "the item";
                    throw new MegaFailure(MegaError.NoEnt, $"MEGA did not return a link for “{name}”.");
                }
                result.Add(link);
            }
        });
        if (!succeeded || result.Count == 0) return;
        // The copy fails when another app holds the clipboard: then "Link copied" would be false.
        if (!Pasteboard.Copy(string.Join("\r\n", result)))
        {
            Notify("The clipboard is not available. Try again.", Glyphs.Warning);
            return;
        }
        Notify(result.Count == 1 ? "Link copied" : $"{result.Count} links copied", Glyphs.Link);
    }


    public async Task RemoveLinks(IReadOnlyList<ulong> handles)
    {
        bool succeeded = await Perform("The link was not removed", async validate =>
        {
            await SendAll(handles, validate, handle => Engine.DisableExport(handle));
        });
        if (succeeded) Notify("Link removed", Glyphs.Link);
    }


    public async Task SetLabel(IReadOnlyList<ulong> handles, NodeLabel label)
        => await Perform("The label was not changed", async validate =>
        {
            await SendAll(handles, validate, handle => Engine.SetLabel(handle, label));
        });

    public async Task SetFavourite(IReadOnlyList<ulong> handles, bool favourite)
        => await Perform("The favourite was not changed", async validate =>
        {
            await SendAll(handles, validate, handle => Engine.SetFavourite(handle, favourite));
        });

    public async Task EmptyRubbishBin()
    {
        await Perform("The Rubbish Bin was not emptied", async validate =>
        {
            await validate();
            await Engine.CleanRubbishBin();
            Notify("Rubbish Bin emptied", Glyphs.Delete);
        });
        await Session.RefreshAccount();
    }
}
