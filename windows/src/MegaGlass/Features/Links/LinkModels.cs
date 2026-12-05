// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;

namespace MegaGlass.Features.Links;

public enum LinkKind { File, Folder }

public enum LinkState
{
    /// Not opened yet. A folder link opens (and starts its engine) when you select it.
    Idle,
    Opening,
    NeedsPassword,
    Ready,
    /// The reason is in FailureMessage.
    Failed,
}

/// One open MEGA link. Folder links get their own engine instance, so many links can be open
/// at the same time, next to the account. A file link needs no engine: the account engine reads
/// it with one small request. All members are for the UI thread.
public sealed partial class LinkSession : ObservableObject
{
    /// Stays the same after a restart: the engine folder and preview windows use it.
    public Guid Id { get; }
    public string Link { get; }
    [ObservableProperty] public partial LinkKind Kind { get; private set; }
    [ObservableProperty] public partial LinkState State { get; private set; }
    [ObservableProperty] public partial string? FailureMessage { get; private set; }
    [ObservableProperty] public partial string Title { get; private set; }
    /// The size of the file, or of the folder with all its subfolders.
    [ObservableProperty] public partial long? TotalSize { get; private set; }
    /// The last password did not decrypt the link.
    [ObservableProperty] public partial bool PasswordRejected { get; private set; }
    /// For folder links.
    [ObservableProperty] public partial MegaEngine? Engine { get; private set; }
    [ObservableProperty] public partial BrowserModel? Browser { get; private set; }
    /// For file links.
    [ObservableProperty] public partial NodeItem? FileItem { get; private set; }
    /// The node of a file link, for the account engine. It is not freed when the link closes: a
    /// download or a preview window can still use it, and the finalizer frees it.
    public NodeRef? FileNode { get; private set; }
    /// The decrypted thumbnail and preview of a file link, apart from the account's.
    public ThumbnailStore? FileThumbnails { get; private set; }
    /// Called before a folder link starts its engine (LinkCenter limits the engines).
    public Action<LinkSession>? WillStartEngine { get; set; }

    private bool closed;
    /// Cancels the opening work. `Suspend` can cancel it, and new work can start before it ends.
    private CancellationTokenSource? opening;
    private CancellationTokenSource? peek;
    /// The logout of an engine that `Suspend` stopped: a new engine waits for it.
    private Task? suspending;
    private string resolvedLink;

    public LinkSession(string link, LinkKind kind, Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Link = link;
        Kind = kind;
        resolvedLink = link;
        Title = kind == LinkKind.Folder ? "Folder link" : "File link";
    }

    /// The ID of the link's engine, thumbnails and preview windows ("link-<id>"). A file link has
    /// no engine with this ID: its previews come from the account engine and FileNode.
    public string EngineId => "link-" + Id;

    public bool IsClosed => closed;

    /// The engine folder of a folder link (not created here).
    internal string EngineFolder => Path.Combine(AppPaths.Caches, "links", Id.ToString());

    /// The decrypted thumbnails and previews of the link (not created here).
    internal string ThumbnailFolder => Path.Combine(AppPaths.Caches, "thumbnails", EngineId);

    /// A file link opens at once: one small request to the account engine. A folder link gets
    /// only its name and size; its engine starts when you select it.
    public void Prepare(MegaEngine account, int workerThreads)
    {
        if (Kind != LinkKind.Folder || LinkParser.IsPasswordProtected(resolvedLink))
        {
            BeginOpen(account, workerThreads);
            return;
        }
        if (closed || State != LinkState.Idle || peek is not null) return;
        var cancel = peek = new CancellationTokenSource();
        Peek(account, resolvedLink, cancel).Forget();
    }

    private async Task Peek(MegaEngine account, string link, CancellationTokenSource cancel)
    {
        try
        {
            RequestResult request;
            try { request = await account.FolderLinkInfo(link); }
            catch (Exception) { return; }
            if (closed || cancel.IsCancellationRequested || State != LinkState.Idle) return;
            if (request.Text is { Length: > 0 } name) Title = LocalFileSafety.DisplayName(name);
            TotalSize = (request.Payload as FolderInfo)?.CurrentSize;
        }
        finally
        {
            if (peek == cancel) peek = null;
        }
    }

    public void BeginOpen(MegaEngine account, int workerThreads)
    {
        if (closed || opening is not null) return;
        Run(token => Open(account, workerThreads, token)).Forget();
    }

    /// Runs the opening work, which `Suspend` and `Close` can cancel.
    private Task Run(Func<CancellationToken, Task> work)
    {
        var cancel = new CancellationTokenSource();
        opening = cancel;
        return Body();

        async Task Body()
        {
            try { await work(cancel.Token); }
            finally { if (opening == cancel) opening = null; }
        }
    }

    public async Task Open(MegaEngine account, int workerThreads, CancellationToken cancellation = default)
    {
        if (closed || cancellation.IsCancellationRequested) return;
        bool Stopped() => closed || cancellation.IsCancellationRequested;
        State = LinkState.Opening;
        if (LinkParser.IsPasswordProtected(resolvedLink))
        {
            State = LinkState.NeedsPassword;
            return;
        }
        try
        {
            switch (Kind)
            {
                case LinkKind.File:
                {
                    var request = await account.PublicNode(resolvedLink);
                    var node = request.Payload as NodeRef;
                    if (Stopped())
                    {
                        node?.Dispose();
                        return;
                    }
                    if (node is null) throw new MegaFailure(MegaError.NoEnt, "The link is not valid.");
                    var item = node.Snapshot();
                    FileNode = node;
                    FileThumbnails ??= new ThumbnailStore(account, AppPaths.Thumbnails(EngineId));
                    FileItem = item;
                    TotalSize = item.Size;
                    Title = item.Name;
                    break;
                }
                case LinkKind.Folder:
                {
                    if (Engine is { } old)
                    {
                        // A failed attempt: its engine closes before a new one uses the same folder.
                        Engine = null;
                        await StopEngine(old, previous: null);
                        if (Stopped()) return;
                    }
                    // The logout of a stopped engine of this link ends before a new one uses its folder.
                    if (suspending is { } stopping)
                    {
                        await stopping;
                        if (Stopped()) return;
                    }
                    WillStartEngine?.Invoke(this);
                    var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, EngineId, AppPaths.LinkEngine(Id.ToString()),
                                                Math.Min(workerThreads, 2));
                    Engine = engine;
                    await engine.LoginToFolder(resolvedLink);
                    if (Stopped()) return;
                    await engine.FetchNodes();
                    if (Stopped()) return;
                    if (await engine.RootHandle() is not { } root) throw new MegaFailure(MegaError.NoEnt, "The folder is not available.");
                    if (await engine.Item(root) is { } rootItem) Title = rootItem.Name;
                    // The size of the tree takes the engine lock: not on the UI thread.
                    TotalSize = await EngineQueue.Run(() => engine.TreeSizeNow(root));
                    if (Stopped()) return;
                    // Open links show the largest items first.
                    Browser = new BrowserModel(engine, new Location.Folder(root), views: null, rootTitle: Title,
                                               sortKey: SortKey.Size, ascending: false);
                    break;
                }
            }
            FailureMessage = null;
            State = LinkState.Ready;
        }
        catch (Exception error)
        {
            if (Stopped()) return;
            // The engine of a folder link that did not open stops: it must not count as a
            // running engine, or keep its connections. A new attempt starts a new one.
            if (Engine is { } failed)
            {
                Engine = null;
                suspending = StopEngine(failed, suspending);
            }
            FailureMessage = error is MegaFailure { Code: MegaError.Incomplete }
                ? "The link has no decryption key. Open the link again with its key (the part after #)."
                : error.Message;
            State = LinkState.Failed;
        }
    }

    public async Task Unlock(string password, MegaEngine account, int workerThreads)
    {
        if (closed || opening is not null) return;
        await Run(token => UnlockLink(password, account, workerThreads, token));
    }

    private async Task UnlockLink(string password, MegaEngine account, int workerThreads, CancellationToken cancellation)
    {
        if (closed) return;
        try
        {
            // The SDK decrypts the link on this PC: a key error is a wrong password.
            var request = await account.DecryptLink(resolvedLink, password);
            if (closed || cancellation.IsCancellationRequested) return;
            if (request.Text is not { Length: > 0 } plain) throw new MegaFailure(MegaError.Key, "The password is not correct.");
            resolvedLink = plain;
            PasswordRejected = false;
            Kind = LinkParser.Kind(plain);
            // The kind of a protected link is known only after the decryption.
            Title = Kind == LinkKind.Folder ? "Folder link" : "File link";
        }
        catch (MegaFailure error) when (error.Code == MegaError.Key)
        {
            if (closed) return;
            // The title stays: the error shows below the password field.
            State = LinkState.NeedsPassword;
            PasswordRejected = true;
            return;
        }
        catch (Exception error)
        {
            // Not a wrong password (a damaged link, an engine that stopped): the reason shows.
            if (closed || cancellation.IsCancellationRequested) return;
            PasswordRejected = false;
            FailureMessage = error is MegaFailure { Code: MegaError.Args }
                ? "The link is damaged: MEGA cannot read it. Copy the full link again."
                : error.Message;
            State = LinkState.Failed;
            return;
        }
        await Open(account, workerThreads, cancellation);
    }

    /// Stops the engine of a folder link and keeps its cache: the link opens again when you
    /// select it.
    public void Suspend()
    {
        if (closed || Engine is not { } engine) return;
        opening?.Cancel();
        opening = null;
        Browser?.Stop();
        Browser = null;
        Engine = null;
        State = LinkState.Idle;
        engine.Shutdown();
        suspending = StopEngine(engine, suspending);
    }

    /// Logs the engine out on this PC (its cache stays) and deletes it. Never throws.
    private static async Task StopEngine(MegaEngine engine, Task? previous)
    {
        if (previous is not null) await previous;
        engine.Shutdown();
        try { await engine.LocalLogout(); } catch (Exception) { }
        try { await engine.Destroy(); } catch (Exception) { }
    }

    /// Deletes the cache and the decrypted thumbnails of a closed link with no engine: of the
    /// last run, of a stopped engine, or of a file link. `Close` deletes those of an engine.
    public void RemoveCache()
    {
        string[] caches = [EngineFolder, ThumbnailFolder];
        var pending = suspending;
        Remove().Forget();

        async Task Remove()
        {
            if (pending is not null) await pending;
            await EngineQueue.Run(() => { foreach (var cache in caches) AppPaths.RemoveAll(cache); });
        }
    }

    public void Close()
    {
        if (closed) return;
        StopWork();
        if (Engine is not { } engine) return;
        engine.Shutdown();
        string path = EngineFolder;
        string thumbnails = ThumbnailFolder;
        Discard().Forget();

        async Task Discard()
        {
            // A fixed delay does not prove the engine has closed its database. Keep the engine
            // alive and remove the cache only after the logout acknowledges.
            bool loggedOut;
            try
            {
                await engine.LocalLogout();
                loggedOut = true;
            }
            catch (Exception)
            {
                loggedOut = false;
            }
            try { await engine.Destroy(); } catch (Exception) { }
            if (!loggedOut) return;
            await EngineQueue.Run(() =>
            {
                AppPaths.RemoveAll(path);
                // Decrypted thumbnails and previews of the folder.
                AppPaths.RemoveAll(thumbnails);
            });
        }
    }

    /// At quit: the engine stops and keeps its cache for the next run. Ends when the engine is gone.
    public Task Shutdown()
    {
        if (closed) return Task.CompletedTask;
        StopWork();
        if (Engine is not { } engine) return suspending ?? Task.CompletedTask;
        return StopEngine(engine, suspending);
    }

    private void StopWork()
    {
        closed = true;
        opening?.Cancel();
        opening = null;
        peek?.Cancel();
        peek = null;
        Browser?.Stop();
    }
}
