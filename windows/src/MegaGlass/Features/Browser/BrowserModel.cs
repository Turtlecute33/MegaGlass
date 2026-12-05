// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;

namespace MegaGlass.Features.Browser;

/// MegaShare access levels of the account for a node.
public static class ShareAccess
{
    public const int Unknown = -1, Read = 0, ReadWrite = 1, Full = 2, Owner = 3;

    public static string Title(int access) => access switch
    {
        Read => "Read only",
        ReadWrite => "Read and write",
        Full => "Full access",
        Owner => "Owner",
        _ => "No access",
    };
}

/// What a folder or list contains. Built on an engine read thread.
public sealed class Listing
{
    public IReadOnlyList<NodeItem> Items { get; set; } = [];
    public IReadOnlyList<Crumb> Crumbs { get; set; } = [];
    public bool CanWrite { get; set; }
    public bool CanModify { get; set; }
    /// False in a folder that another person shares with you: MEGA gives a public link only to
    /// the owner of an item.
    public bool IsOwner { get; set; } = true;
    public bool IsRubbish { get; set; }
    /// The folder is in the user's own Cloud Drive (not Backups, the Rubbish Bin or an incoming share).
    public bool IsCloudDrive { get; set; }
    public bool Missing { get; set; }
    public string? ErrorMessage { get; set; }

    /// Read and write access is enough for uploads and new folders. Rename, move and the
    /// Rubbish Bin need full access: MEGA refuses them with read and write access.
    public void SetAccess(int access)
    {
        CanWrite = access is ShareAccess.ReadWrite or ShareAccess.Full or ShareAccess.Owner;
        CanModify = access is ShareAccess.Full or ShareAccess.Owner;
        IsOwner = access == ShareAccess.Owner;
    }
}

/// Reads a place for a browser (tests replace the engine with one).
public delegate Task<Listing> ListingProvider(Location location, SortKey key, bool ascending);

/// Searches by name for a browser (tests replace the engine with one).
public delegate Task<IReadOnlyList<NodeItem>> SearchProvider(string term);

/// Navigation and contents for one browser (the main window, or an open folder link). It lives
/// on the UI thread: its awaits come back to it, and engine reads run on the engine queue.
public sealed partial class BrowserModel : ObservableObject
{
    private readonly MegaEngine? engine;
    private readonly MegaEngine.EngineKind kind;
    private readonly ListingProvider? listingProvider;
    private readonly SearchProvider? searchProvider;
    /// Keeps the view and sort of each place. Without it (a folder link), they stay with the
    /// window and are not saved.
    private readonly AppSettings? views;
    /// The sort of a place that has no saved sort.
    private readonly SortKey defaultSortKey;
    private readonly bool defaultAscending;

    private readonly List<Location> back = [];
    private readonly List<Location> forward = [];
    private HashSet<ulong> itemIds = [];
    private CancellationTokenSource? loadCancel, reloadCancel, searchCancel;
    private CancelToken? searchToken;
    private int loadSerial;
    /// The last engine change seen: a gap means that changes were merged before this one.
    private int changeSerial;
    /// Set while navigation clears the search: the navigation loads the place itself.
    private bool clearingSearch;
    private bool stopped;

    public string RootTitle { get; }

    [ObservableProperty] public partial Location Location { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<NodeItem> Items { get; private set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanGoUp), nameof(Title))]
    public partial IReadOnlyList<Crumb> Crumbs { get; private set; } = [];
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    /// The folder was deleted or moved away, and no other place could be shown.
    [ObservableProperty] public partial bool IsMissing { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpload))] public partial bool CanWrite { get; private set; }
    [ObservableProperty] public partial bool CanModify { get; private set; }
    [ObservableProperty] public partial bool IsOwner { get; private set; } = true;
    [ObservableProperty] public partial bool IsCloudDrive { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpload))] public partial bool IsRubbish { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpload), nameof(Title))] public partial bool IsSearching { get; private set; }
    [ObservableProperty] public partial IReadOnlySet<ulong> Selection { get; set; } = new HashSet<ulong>();
    /// Set by the New folder command (Ctrl+Shift+N).
    [ObservableProperty] public partial bool NewFolderRequested { get; set; }
    [ObservableProperty] public partial SortKey SortKey { get; private set; }
    [ObservableProperty] public partial bool Ascending { get; private set; }
    /// The view that the user chose for this place; null shows the default view.
    [ObservableProperty] public partial BrowserViewMode? ViewMode { get; private set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";

    public BrowserModel(MegaEngine engine, Location start, AppSettings? views = null, string rootTitle = "Cloud Drive",
                        SortKey sortKey = SortKey.Name, bool ascending = true,
                        ListingProvider? listingProvider = null, SearchProvider? searchProvider = null)
        : this(engine, engine.Kind, start, views, rootTitle, sortKey, ascending, listingProvider, searchProvider)
    {
    }

    /// Tests: a browser with no engine, for an engine of `kind`, that reads with the providers.
    internal BrowserModel(MegaEngine.EngineKind kind, Location start, ListingProvider listingProvider,
                          SearchProvider? searchProvider = null, AppSettings? views = null, string rootTitle = "Cloud Drive",
                          SortKey sortKey = SortKey.Name, bool ascending = true)
        : this(null, kind, start, views, rootTitle, sortKey, ascending, listingProvider, searchProvider)
    {
    }

    private BrowserModel(MegaEngine? engine, MegaEngine.EngineKind kind, Location start, AppSettings? views, string rootTitle,
                         SortKey sortKey, bool ascending, ListingProvider? listingProvider, SearchProvider? searchProvider)
    {
        this.engine = engine;
        this.kind = kind;
        this.views = views;
        this.listingProvider = listingProvider;
        this.searchProvider = searchProvider;
        RootTitle = rootTitle;
        Location = start;
        SortKey = defaultSortKey = sortKey;
        Ascending = defaultAscending = ascending;
        if (engine is not null)
        {
            changeSerial = engine.NodeChange.Serial;
            engine.PropertyChanged += OnEngineChanged;
        }
        RestoreView();
        Load();
    }

    public MegaEngine Engine => engine ?? throw new InvalidOperationException("This browser has no engine.");

    public void Stop()
    {
        stopped = true;
        loadSerial++;
        loadCancel?.Cancel();
        reloadCancel?.Cancel();
        searchCancel?.Cancel();
        searchToken?.Cancel();
        if (engine is not null) engine.PropertyChanged -= OnEngineChanged;
    }

    public bool CanGoBack => back.Count > 0;
    public bool CanGoForward => forward.Count > 0;
    public bool CanGoUp => Crumbs.Count > 1;
    public bool IsFolderLink => kind == MegaEngine.EngineKind.FolderLink;
    public bool RemembersViews => views is not null;
    /// Clean Up: your own Cloud Drive with full access, the same rule as "Move to Rubbish Bin".
    public bool CanCleanUp => kind == MegaEngine.EngineKind.Account && CanModify && IsCloudDrive && !IsRubbish && !IsSearching && CurrentFolder is not null;

    /// Uploads and new folders: a writable account folder, not the Rubbish Bin or search results.
    public bool CanUpload => kind == MegaEngine.EngineKind.Account && CanWrite && !IsRubbish && !IsSearching && CurrentFolder is not null;

    public string Title => IsSearching ? "Search" : Crumbs.Count > 0 ? Crumbs[^1].Title : RootTitle;

    /// Copy link and Manage link: only for items of your account that you own. A list such as
    /// Search can also show an item that another person shares with you: MEGA then refuses.
    public bool CanMakeLinks(IEnumerable<NodeItem> items)
        => kind == MegaEngine.EngineKind.Account && !IsRubbish && IsOwner && !items.Any(i => i.IsInShare);

    public IReadOnlyList<NodeItem> SelectedItems
    {
        get
        {
            var selection = Selection;
            if (selection.Count == 0) return [];
            return Items.Where(i => selection.Contains(i.Id)).ToList();
        }
    }

    public ulong? CurrentFolder => Location is Location.Folder folder ? folder.Handle : null;

    partial void OnLocationChanged(Location value)
    {
        OnPropertyChanged(nameof(CurrentFolder));
        OnPropertyChanged(nameof(CanUpload));
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!clearingSearch) ScheduleSearch();
    }

    // MARK: Navigation

    public void Go(Location target)
    {
        if (target == Location && !IsSearching) return;
        back.Add(Location);
        forward.Clear();
        Navigate(target);
    }

    public void GoBack()
    {
        if (back.Count == 0) return;
        var previous = back[^1];
        back.RemoveAt(back.Count - 1);
        forward.Add(Location);
        Navigate(previous);
    }

    public void GoForward()
    {
        if (forward.Count == 0) return;
        var next = forward[^1];
        forward.RemoveAt(forward.Count - 1);
        back.Add(Location);
        Navigate(next);
    }

    public void GoUp()
    {
        if (Crumbs.Count <= 1) return;
        Go(Crumbs[^2].Location);
    }

    /// Resets history, for a sidebar section change.
    public void Reset(Location target)
    {
        back.Clear();
        forward.Clear();
        Navigate(target);
    }

    private void Navigate(Location target)
    {
        Location = target;
        RestoreView();
        // The error of the place before is not an error of this one.
        ErrorMessage = null;
        Items = [];
        itemIds = [];
        Crumbs = [];
        CanWrite = false;
        IsCloudDrive = false;
        CanModify = false;
        IsRubbish = false;
        IsMissing = false;
        if (Selection.Count > 0) Selection = new HashSet<ulong>();
        if (SearchText.Length > 0)
        {
            clearingSearch = true;
            try { SearchText = ""; } finally { clearingSearch = false; }
        }
        IsSearching = false;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        Load();
    }

    // MARK: Loading

    public void SetSort(SortKey key, bool ascending)
    {
        if (key == SortKey && ascending == Ascending) return;
        SortKey = key;
        Ascending = ascending;
        SaveView();
        if (IsSearching) ScheduleSearch(immediately: true);
        else Load();
    }

    public void SetViewMode(BrowserViewMode mode)
    {
        if (mode == ViewMode) return;
        ViewMode = mode;
        SaveView();
    }

    /// The view and sort saved for this place, or the defaults.
    private void RestoreView()
    {
        if (views is null) return;
        var saved = views.GetFolderView(Location);
        ViewMode = saved?.Mode;
        SortKey = saved?.SortKey ?? defaultSortKey;
        Ascending = saved?.Ascending ?? defaultAscending;
    }

    private void SaveView() => views?.SetFolderView(new FolderView(ViewMode, SortKey, Ascending), Location);

    public void Reload()
    {
        if (IsSearching) ScheduleSearch(immediately: true);
        else Load();
    }

    private void Load()
    {
        if (stopped) return;
        loadCancel?.Cancel();
        CancelSearch();
        int serial = ++loadSerial;
        var cancel = loadCancel = new CancellationTokenSource();
        IsLoading = Items.Count == 0;
        LoadAsync(serial, Location, SortKey, Ascending, cancel.Token).Forget();
    }

    private async Task LoadAsync(int serial, Location target, SortKey key, bool ascending, CancellationToken cancellation)
    {
        // Later, as a task: the caller finishes first (a new browser can still set its selection).
        await Task.Yield();
        if (cancellation.IsCancellationRequested || serial != loadSerial) return;
        Listing listing;
        try
        {
            listing = listingProvider is not null ? await listingProvider(target, key, ascending)
                                                  : await ReadListing(Engine, target, key, ascending, RootTitle);
            // A listing that nobody waits for is not sorted.
            if (cancellation.IsCancellationRequested || serial != loadSerial) return;
            if (key.SortsInApp() || !EngineSorted(target))
            {
                var unsorted = listing.Items;
                listing.Items = await Task.Run(() => Sort(unsorted, key, ascending));
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            listing = new Listing { ErrorMessage = error.Message };
        }
        if (cancellation.IsCancellationRequested || serial != loadSerial) return;
        Apply(listing);
    }

    private void Apply(Listing listing)
    {
        ErrorMessage = listing.ErrorMessage;
        Items = listing.Items;
        itemIds = listing.Items.Select(i => i.Id).ToHashSet();
        Crumbs = listing.Crumbs;
        CanWrite = listing.CanWrite;
        IsCloudDrive = listing.IsCloudDrive;
        CanModify = listing.CanModify;
        IsOwner = listing.IsOwner;
        IsRubbish = listing.IsRubbish;
        KeepSelectionOfItems();
        IsLoading = false;
        if (listing.Missing && Location is Location.Folder && Crumbs.Count > 0 && Crumbs[0].Location != Location)
        {
            // The folder was deleted or moved away; go to the closest place that exists.
            Navigate(Crumbs[0].Location);
            return;
        }
        IsMissing = listing.Missing;
    }

    /// The selection keeps only items that are still listed.
    private void KeepSelectionOfItems()
    {
        var selection = Selection;
        if (selection.Count == 0 || selection.All(itemIds.Contains)) return;
        Selection = selection.Where(itemIds.Contains).ToHashSet();
    }

    private void OnEngineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MegaEngine.NodeChange) && engine is not null) Handle(engine.NodeChange);
    }

    /// Reloads only when the change touches what is on screen.
    public void Handle(NodeChange change)
    {
        if (stopped) return;
        // The view sees only the last of changes that arrive close together: after a gap, an
        // earlier change can be for this folder.
        bool missed = change.Serial != changeSerial + 1;
        changeSerial = change.Serial;
        bool relevant = Location switch
        {
            Location.Folder folder => change.Affects(folder.Handle) || itemIds.Overlaps(change.Handles)
                || Crumbs.Any(c => c.Location is Location.Folder f && change.Handles.Contains(f.Handle)),
            _ => true,
        };
        if (!relevant && !missed && !IsSearching) return;
        reloadCancel?.Cancel();
        var cancel = reloadCancel = new CancellationTokenSource();
        ReloadSoon(cancel.Token).Forget();
    }

    private async Task ReloadSoon(CancellationToken cancellation)
    {
        try { await Task.Delay(120, cancellation); }
        catch (OperationCanceledException) { return; }
        if (!cancellation.IsCancellationRequested && !stopped) Reload();
    }

    // MARK: Search

    private void CancelSearch()
    {
        searchCancel?.Cancel();
        searchToken?.Cancel();
    }

    private void ScheduleSearch(bool immediately = false)
    {
        if (stopped) return;
        CancelSearch();
        loadCancel?.Cancel();
        int serial = ++loadSerial;
        string term = SearchText.Trim();
        if (term.Length == 0)
        {
            IsSearching = false;
            Load();
            return;
        }
        IsSearching = true;
        // With no items to show, the page says that it searches, not "No results".
        IsLoading = true;
        var cancel = searchCancel = new CancellationTokenSource();
        SearchAsync(serial, term, immediately, SortKey, Ascending, cancel.Token).Forget();
    }

    private async Task SearchAsync(int serial, string term, bool immediately, SortKey key, bool ascending, CancellationToken cancellation)
    {
        if (!immediately)
        {
            try { await Task.Delay(220, cancellation); }
            catch (OperationCanceledException) { return; }
        }
        else
        {
            await Task.Yield();
        }
        if (cancellation.IsCancellationRequested || serial != loadSerial) return;
        IReadOnlyList<NodeItem> results;
        string? failure = null;
        CancelToken? token = null;
        try
        {
            if (searchProvider is not null)
            {
                results = await searchProvider(term);
            }
            else
            {
                var source = Engine;
                token = searchToken = new CancelToken();
                ulong? folder = CurrentFolder;
                bool inFolderLink = IsFolderLink;
                // An order that the app makes itself: the engine does not sort the same list first.
                int order = key.SortsInApp() ? SortKeys.OrderNone : key.EngineOrder(ascending);
                var found = await EngineQueue.Run<IReadOnlyList<NodeItem>>(() =>
                {
                    ulong? parent = folder;
                    if (parent is null && inFolderLink && source.RootHandleNow is var root && root != Native.InvalidHandle) parent = root;
                    // No folder: the Cloud Drive, Backups and incoming shares (not the Rubbish Bin).
                    return source.SearchNow(term, parent, order, token);
                });
                // Not on the engine thread: other reads wait for it.
                bool sorts = key.SortsInApp() && !cancellation.IsCancellationRequested && !token.IsCancelled;
                results = sorts ? await Task.Run(() => Sort(found, key, ascending)) : found;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            results = [];
            failure = error.Message;
        }
        finally
        {
            // The search has returned: nothing reads the token now.
            if (token is not null)
            {
                if (searchToken == token) searchToken = null;
                token.Dispose();
            }
        }
        if (cancellation.IsCancellationRequested || token?.IsCancelled == true || serial != loadSerial) return;
        ErrorMessage = failure;
        Items = results;
        itemIds = results.Select(i => i.Id).ToHashSet();
        KeepSelectionOfItems();
        IsLoading = false;
    }

    // MARK: Engine reads

    private static bool EngineSorted(Location location) => location is Location.Folder or Location.PublicLinks or Location.OutgoingShares;

    /// Folders first, then by `key`; equal items by name, then by handle, so the order is strict
    /// and the same each time.
    public static IReadOnlyList<NodeItem> Sort(IEnumerable<NodeItem> items, SortKey key, bool ascending)
    {
        var sorted = items.ToArray();
        Array.Sort(sorted, (a, b) =>
        {
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            int comparison = key switch
            {
                SortKey.Name => NaturalCompare(a.Name, b.Name),
                SortKey.Size => a.Size.CompareTo(b.Size),
                SortKey.Modified => a.Modified.CompareTo(b.Modified),
                SortKey.Kind => string.Compare(a.KindTitle, b.KindTitle, StringComparison.CurrentCulture),
                _ => 0,
            };
            if (comparison == 0) comparison = NaturalCompare(a.Name, b.Name);
            if (comparison == 0) return a.Id.CompareTo(b.Id);
            return ascending ? comparison : -comparison;
        });
        return sorted;
    }

    /// Names in the order of File Explorer ("File 2" before "File 10").
    public static int NaturalCompare(string a, string b) => Math.Sign(StrCmpLogicalW(a, b));

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string a, string b);

    private static async Task<Listing> ReadListing(MegaEngine engine, Location location, SortKey key, bool ascending, string rootTitle)
    {
        // An order that the app makes itself: the engine does not sort the same list first.
        int order = key.SortsInApp() ? SortKeys.OrderNone : key.EngineOrder(ascending);
        return location switch
        {
            Location.Favourites => await Favourites(engine),
            Location.Recents => await Recents(engine),
            _ => await EngineQueue.Run(() => List(engine, location, order, rootTitle)),
        };
    }

    private static Listing List(MegaEngine engine, Location location, int order, string rootTitle)
    {
        var listing = new Listing();
        switch (location)
        {
            case Location.Folder folder:
                if (engine.ChildrenNow(folder.Handle, order) is not { } children)
                {
                    listing.Missing = true;
                    ulong root = engine.RootHandleNow;
                    if (root != Native.InvalidHandle) listing.Crumbs = [new Crumb(new Location.Folder(root), rootTitle)];
                    return listing;
                }
                listing.Items = children;
                var ancestors = engine.AncestorsNow(folder.Handle);
                listing.Crumbs = CrumbsOf(ancestors, engine.VaultHandleNow, rootTitle);
                listing.SetAccess(engine.AccessLevelNow(folder.Handle));
                listing.IsCloudDrive = ancestors.LastOrDefault()?.NodeType == Native.TypeRoot;
                listing.IsRubbish = ancestors.FirstOrDefault()?.NodeType == Native.TypeRubbish || engine.IsInRubbishNow(folder.Handle);
                break;
            case Location.IncomingShares:
                listing.Items = engine.InSharesNow();
                listing.Crumbs = [new Crumb(location, "Incoming shares")];
                listing.IsOwner = false;
                break;
            case Location.OutgoingShares:
                listing.Items = engine.OutSharesNow(order);
                listing.Crumbs = [new Crumb(location, "Outgoing shares")];
                break;
            case Location.PublicLinks:
                listing.Items = engine.PublicLinksNow(order);
                listing.Crumbs = [new Crumb(location, "Links")];
                break;
        }
        return listing;
    }

    /// The path of a folder, from its root (or from Incoming shares for a shared folder).
    /// `ancestors`: the folder first.
    private static List<Crumb> CrumbsOf(IReadOnlyList<NodeItem> ancestors, ulong vault, string rootTitle)
    {
        var result = new List<Crumb>();
        foreach (var node in ancestors)
        {
            string title = node.NodeType switch
            {
                Native.TypeRoot => rootTitle,
                Native.TypeRubbish => "Rubbish Bin",
                _ => node.Id == vault ? "Backups" : node.Name,
            };
            result.Add(new Crumb(new Location.Folder(node.Id), title));
            if (node.IsInShare)
            {
                result.Add(new Crumb(Location.Incoming, "Incoming shares"));
                break;
            }
        }
        result.Reverse();
        return result;
    }

    private static async Task<Listing> Favourites(MegaEngine engine)
    {
        var listing = new Listing { Crumbs = [new Crumb(Location.Favourite, "Favourites")] };
        ulong[] handles;
        try { handles = (await engine.Favourites()).Payload as ulong[] ?? []; }
        catch (Exception error) { listing.ErrorMessage = error.Message; return listing; }
        listing.Items = await EngineQueue.Run(() => engine.NodesNow(handles));
        return listing;
    }

    private static async Task<Listing> Recents(MegaEngine engine)
    {
        var listing = new Listing { Crumbs = [new Crumb(Location.Recent, "Recents")] };
        List<NodeItem> nodes;
        try { nodes = (await engine.RecentActions(30, 500)).Payload as List<NodeItem> ?? []; }
        catch (Exception error) { listing.ErrorMessage = error.Message; return listing; }
        var seen = new HashSet<ulong>();
        listing.Items = nodes.Where(n => seen.Add(n.Id)).OrderByDescending(n => n.Modified).ToList();
        return listing;
    }
}
