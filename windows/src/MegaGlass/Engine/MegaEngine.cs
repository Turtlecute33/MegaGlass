// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.UI;

namespace MegaGlass.Engine;

/// What changed in the node tree. Views compare it to decide if they must reload.
public sealed record NodeChange(int Serial, IReadOnlySet<ulong> Parents, IReadOnlySet<ulong> Handles, bool IsFullReload)
{
    public static readonly NodeChange None = new(0, new HashSet<ulong>(), new HashSet<ulong>(), false);

    public bool Affects(ulong folder) => IsFullReload || Parents.Contains(folder) || Handles.Contains(folder);
}

/// A value copy of one engine transfer callback.
public readonly record struct TransferSnapshot
{
    /// App data of preview downloads, which the transfer list hides.
    public const string PreviewTag = "megaglass-preview";

    public int Tag { get; init; }
    public bool IsDownload { get; init; }
    public string Name { get; init; }
    public string? Path { get; init; }
    public ulong ParentHandle { get; init; }
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; init; }
    public long Speed { get; init; }
    /// MegaTransfer::STATE_*.
    public int State { get; init; }
    /// MegaTransfer::STAGE_*.
    public int Stage { get; init; }
    public bool IsFolder { get; init; }
    public bool IsStreaming { get; init; }
    public bool IsSync { get; init; }
    public int FolderTransferTag { get; init; }
    public string? AppData { get; init; }
    public int ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool Finished { get; init; }

    internal static TransferSnapshot From(in MgTransferInfo info)
    {
        string? path = Native.Utf8(info.Path);
        string? fileName = Native.Utf8(info.FileName);
        string name = LocalFileSafety.DisplayName(fileName ?? (path is null ? "Item" : System.IO.Path.GetFileName(path.TrimEnd('\\', '/'))));
        return new TransferSnapshot
        {
            Tag = info.Tag,
            IsDownload = info.Type == 0,
            Name = string.IsNullOrEmpty(name) ? "Item" : name,
            Path = path,
            ParentHandle = info.ParentHandle,
            TotalBytes = info.TotalBytes,
            TransferredBytes = info.TransferredBytes,
            Speed = info.Speed,
            State = info.State,
            Stage = info.Stage,
            IsFolder = (info.Flags & Native.TransferFolder) != 0,
            IsStreaming = (info.Flags & Native.TransferStreaming) != 0,
            IsSync = (info.Flags & Native.TransferSync) != 0,
            FolderTransferTag = info.FolderTransferTag,
            AppData = Native.Utf8(info.AppData),
            ErrorCode = info.ErrorCode,
            ErrorMessage = info.ErrorCode != MegaError.Ok ? MegaFailure.Describe(info.ErrorCode, Native.Utf8(info.ErrorText) ?? "") : null,
            Finished = (info.Flags & Native.TransferFinished) != 0,
        };
    }

    /// The list shows the transfers that you started. Not listed: the files inside a folder
    /// transfer (the folder reports them), streams, preview downloads, and the transfers of
    /// syncs and backups (the sync engine retries them; a retry from the list would make a
    /// second copy).
    public bool IsListed => FolderTransferTag <= 0 && !IsStreaming && AppData != PreviewTag && !IsSync;

    /// A file that you downloaded, alone or in a folder. Not marked: the files of syncs, the
    /// preview cache and streams.
    public bool IsUserDownload => IsDownload && !IsFolder && !IsStreaming && AppData != PreviewTag && !IsSync;
}

/// MegaTransfer states and stages.
public static class TransferState
{
    public const int None = 0, Queued = 1, Active = 2, Paused = 3, Retrying = 4, Completing = 5, Complete = 6,
        Cancelled = 7, Failed = 8;
    public const int StageNone = 0, StageScan = 1, StageCreateTree = 2, StageTransferringFiles = 3;
}

public enum SyncEventKind { SyncsChanged, Stats, GlobalState }

public readonly record struct SyncStats(ulong BackupId, bool Scanning, bool Syncing, int FolderCount, int FileCount,
                                        int UploadCount, int DownloadCount);

/// An owned copy of one node of an engine (or of a file link). Disposing frees it.
public sealed class NodeRef : SafeHandle
{
    public NodeRef() : base(0, true) { }
    internal NodeRef(nint node) : base(0, true) => SetHandle(node);

    public override bool IsInvalid => handle == 0;
    protected override bool ReleaseHandle() { Native.mg_node_free(handle); return true; }

    public unsafe NodeItem Snapshot()
    {
        MgNodeInfo info;
        Native.mg_node_snapshot(handle, &info);
        return NodeItem.From(info);
    }

    internal static NodeRef? Wrap(nint node) => node == 0 ? null : new NodeRef(node);
}

/// A token that stops a search or a download.
public sealed class CancelToken : IDisposable
{
    internal nint Handle { get; private set; } = Native.mg_cancel_token_create();
    public bool IsCancelled { get; private set; }

    public void Cancel()
    {
        IsCancelled = true;
        if (Handle != 0) Native.mg_cancel_token_cancel(Handle);
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        // The SDK can still read a token that a transfer uses: free it only when no transfer does.
        nint handle = Handle;
        Handle = 0;
        Native.mg_cancel_token_free(handle);
    }
}

/// Gets the updates and the finish of one download.
public interface ITransferListener
{
    void OnTransferUpdate(TransferSnapshot transfer);
    void OnTransferFinish(TransferSnapshot transfer);
}

/// One MEGA engine instance: the account, or one open folder link.
public sealed unsafe partial class MegaEngine : ObservableObject
{
    public enum EngineKind { Account, FolderLink }

    public string Id { get; }
    public EngineKind Kind { get; }
    public ThumbnailStore Thumbnails { get; }

    private nint engine;
    private GCHandle self;
    private volatile bool stopped;
    private int eventGeneration;

    [ObservableProperty] public partial NodeChange NodeChange { get; private set; } = NodeChange.None;
    [ObservableProperty] public partial int ContactsRevision { get; private set; }
    [ObservableProperty] public partial int AccountRevision { get; private set; }

    /// UI thread callbacks.
    public Action<string?>? OnSessionExpired { get; set; }
    public Action<string?>? OnAccountNotice { get; set; }
    public Action<long>? OnFatalError { get; set; }

    /// Engine thread events: the transfers (all of them) and the syncs. Handlers must copy and return quickly.
    public event Action<TransferSnapshot>? TransferEvent;
    public event Action<SyncEventKind, SyncStats?>? SyncEvent;

    private readonly Lock pendingLock = new();
    private HashSet<ulong> pendingParents = [];
    private HashSet<ulong> pendingHandles = [];
    private bool pendingFull;
    private bool nodesPosted;

    public MegaEngine(EngineKind kind, string id, string basePath, int workerThreads, string? thumbnailDirectory = null)
    {
        Id = id;
        Kind = kind;
        self = GCHandle.Alloc(this);
        engine = Native.mg_engine_create($"MegaGlass/{AppInfo.Version} (Windows)", basePath, Math.Max(1, workerThreads),
                                         kind == EngineKind.Account ? 1 : 0,
                                         (nint)(delegate* unmanaged<nint, MgEvent*, void>)&OnEngineEvent,
                                         GCHandle.ToIntPtr(self));
        if (engine == 0)
        {
            self.Free();
            throw new MegaFailure(MegaError.Internal, "The MEGA engine could not start.");
        }
        try
        {
            Thumbnails = new ThumbnailStore(this, thumbnailDirectory ?? AppPaths.Thumbnails(id));
        }
        catch
        {
            // The native engine runs already (threads, open files): nobody could stop it later.
            stopped = true;
            Native.mg_engine_destroy(Interlocked.Exchange(ref engine, 0));
            self.Free();
            throw;
        }
    }

    /// The native engine; 0 after Destroy.
    internal nint Handle => engine;

    private static MegaFailure Closed() => new(MegaError.Internal, "This session has closed.");

    /// The calls that use the native engine now, on any thread. Destroy waits until it is 0.
    private int holds;

    /// Holds the native engine for one call: Destroy does not delete it until the call releases it.
    /// Engine is 0 after Destroy started.
    private EngineHold Hold() => new(this);

    private ref struct EngineHold
    {
        private readonly MegaEngine owner;
        public readonly nint Engine;

        public EngineHold(MegaEngine owner)
        {
            this.owner = owner;
            // The count goes up before the read: Destroy sees the call or the call sees 0.
            Interlocked.Increment(ref owner.holds);
            Engine = Volatile.Read(ref owner.engine);
        }

        public readonly void Dispose() => Interlocked.Decrement(ref owner.holds);
    }

    private T Use<T>(Func<nint, T> call, T closed)
    {
        using var hold = Hold();
        return hold.Engine == 0 ? closed : call(hold.Engine);
    }

    private void Use(Action<nint> call)
    {
        using var hold = Hold();
        if (hold.Engine != 0) call(hold.Engine);
    }

    public bool IsStopped => stopped;

    /// Discard callbacks already queued for a previous login/account.
    public void ResetEvents()
    {
        if (stopped) return;
        Interlocked.Increment(ref eventGeneration);
        lock (pendingLock)
        {
            pendingParents = [];
            pendingHandles = [];
            pendingFull = false;
        }
    }

    /// Stops the events. The engine keeps running until Destroy.
    public void Shutdown()
    {
        if (stopped) return;
        stopped = true;
        Interlocked.Increment(ref eventGeneration);
        Use(e => Native.mg_engine_detach(e));
        OnSessionExpired = null;
        OnAccountNotice = null;
        OnFatalError = null;
        TransferEvent = null;
        SyncEvent = null;
    }

    /// Deletes the native engine on an engine thread: it waits for the SDK threads to stop.
    /// Calls after this fail with "This session has closed".
    public Task Destroy()
    {
        Shutdown();
        nint native = Interlocked.Exchange(ref engine, 0);
        if (native == 0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            // The reads that use the engine now return first; later ones see that it has closed.
            EngineQueue.WaitForRunning();
            // Also the calls on other threads (the UI thread, requests, transfers).
            SpinWait.SpinUntil(() => Volatile.Read(ref holds) == 0);
            Native.mg_engine_destroy(native);
            MainThread.Post(() => { if (self.IsAllocated) self.Free(); });
        });
    }

    [UnmanagedCallersOnly]
    private static void OnEngineEvent(nint context, MgEvent* e)
    {
        try
        {
            if (GCHandle.FromIntPtr(context).Target is MegaEngine engine) engine.Receive(e);
        }
        catch (Exception error)
        {
            CrashLog.Write("Engine event", null, error);
        }
    }

    private void Receive(MgEvent* e)
    {
        if (stopped) return;
        int generation = Volatile.Read(ref eventGeneration);
        switch (e->Kind)
        {
            case Native.EventNodes:
                lock (pendingLock)
                {
                    if (e->Count < 0) pendingFull = true;
                    var pairs = (ulong*)e->Handles;
                    for (int i = 0; i < e->Count; i++)
                    {
                        pendingHandles.Add(pairs[2 * i]);
                        pendingParents.Add(pairs[2 * i + 1]);
                    }
                    if (nodesPosted) return;
                    nodesPosted = true;
                }
                // Many updates in a burst (a fetch, a big move) become one change for the views.
                MainThread.Post(() => ApplyNodes(generation));
                break;
            case Native.EventUsers:
            case Native.EventContactRequests:
                Deliver(generation, () => ContactsRevision++);
                break;
            case Native.EventAccount:
                Deliver(generation, () => AccountRevision++);
                break;
            case Native.EventSdk:
                if (e->Code == Native.SdkEventAccountBlocked)
                {
                    // A block of the account. Until you verify your email (700) or phone (500), the
                    // engine keeps the session; for the other codes it logs out.
                    long code = e->Number;
                    string? reason = Native.Utf8(e->Text);
                    if (code is 500 or 700) Deliver(generation, () => OnAccountNotice?.Invoke(reason));
                    else Deliver(generation, () => OnSessionExpired?.Invoke(reason));
                }
                else if (e->Code == Native.SdkEventFatalError)
                {
                    long reason = e->Number;
                    Deliver(generation, () => OnFatalError?.Invoke(reason));
                }
                break;
            case Native.EventRequestFinish:
                // When a request fails in a way that ends the session (closed on the web, the
                // account is blocked, a server that fails the key check), the engine logs out by
                // itself on this PC. That logout has the error code as its type and finishes with no
                // error; the logouts of the app have type 0.
                bool loggedOutByEngine = e->Code == Native.RequestTypeLogout && e->Number != 0 && e->Error == MegaError.Ok;
                if (loggedOutByEngine && e->Number == MegaError.Ssl)
                {
                    Deliver(generation, () => OnSessionExpired?.Invoke(
                        "MegaGlass could not verify the MEGA server. A network or security app may inspect HTTPS. You are logged out on this PC."));
                }
                else if (e->Error == MegaError.Sid || loggedOutByEngine)
                {
                    Deliver(generation, () => OnSessionExpired?.Invoke(null));
                }
                break;
            case Native.EventTransferStart:
            case Native.EventTransferUpdate:
            case Native.EventTransferError:
            case Native.EventTransferFinish:
                if (TransferEvent is { } transfers && e->Transfer != 0)
                {
                    transfers(TransferSnapshot.From(*(MgTransferInfo*)e->Transfer));
                }
                break;
            case Native.EventSyncsChanged:
                SyncEvent?.Invoke(SyncEventKind.SyncsChanged, null);
                break;
            case Native.EventSyncGlobal:
                SyncEvent?.Invoke(SyncEventKind.GlobalState, null);
                break;
            case Native.EventSyncStats:
                if (e->SyncStats != 0)
                {
                    var s = (MgSyncStats*)e->SyncStats;
                    SyncEvent?.Invoke(SyncEventKind.Stats, new SyncStats(s->BackupId, s->Scanning != 0, s->Syncing != 0,
                        s->FolderCount, s->FileCount, s->UploadCount, s->DownloadCount));
                }
                break;
        }
    }

    private void Deliver(int generation, Action action)
    {
        MainThread.Post(() =>
        {
            if (stopped || generation != Volatile.Read(ref eventGeneration)) return;
            action();
        });
    }

    private void ApplyNodes(int generation)
    {
        HashSet<ulong> parents, handles;
        bool full;
        lock (pendingLock)
        {
            nodesPosted = false;
            parents = pendingParents;
            handles = pendingHandles;
            full = pendingFull;
            pendingParents = [];
            pendingHandles = [];
            pendingFull = false;
        }
        if (stopped) return;
        // ResetEvents empties the lists. A call that was posted before it finds in them only
        // changes of the new login, which posted no call of their own (this one was waiting):
        // they must not be lost.
        bool stale = generation != Volatile.Read(ref eventGeneration);
        if (stale && parents.Count == 0 && handles.Count == 0 && !full) return;
        NodeChange = new NodeChange(NodeChange.Serial + 1, parents, handles, full);
    }

    // MARK: Requests

    /// Starts a request and waits for it. `start` gets (engine, callback, context) and returns the
    /// start code of the native call. `accepting` lists error codes that count as success.
    /// `extract` reads more of the request on the engine thread, into RequestResult.Payload.
    /// Cancellation stops waiting; it does not undo a cloud change already sent to MEGA.
    public Task<RequestResult> Request(Func<nint, nint, nint, int> start, int[]? accepting = null,
                                       Action<long, long>? progress = null, Func<nint, object?>? extract = null,
                                       CancellationToken cancellation = default, bool preferEngineText = false)
    {
        if (cancellation.IsCancellationRequested) return Task.FromCanceled<RequestResult>(cancellation);
        using var hold = Hold();
        nint native = hold.Engine;
        if (native == 0) return Task.FromException<RequestResult>(Closed());
        var awaiter = new RequestAwaiter(accepting ?? [], progress, extract, preferEngineText);
        var handle = GCHandle.Alloc(awaiter);
        int code;
        try
        {
            code = start(native, RequestAwaiter.Callback, GCHandle.ToIntPtr(handle));
        }
        catch
        {
            handle.Free();
            throw;
        }
        if (code != MegaError.Ok)
        {
            // The callback never runs.
            handle.Free();
            return Task.FromException<RequestResult>(code == MegaError.NoEnt ? MegaFailure.Missing()
                                                     : MegaFailure.FromSdk(code, null));
        }
        if (!cancellation.CanBeCanceled) return awaiter.Task;
        var registration = cancellation.Register(() => awaiter.Fail(new OperationCanceledException(cancellation)));
        awaiter.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return awaiter.Task;
    }

    // MARK: Reads (on the engine read threads)

    public Task<NodeItem?> Item(ulong handle) => EngineQueue.Run(() =>
    {
        using var node = NodeNow(handle);
        return node?.Snapshot();
    });

    /// An owned node, for downloads, imports and attributes. Blocking: call on an engine thread.
    public NodeRef? NodeNow(ulong handle) => Use(e => NodeRef.Wrap(Native.mg_node_get(e, handle)), null);
    public Task<NodeRef?> Node(ulong handle) => EngineQueue.Run(() => NodeNow(handle));

    /// A node of this folder link that the account engine can download or import.
    public Task<NodeRef?> AuthorizedNode(ulong handle) => EngineQueue.Run(() => AuthorizedNodeNow(handle));
    public NodeRef? AuthorizedNodeNow(ulong handle) => Use(e => NodeRef.Wrap(Native.mg_node_authorize(e, handle)), null);

    public ulong RootHandleNow => Use(e => Native.mg_root_handle(e, Native.TypeRoot), Native.InvalidHandle);
    public ulong VaultHandleNow => Use(e => Native.mg_root_handle(e, Native.TypeVault), Native.InvalidHandle);

    public Task<ulong?> RootHandle() => SpecialHandle(Native.TypeRoot);
    public Task<ulong?> VaultHandle() => SpecialHandle(Native.TypeVault);
    public Task<ulong?> RubbishHandle() => SpecialHandle(Native.TypeRubbish);

    private Task<ulong?> SpecialHandle(int type) => EngineQueue.Run<ulong?>(() =>
    {
        ulong handle = Use(e => Native.mg_root_handle(e, type), Native.InvalidHandle);
        return handle == Native.InvalidHandle ? null : handle;
    });

    public bool IsInRubbishNow(ulong handle) => Use(e => Native.mg_is_in_rubbish(e, handle) != 0, false);
    /// Unix time; 0 for a link with no expiry, -1 for no link.
    public long LinkExpiryNow(ulong handle) => Use(e => Native.mg_link_expiry(e, handle), -1L);
    /// MegaShare access: -1 unknown, 0 read, 1 read and write, 2 full, 3 owner.
    public int AccessLevelNow(ulong handle) => Use(e => Native.mg_access_level(e, handle), -1);
    public long TreeSizeNow(ulong handle) => Use(e => Native.mg_tree_size(e, handle), 0L);
    public int VersionCountNow(ulong handle) => Use(e => Native.mg_version_count(e, handle), 0);
    public string? NodePathNow(ulong handle) => Use(e => Native.Owned(Native.mg_node_path(e, handle)), null);

    /// The children of a folder, in an SDK order (MegaApi::ORDER_*). Blocking.
    public List<NodeItem>? ChildrenNow(ulong parent, int order, bool folderSizes = true)
    {
        using var hold = Hold();
        if (hold.Engine == 0) return null;
        nint list = Native.mg_children(hold.Engine, parent, order, folderSizes ? 1 : 0);
        return list == 0 ? null : NodeItem.ReadList(list);
    }

    /// Search by name; `parent` null: the Cloud Drive, Backups and incoming shares (not the Rubbish Bin). Blocking.
    public List<NodeItem> SearchNow(string term, ulong? parent, int order, CancelToken? token, bool folderSizes = true)
        => Use(e => NodeItem.ReadList(Native.mg_search(e, term, parent ?? Native.InvalidHandle, order,
                                                       token?.Handle ?? 0, folderSizes ? 1 : 0)), []);

    public List<NodeItem> InSharesNow(bool folderSizes = true)
        => Use(e => NodeItem.ReadList(Native.mg_in_shares(e, folderSizes ? 1 : 0)), []);

    public List<NodeItem> OutSharesNow(int order, bool folderSizes = true)
        => Use(e => NodeItem.ReadList(Native.mg_out_shares(e, order, folderSizes ? 1 : 0)), []);

    public List<NodeItem> PublicLinksNow(int order, bool folderSizes = true)
        => Use(e => NodeItem.ReadList(Native.mg_public_links(e, order, folderSizes ? 1 : 0)), []);

    public List<NodeItem> VersionsNow(ulong handle) => Use(e => NodeItem.ReadList(Native.mg_versions(e, handle)), []);

    public List<NodeItem> NodesNow(IReadOnlyList<ulong> handles, bool folderSizes = true)
    {
        using var hold = Hold();
        if (hold.Engine == 0 || handles.Count == 0) return [];
        var array = handles.ToArray();
        fixed (ulong* data = array) return NodeItem.ReadList(Native.mg_nodes_for_handles(hold.Engine, data, array.Length, folderSizes ? 1 : 0));
    }

    /// The node and its parents up to its root (or an incoming share root), the node first. Blocking.
    public List<NodeItem> AncestorsNow(ulong handle) => Use(e => NodeItem.ReadList(Native.mg_ancestors(e, handle)), []);

    /// The users of a folder share. Blocking.
    public List<(string Email, int Access, bool Pending)> SharesNow(ulong handle)
    {
        var result = new List<(string, int, bool)>();
        using var hold = Hold();
        if (hold.Engine == 0) return result;
        nint shares = Native.mg_node_shares(hold.Engine, handle);
        try
        {
            int count = Native.mg_shares_count(shares);
            for (int i = 0; i < count; i++)
            {
                MgShareInfo info;
                Native.mg_share_at(shares, i, &info);
                if (Native.Utf8(info.Email) is { } email) result.Add((email, info.Access, info.Pending != 0));
            }
        }
        finally { Native.mg_shares_free(shares); }
        return result;
    }

    public string? MyEmailNow => Use(e => Native.Owned(Native.mg_my_email(e)), null);
    public string? DumpSessionNow() => Use(e => Native.Owned(Native.mg_dump_session(e)), null);
    public bool IsLoggedInNow => Use(e => Native.mg_is_logged_in(e) != 0, false);

    // MARK: Session

    public Task<RequestResult> Login(string email, string password, string? pin)
        => Request((e, cb, ctx) => Native.mg_login(e, email, password, string.IsNullOrEmpty(pin) ? null : pin, cb, ctx));
    public Task<RequestResult> FastLogin(string session) => Request((e, cb, ctx) => Native.mg_fast_login(e, session, cb, ctx));
    public Task<RequestResult> LoginToFolder(string link) => Request((e, cb, ctx) => Native.mg_login_to_folder(e, link, cb, ctx));
    public Task<RequestResult> FetchNodes(Action<long, long>? progress = null)
        => Request(Native.mg_fetch_nodes, progress: progress);
    public Task<RequestResult> Logout() => Request(Native.mg_logout, accepting: [MegaError.Sid]);
    public Task<RequestResult> LocalLogout() => Request(Native.mg_local_logout, accepting: [MegaError.Sid]);

    public Task<RequestResult> AccountDetails() => Request(Native.mg_get_account_details, extract: request =>
    {
        MgAccountDetails details;
        using var hold = Hold();
        return hold.Engine != 0 && Native.mg_request_account_details(request, hold.Engine, &details) != 0 ? details : null;
    });

    /// MegaApi::USER_ATTR_FIRSTNAME (1) or USER_ATTR_LASTNAME (2); the value is in Text.
    public Task<RequestResult> UserAttribute(int type) => Request((e, cb, ctx) => Native.mg_get_user_attribute(e, type, cb, ctx));
    public Task<RequestResult> MultiFactorCheck(string email) => Request((e, cb, ctx) => Native.mg_mfa_check(e, email, cb, ctx));
    public Task<RequestResult> MultiFactorGetCode() => Request(Native.mg_mfa_get_code);
    public Task<RequestResult> MultiFactorEnable(string pin) => Request((e, cb, ctx) => Native.mg_mfa_enable(e, pin, cb, ctx));
    public Task<RequestResult> MultiFactorDisable(string pin) => Request((e, cb, ctx) => Native.mg_mfa_disable(e, pin, cb, ctx));
    public Task<RequestResult> ChangePassword(string current, string next, string? pin)
        => Request((e, cb, ctx) => Native.mg_change_password(e, current, next, string.IsNullOrEmpty(pin) ? null : pin, cb, ctx));
    /// Flag: versions are off. ENOENT: never set (on).
    public Task<RequestResult> FileVersionsOption() => Request(Native.mg_get_file_versions_option, accepting: [MegaError.NoEnt]);
    public Task<RequestResult> SetFileVersionsOption(bool disable)
        => Request((e, cb, ctx) => Native.mg_set_file_versions_option(e, disable ? 1 : 0, cb, ctx));

    // MARK: Node operations

    public Task<RequestResult> CreateFolder(string name, ulong parent)
        => Request((e, cb, ctx) => Native.mg_create_folder(e, name, parent, cb, ctx));
    public Task<RequestResult> Rename(ulong handle, string name) => Request((e, cb, ctx) => Native.mg_rename(e, handle, name, cb, ctx));
    public Task<RequestResult> Move(ulong handle, ulong parent) => Request((e, cb, ctx) => Native.mg_move(e, handle, parent, cb, ctx));
    /// Copies a node of this engine, of a file link, or an authorized node of a folder link.
    public Task<RequestResult> Copy(NodeRef node, ulong parent)
        => Request((e, cb, ctx) => Native.mg_copy(e, node.DangerousGetHandle(), parent, cb, ctx));
    public Task<RequestResult> Remove(ulong handle) => Request((e, cb, ctx) => Native.mg_remove(e, handle, cb, ctx));
    public Task<RequestResult> RemoveVersion(ulong handle) => Request((e, cb, ctx) => Native.mg_remove_version(e, handle, cb, ctx));
    public Task<RequestResult> CleanRubbishBin() => Request(Native.mg_clean_rubbish_bin);
    /// The link is in Link. `expires`: null for none.
    public Task<RequestResult> Export(ulong handle, DateTimeOffset? expires = null)
        => Request((e, cb, ctx) => Native.mg_export(e, handle, expires?.ToUnixTimeSeconds() ?? 0, cb, ctx));
    public Task<RequestResult> DisableExport(ulong handle) => Request((e, cb, ctx) => Native.mg_disable_export(e, handle, cb, ctx));
    /// The protected link is in Text.
    public Task<RequestResult> EncryptLink(string link, string password)
        => Request((e, cb, ctx) => Native.mg_encrypt_link(e, link, password, cb, ctx));
    /// The plain link is in Text.
    public Task<RequestResult> DecryptLink(string link, string password)
        => Request((e, cb, ctx) => Native.mg_decrypt_link(e, link, password, cb, ctx));
    /// `access`: MegaShare::ACCESS_* (-1 removes the share).
    public Task<RequestResult> Share(ulong handle, string email, int access)
        => Request((e, cb, ctx) => Native.mg_share(e, handle, email, access, cb, ctx));
    /// Makes the share key of a folder that has none. A new share fails without it.
    public Task<RequestResult> OpenShareDialog(ulong handle)
        => Request((e, cb, ctx) => Native.mg_open_share_dialog(e, handle, cb, ctx));
    public Task<RequestResult> SetLabel(ulong handle, NodeLabel label)
        => Request((e, cb, ctx) => Native.mg_set_label(e, handle, (int)label, cb, ctx));
    public Task<RequestResult> SetFavourite(ulong handle, bool favourite)
        => Request((e, cb, ctx) => Native.mg_set_favourite(e, handle, favourite ? 1 : 0, cb, ctx));

    /// The handles of the favourites are in Payload (ulong[]).
    public Task<RequestResult> Favourites() => Request(Native.mg_favourites, extract: request =>
    {
        int count = Native.mg_request_handles(request, null, 0);
        var handles = new ulong[Math.Max(0, count)];
        fixed (ulong* data = handles) Native.mg_request_handles(request, data, handles.Length);
        return handles;
    });

    /// The nodes of the recent actions are in Payload (List<NodeItem>).
    public Task<RequestResult> RecentActions(int days, int maxNodes)
        => Request((e, cb, ctx) => Native.mg_recent_actions(e, days, maxNodes, cb, ctx),
                   extract: request => NodeItem.ReadList(Native.mg_request_recent_nodes(request)));

    /// The folder info is in Payload (FolderInfo).
    public Task<RequestResult> FolderInfo(ulong handle)
        => Request((e, cb, ctx) => Native.mg_get_folder_info(e, handle, cb, ctx), extract: ReadFolderInfo);

    public Task<RequestResult> RestoreVersion(ulong version) => Request((e, cb, ctx) => Native.mg_restore_version(e, version, cb, ctx));
    public Task<RequestResult> RemoveVersions() => Request(Native.mg_remove_versions);

    /// The node of a file link is in Payload (NodeRef, which the caller disposes).
    public Task<RequestResult> PublicNode(string link)
        => Request((e, cb, ctx) => Native.mg_public_node(e, link, cb, ctx),
                   extract: request => NodeRef.Wrap(Native.mg_request_public_node(request)));

    /// The name of a folder link is in Text, its size in Payload (FolderInfo).
    public Task<RequestResult> FolderLinkInfo(string link)
        => Request((e, cb, ctx) => Native.mg_folder_link_info(e, link, cb, ctx), extract: ReadFolderInfo);

    /// Downloads the 240 px thumbnail (or the 1000 px preview) of a node to `path`.
    public Task<RequestResult> GetAttribute(NodeRef node, bool preview, string path, CancellationToken cancellation = default)
        => Request((e, cb, ctx) => Native.mg_get_attribute(e, node.DangerousGetHandle(), preview ? 1 : 0, path, cb, ctx),
                   cancellation: cancellation);

    public void CancelAttribute(NodeRef node, bool preview)
    {
        using var hold = Hold();
        if (hold.Engine != 0 && !node.IsClosed) Native.mg_cancel_attribute(hold.Engine, node.DangerousGetHandle(), preview ? 1 : 0);
    }

    private static object? ReadFolderInfo(nint request)
    {
        MgFolderInfo info;
        return Native.mg_request_folder_info(request, &info) != 0
            ? new FolderInfo(info.CurrentSize, info.VersionsSize, info.Files, info.Folders, info.Versions)
            : null;
    }

    // MARK: Contacts

    /// Contacts and contact requests, read together. Blocking.
    public (List<ContactInfo> Contacts, List<ContactRequestInfo> Requests) ContactsNow()
    {
        var contacts = new List<ContactInfo>();
        var requests = new List<ContactRequestInfo>();
        using var hold = Hold();
        if (hold.Engine == 0) return (contacts, requests);
        nint list = Native.mg_contacts_read(hold.Engine);
        try
        {
            int count = Native.mg_contacts_count(list);
            for (int i = 0; i < count; i++)
            {
                MgContactInfo info;
                Native.mg_contact_at(list, i, &info);
                contacts.Add(new ContactInfo(info.Handle, Native.Utf8(info.Email) ?? "", info.Visibility));
            }
            int requestCount = Native.mg_contact_requests_count(list);
            for (int i = 0; i < requestCount; i++)
            {
                MgContactRequestInfo info;
                Native.mg_contact_request_at(list, i, &info);
                requests.Add(new ContactRequestInfo(info.Handle, Native.Utf8(info.SourceEmail), Native.Utf8(info.TargetEmail),
                                                    Native.Utf8(info.Message), Format.FromUnix(info.Created), info.Outgoing != 0));
            }
        }
        finally { Native.mg_contacts_free(list); }
        return (contacts, requests);
    }

    /// `action`: 0 add, 1 delete, 2 remind.
    public Task<RequestResult> InviteContact(string email, int action = 0)
        => Request((e, cb, ctx) => Native.mg_invite_contact(e, email, action, cb, ctx));
    /// `action`: 0 accept, 1 deny, 2 ignore.
    public Task<RequestResult> ReplyContactRequest(ulong request, int action)
        => Request((e, cb, ctx) => Native.mg_reply_contact_request(e, request, action, cb, ctx));
    public Task<RequestResult> RemoveContact(string email) => Request((e, cb, ctx) => Native.mg_remove_contact(e, email, cb, ctx));

    // MARK: Transfers

    // MegaTransfer::COLLISION_CHECK_* and COLLISION_RESOLUTION_*.
    public const int CollisionCheckAssumeSame = 1, CollisionCheckFingerprint = 3, CollisionCheckAssumeDifferent = 5;
    public const int CollisionResolutionOverwrite = 1;
    public const int CollisionResolutionNewWithN = 2;

    /// Starts a download into `folder` (a full path). `listener` gets this transfer's updates and finish.
    public void StartDownload(NodeRef node, string folder, string? fileName, string? appData = null, bool startFirst = false,
                              CancelToken? token = null, int collisionCheck = CollisionCheckFingerprint,
                              int collisionResolution = CollisionResolutionNewWithN, ITransferListener? listener = null)
    {
        using var hold = Hold();
        nint native = hold.Engine != 0 ? hold.Engine : throw Closed();
        string target = folder.EndsWith('\\') ? folder : folder + "\\";
        nint callback = 0, context = 0;
        GCHandle handle = default;
        if (listener is not null)
        {
            handle = GCHandle.Alloc(listener);
            callback = (nint)(delegate* unmanaged<nint, MgTransferInfo*, int, void>)&OnTransfer;
            context = GCHandle.ToIntPtr(handle);
        }
        int code = Native.mg_start_download(native, node.DangerousGetHandle(), target, fileName, appData, startFirst ? 1 : 0,
                                            token?.Handle ?? 0, collisionCheck, collisionResolution, callback, context);
        if (code != MegaError.Ok)
        {
            if (handle.IsAllocated) handle.Free();
            throw code == MegaError.NoEnt ? MegaFailure.Missing() : MegaFailure.FromSdk(code, null);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnTransfer(nint context, MgTransferInfo* info, int finished)
    {
        var handle = GCHandle.FromIntPtr(context);
        try
        {
            if (handle.Target is not ITransferListener listener) return;
            var snapshot = TransferSnapshot.From(*info);
            if (finished != 0) listener.OnTransferFinish(snapshot);
            else listener.OnTransferUpdate(snapshot);
        }
        catch (Exception error)
        {
            CrashLog.Write("Transfer listener", null, error);
        }
        finally
        {
            if (finished != 0) handle.Free();
        }
    }

    /// Starts an upload. The engine reads the file (its fingerprint) first: call on an engine thread.
    public void StartUploadNow(string localPath, ulong parent)
    {
        using var hold = Hold();
        int code = Native.mg_start_upload(hold.Engine != 0 ? hold.Engine : throw Closed(), localPath, parent);
        if (code != MegaError.Ok) throw code == MegaError.NoEnt ? MegaFailure.Missing("The folder is no longer available. Refresh and try again.")
                                                              : MegaFailure.FromSdk(code, null);
    }

    /// The transfers of the engine (resumed from its cache at login). Blocking.
    public List<TransferSnapshot> TransfersNow()
    {
        var list = new List<TransferSnapshot>();
        using var hold = Hold();
        if (hold.Engine == 0) return list;
        var handle = GCHandle.Alloc(list);
        try
        {
            Native.mg_list_transfers(hold.Engine,(nint)(delegate* unmanaged<nint, MgTransferInfo*, int, void>)&OnListedTransfer,
                                     GCHandle.ToIntPtr(handle));
        }
        finally { handle.Free(); }
        return list;
    }

    [UnmanagedCallersOnly]
    private static void OnListedTransfer(nint context, MgTransferInfo* info, int finished)
    {
        // An exception must not go back into native code: it would end the app.
        try
        {
            if (GCHandle.FromIntPtr(context).Target is List<TransferSnapshot> list) list.Add(TransferSnapshot.From(*info));
        }
        catch (Exception error)
        {
            CrashLog.Write("Transfer list", null, error);
        }
    }

    public void CancelTransfer(int tag) => Use(e => Native.mg_cancel_transfer(e, tag));
    public void PauseTransfer(int tag, bool pause) => Use(e => Native.mg_pause_transfer(e, tag, pause ? 1 : 0));
    /// Takes the engine lock: call on an engine thread.
    public void MoveTransferToFirstNow(int tag) => Use(e => Native.mg_move_transfer_to_first(e, tag));
    /// Starts a failed transfer again; its new transfer arrives with a new tag. Blocking.
    public bool RetryTransferNow(int tag) => Use(e => Native.mg_retry_transfer(e, tag) == MegaError.Ok, false);
    public void ForgetFailedTransfer(int tag) => Use(e => Native.mg_forget_failed_transfer(e, tag));
    public Task<RequestResult> PauseAll(bool pause) => Request((e, cb, ctx) => Native.mg_pause_all(e, pause ? 1 : 0, cb, ctx));
    /// Takes the engine lock: call on an engine thread.
    public void SetLimitsNow(int downloads, int uploads, long downloadBytesPerSecond, long uploadBytesPerSecond)
    {
        Use(e => Native.mg_set_limits(e, downloads, uploads, downloadBytesPerSecond, uploadBytesPerSecond));
    }
    public long CurrentSpeedNow(bool upload) => Use(e => Native.mg_current_speed(e, upload ? 1 : 0), 0L);
    /// Seconds until the transfer quota allows downloads again; 0 when it is not used up.
    public long BandwidthOverquotaDelayNow => Use(e => Native.mg_bandwidth_overquota_delay(e), 0L);

    // MARK: Streaming (blocking; the app runs these in order off the UI thread)

    public bool HttpServerStartNow() => Use(e => Native.mg_http_server_start(e) != 0, false);
    public void HttpServerStopNow() => Use(e => Native.mg_http_server_stop(e));
    public bool HttpServerRunningNow => Use(e => Native.mg_http_server_running(e) != 0, false);
    public string? HttpServerLinkNow(NodeRef node)
        => Use(e => Native.Owned(Native.mg_http_server_link(e, node.DangerousGetHandle())), null);
    /// Removes the parts of streamed media that the engine keeps on disk. Returns at once.
    public void ClearStreamCache() => Use(e => Native.mg_clear_stream_cache(e));

    // MARK: Sync and backup

    public const int SyncTypeTwoWay = 3, SyncTypeBackup = 4;
    public const int RunStatePending = 0, RunStateLoading = 1, RunStateRunning = 2, RunStateSuspended = 4, RunStateDisabled = 5;

    /// Blocking.
    public List<SyncInfo> SyncsNow()
    {
        var result = new List<SyncInfo>();
        using var hold = Hold();
        if (hold.Engine == 0) return result;
        nint syncs = Native.mg_syncs_read(hold.Engine);
        try
        {
            int count = Native.mg_syncs_count(syncs);
            for (int i = 0; i < count; i++)
            {
                MgSyncInfo info;
                Native.mg_sync_at(syncs, i, &info);
                result.Add(new SyncInfo(info.BackupId, info.RemoteHandle, Native.Utf8(info.Name) ?? "",
                                        Native.Utf8(info.LocalPath) ?? "", Native.Utf8(info.RemotePath) ?? "",
                                        info.Type, info.RunState, info.Error, Native.Utf8(info.ErrorText) ?? "", info.Warning));
            }
        }
        finally { Native.mg_syncs_free(syncs); }
        return result;
    }

    /// Makes the thumbnail (or preview) of a local file as an upload would (account engines). Blocking.
    public bool CreateThumbnailNow(string imagePath, string destination, bool preview)
        => Use(e => Native.mg_create_thumbnail(e, imagePath, destination, preview ? 1 : 0) != 0, false);

    public bool IsSyncingNow => Use(e => Native.mg_is_syncing(e) != 0, false);
    public bool IsSyncStalledNow => Use(e => Native.mg_is_sync_stalled(e) != 0, false);

    /// For a backup, the SDK makes the remote folder in Backups/<device name>; `remote` is ignored.
    public Task<RequestResult> AddSync(int type, string localPath, string? name, ulong remote)
        => Request((e, cb, ctx) => Native.mg_add_sync(e, type, localPath, name, remote, cb, ctx), preferEngineText: true);
    public Task<RequestResult> RemoveSync(ulong backupId)
        => Request((e, cb, ctx) => Native.mg_remove_sync(e, backupId, cb, ctx), preferEngineText: true);
    public Task<RequestResult> SetSyncRunning(ulong backupId, bool running)
        => Request((e, cb, ctx) => Native.mg_set_sync_running(e, backupId, running ? 1 : 0, cb, ctx), preferEngineText: true);
    public void RescanSync(ulong backupId) => Use(e => Native.mg_rescan_sync(e, backupId));

    /// Null when the engine could not read the list.
    public Task<List<SyncStall>?> FetchStalls()
    {
        var source = new TaskCompletionSource<List<SyncStall>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = Hold();
        nint native = hold.Engine;
        if (native == 0) { source.SetResult(null); return source.Task; }
        var handle = GCHandle.Alloc(source);
        int code = Native.mg_fetch_stalls(native, (nint)(delegate* unmanaged<nint, nint, void>)&OnStalls, GCHandle.ToIntPtr(handle));
        if (code != MegaError.Ok) { handle.Free(); source.SetResult(null); }
        return source.Task;
    }

    [UnmanagedCallersOnly]
    private static void OnStalls(nint context, nint stalls)
    {
        var handle = GCHandle.FromIntPtr(context);
        var source = (TaskCompletionSource<List<SyncStall>?>)handle.Target!;
        handle.Free();
        if (stalls == 0)
        {
            source.SetResult(null);
            return;
        }
        var result = new List<SyncStall>();
        try
        {
            int count = Native.mg_stalls_count(stalls);
            for (int i = 0; i < count; i++)
            {
                MgStallInfo info;
                Native.mg_stall_at(stalls, i, &info);
                var problems = new int[info.ProblemCount];
                for (int p = 0; p < problems.Length; p++) problems[p] = ((int*)info.Problems)[p];
                var local = new string[info.LocalCount];
                for (int p = 0; p < local.Length; p++) local[p] = Native.Utf8(((nint*)info.LocalPaths)[p]) ?? "";
                var cloud = new string[info.CloudCount];
                for (int p = 0; p < cloud.Length; p++) cloud[p] = Native.Utf8(((nint*)info.CloudPaths)[p]) ?? "";
                result.Add(new SyncStall(info.Reason, problems, local, cloud, info.DetectedCloudSide != 0));
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Stalls: {error}");
        }
        source.SetResult(result);
    }
}

public sealed record FolderInfo(long CurrentSize, long VersionsSize, int Files, int Folders, int Versions);

public sealed record ContactInfo(ulong Handle, string Email, int Visibility)
{
    public const int VisibilityVisible = 1;
}

public sealed record ContactRequestInfo(ulong Handle, string? SourceEmail, string? TargetEmail, string? Message,
                                        DateTimeOffset Created, bool Outgoing);

public sealed record SyncInfo(ulong BackupId, ulong RemoteHandle, string Name, string LocalPath, string RemotePath,
                              int Type, int RunState, int Error, string ErrorDescription, int Warning);

/// A sync problem that needs you. `PathProblems`: MegaSyncStall::SyncPathProblem codes of the
/// local paths, then of the cloud paths.
public sealed record SyncStall(int Reason, IReadOnlyList<int> PathProblems, IReadOnlyList<string> LocalPaths,
                               IReadOnlyList<string> CloudPaths, bool DetectedCloudSide);

/// Checks of the cryptography engine (Crypto++ as built for the SDK).
public static class Diagnostics
{
    public static bool HasHardwareAes => Native.mg_has_hardware_aes() != 0;
    public static double AesCtrThroughput(int megabytes) => Native.mg_aes_ctr_throughput(megabytes);
    public static double CbcMacThroughput(int megabytes) => Native.mg_cbc_mac_throughput(megabytes);
    public static string SdkVersion => Native.Utf8(Native.mg_version()) ?? "";
    /// The file name extensions, as "jpg", that the engines make thumbnails and previews for.
    public static IReadOnlyList<string> ThumbnailExtensions
        => (Native.Utf8(Native.mg_thumbnail_extensions()) ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries);
}
