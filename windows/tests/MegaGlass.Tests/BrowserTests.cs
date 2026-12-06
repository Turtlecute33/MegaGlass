// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using Windows.Foundation;
using Xunit;

namespace MegaGlass.Tests;

/// Runs a test on one thread, as the UI thread runs the app: the awaits of the test and of the
/// models come back to it.
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();

    public override void Post(SendOrPostCallback callback, object? state)
    {
        // Work that arrives after the test ended is dropped.
        try { queue.Add((callback, state)); } catch (InvalidOperationException) { }
    }

    public override void Send(SendOrPostCallback callback, object? state) => throw new NotSupportedException();

    public override SynchronizationContext CreateCopy() => this;

    public static void Run(Func<Task> test, int timeoutSeconds = 30)
    {
        var previous = Current;
        var context = new UiThread();
        SetSynchronizationContext(context);
        try
        {
            var task = test();
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!task.IsCompleted)
            {
                if (context.queue.TryTake(out var work, 20)) work.Callback(work.State);
                if (DateTime.UtcNow > deadline) throw new TimeoutException("The test did not finish.");
            }
            context.queue.CompleteAdding();
            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    /// True when `condition` holds within three seconds.
    public static async Task<bool> Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }
}

/// Listings that finish when the test says so.
internal sealed class ControlledListings
{
    private readonly Dictionary<Location, TaskCompletionSource<Listing>> gates = [];
    public HashSet<Location> Calls { get; } = [];

    public Task<Listing> List(Location location)
    {
        Calls.Add(location);
        return Gate(location).Task;
    }

    public void Finish(Location location, Listing listing) => Gate(location).TrySetResult(listing);

    private TaskCompletionSource<Listing> Gate(Location location)
    {
        if (!gates.TryGetValue(location, out var gate))
        {
            gate = new TaskCompletionSource<Listing>(TaskCreationOptions.RunContinuationsAsynchronously);
            gates[location] = gate;
        }
        return gate;
    }
}

public class BrowserTests
{
    private static Task<Listing> Listed(Listing listing) => Task.FromResult(listing);

    [Fact]
    public void ActionsSkipItemsInsideAnotherSelectedFolder()
    {
        // 1 (root) > 2 (folder) > 3 (folder) > 4 (file); 5 is in the root; 6 is in folder 3.
        var parent = new Dictionary<ulong, ulong> { [2] = 1, [3] = 2, [4] = 3, [5] = 1, [6] = 3 };
        IEnumerable<ulong> Parents(ulong handle)
        {
            while (parent.TryGetValue(handle, out handle)) yield return handle;
        }
        Assert.Equal([2UL, 5UL], MegaGlass.Model.AppModel.WithoutNested([4, 2, 6, 5], Parents));
        Assert.Equal([3UL, 5UL], MegaGlass.Model.AppModel.WithoutNested([3, 4, 5, 6], Parents));
        Assert.Equal([4UL, 6UL], MegaGlass.Model.AppModel.WithoutNested([4, 6], Parents));
        Assert.Empty(MegaGlass.Model.AppModel.WithoutNested([], Parents));
    }

    [Fact]
    public void RapidNavigationRejectsLateListing() => UiThread.Run(async () =>
    {
        var source = new ControlledListings();
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (location, _, _) => source.List(location));
        Assert.True(await UiThread.Eventually(() => source.Calls.Contains(new Location.Folder(1))));
        model.Go(new Location.Folder(2));
        Assert.False(model.CanWrite);
        Assert.Empty(model.Selection);
        source.Finish(new Location.Folder(2), new Listing { Items = [NodeItem.Make(2, "New")] });
        Assert.True(await UiThread.Eventually(() => model.Items.FirstOrDefault()?.Id == 2));
        source.Finish(new Location.Folder(1), new Listing { Items = [NodeItem.Make(1, "Stale")], CanWrite = true });
        await Task.Delay(50);
        Assert.Equal([2UL], model.Items.Select(i => i.Id));
        Assert.False(model.CanWrite);
        Assert.True(model.CanGoBack);
        model.Stop();
    });

    [Fact]
    public void SearchCannotBeOverwrittenByFolderLoad() => UiThread.Run(async () =>
    {
        var source = new ControlledListings();
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (location, _, _) => source.List(location),
                                     _ => Task.FromResult<IReadOnlyList<NodeItem>>([NodeItem.Make(8, "Found")]));
        Assert.True(await UiThread.Eventually(() => source.Calls.Contains(new Location.Folder(1))));
        model.SearchText = "Found";
        Assert.True(await UiThread.Eventually(() => model.Items.FirstOrDefault()?.Id == 8));
        source.Finish(new Location.Folder(1), new Listing { Items = [NodeItem.Make(1, "Stale")] });
        await Task.Delay(50);
        Assert.True(model.IsSearching);
        Assert.Equal([8UL], model.Items.Select(i => i.Id));
        model.Stop();
    });

    [Fact]
    public void FailedListingIsVisibleAndEmptyListingClearsSelection() => UiThread.Run(async () =>
    {
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, Location.Favourite,
                                     (_, _, _) => Listed(new Listing { ErrorMessage = "Offline" }));
        Assert.True(await UiThread.Eventually(() => model.ErrorMessage == "Offline"));
        Assert.False(model.IsLoading);
        model.Stop();
        var empty = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (_, _, _) => Listed(new Listing()));
        empty.Selection = new HashSet<ulong> { 99 };
        Assert.True(await UiThread.Eventually(() => !empty.IsLoading));
        Assert.Empty(empty.Selection);
        empty.Stop();
    });

    [Fact]
    public void MergedEngineChangesReloadTheVisibleFolder() => UiThread.Run(async () =>
    {
        int count = 0;
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (_, _, _) =>
        {
            count++;
            return Listed(new Listing { Items = [NodeItem.Make(1, "Fixture")] });
        });
        Assert.True(await UiThread.Eventually(() => count == 1 && !model.IsLoading));
        // The next change, for another folder: nothing to reload.
        model.Handle(new NodeChange(1, new HashSet<ulong> { 99 }, new HashSet<ulong> { 100 }, false));
        await Task.Delay(300);
        Assert.Equal(1, count);
        // A gap: the change for this folder (serial 2) was merged into serial 3.
        model.Handle(new NodeChange(3, new HashSet<ulong> { 99 }, new HashSet<ulong> { 101 }, false));
        Assert.True(await UiThread.Eventually(() => count == 2));
        model.Stop();
    });

    [Fact]
    public void RubbishBinIsNotAnUploadTarget() => UiThread.Run(async () =>
    {
        var rubbish = new BrowserModel(MegaEngine.EngineKind.Account, new Location.Folder(1),
                                       (_, _, _) => Listed(new Listing { CanWrite = true, IsRubbish = true }));
        Assert.True(await UiThread.Eventually(() => !rubbish.IsLoading && rubbish.CanWrite));
        Assert.False(rubbish.CanUpload);
        rubbish.Stop();
        var folder = new BrowserModel(MegaEngine.EngineKind.Account, new Location.Folder(2),
                                      (_, _, _) => Listed(new Listing { CanWrite = true }));
        Assert.True(await UiThread.Eventually(() => !folder.IsLoading && folder.CanWrite));
        Assert.True(folder.CanUpload);
        folder.Stop();
    });

    [Fact]
    public void ReadWriteAccessCanUploadButNotModify() => UiThread.Run(async () =>
    {
        var listing = new Listing();
        listing.SetAccess(ShareAccess.Read);
        Assert.True(!listing.CanWrite && !listing.CanModify);
        listing.SetAccess(ShareAccess.ReadWrite);
        Assert.True(listing.CanWrite && !listing.CanModify);
        listing.SetAccess(ShareAccess.Full);
        Assert.True(listing.CanWrite && listing.CanModify && !listing.IsOwner);
        listing.SetAccess(ShareAccess.Owner);
        Assert.True(listing.CanWrite && listing.CanModify && listing.IsOwner);

        var shared = new Listing();
        shared.SetAccess(ShareAccess.ReadWrite);
        var share = new BrowserModel(MegaEngine.EngineKind.Account, new Location.Folder(3), (_, _, _) => Listed(shared));
        Assert.True(await UiThread.Eventually(() => !share.IsLoading && share.CanWrite));
        Assert.True(share.CanUpload);
        Assert.False(share.CanModify);
        // MEGA refuses a public link in a folder that another person shares with you.
        Assert.False(share.CanMakeLinks([]));
        share.Stop();
    });

    [Fact]
    public void LargeFolderSortIsStrictAndDeterministic()
    {
        var items = Enumerable.Range(0, 10_000).Select(i => NodeItem.Make((ulong)i, "Same", size: i % 3)).ToList();
        foreach (var key in Enum.GetValues<SortKey>())
        {
            var sorted = BrowserModel.Sort(items.AsEnumerable().Reverse(), key, ascending: false);
            Assert.Equal(items.Count, sorted.Count);
            Assert.Equal(items.Count, sorted.Select(i => i.Id).Distinct().Count());
            Assert.Equal(sorted, BrowserModel.Sort(sorted, key, ascending: false));
            var pair = new[] { NodeItem.Make(1, "A"), NodeItem.Make(2, "B") };
            Assert.Equal([2UL, 1UL], BrowserModel.Sort(pair, SortKey.Name, ascending: false).Select(i => i.Id));
        }
        var folder = NodeItem.Make(11, "Z", isFolder: true);
        Assert.Equal(folder, BrowserModel.Sort([items[0], folder], SortKey.Name, ascending: false)[0]);
    }

    [Fact]
    public void NamesSortAsInFileExplorer()
    {
        var items = new[] { NodeItem.Make(1, "File 10"), NodeItem.Make(2, "file 2"), NodeItem.Make(3, "File 1") };
        Assert.Equal([3UL, 2UL, 1UL], BrowserModel.Sort(items, SortKey.Name, ascending: true).Select(i => i.Id));
    }

    [Fact]
    public void DateSortOrdersFoldersByTheirShownDate() => UiThread.Run(async () =>
    {
        // In engine order for Date modified: folders by name, then files by date.
        var listing = new Listing
        {
            Items =
            [
                NodeItem.Make(1, "A", isFolder: true, modified: DateTimeOffset.FromUnixTimeSeconds(300)),
                NodeItem.Make(2, "B", isFolder: true, modified: DateTimeOffset.FromUnixTimeSeconds(100)),
                NodeItem.Make(3, "C", isFolder: true, modified: DateTimeOffset.FromUnixTimeSeconds(200)),
                NodeItem.Make(4, "f", size: 1, modified: DateTimeOffset.FromUnixTimeSeconds(50)),
            ],
        };
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (_, _, _) => Listed(listing),
                                     sortKey: SortKey.Modified, ascending: true);
        Assert.True(await UiThread.Eventually(() => model.Items.Select(i => i.Id).SequenceEqual([2UL, 3UL, 1UL, 4UL])));
        model.SetSort(SortKey.Modified, ascending: false);
        Assert.True(await UiThread.Eventually(() => model.Items.Select(i => i.Id).SequenceEqual([1UL, 3UL, 2UL, 4UL])));
        model.Stop();
    });

    [Fact]
    public void EachPlaceKeepsItsViewAndSortAcrossLaunches() => UiThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string file = Path.Combine(folder, "settings.json");
            var settings = new AppSettings(file);
            var model = new BrowserModel(MegaEngine.EngineKind.Account, new Location.Folder(1), (_, _, _) => Listed(new Listing()), views: settings);
            model.SetSort(SortKey.Size, ascending: false);
            model.SetViewMode(BrowserViewMode.Grid);
            model.Go(new Location.Folder(2));
            Assert.True(model.SortKey == SortKey.Name && model.Ascending);
            Assert.Equal(settings.ViewMode, settings.ViewModeOf(model));
            model.SetSort(SortKey.Modified, ascending: true);
            model.GoBack();
            Assert.True(model.SortKey == SortKey.Size && !model.Ascending);
            Assert.Equal(BrowserViewMode.Grid, settings.ViewModeOf(model));
            model.Stop();

            // The next launch reads the same choices.
            var next = new AppSettings(file);
            Assert.Equal(new FolderView(BrowserViewMode.Grid, SortKey.Size, false), next.GetFolderView(new Location.Folder(1)));
            Assert.Equal(new FolderView(null, SortKey.Modified, true), next.GetFolderView(new Location.Folder(2)));
            Assert.Null(next.GetFolderView(Location.Incoming));
            next.ClearFolderViews();
            Assert.Null(new AppSettings(file).GetFolderView(new Location.Folder(1)));

            // A folder link keeps its view only in the window: it changes the default view.
            var link = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (_, _, _) => Listed(new Listing()));
            next.SetViewMode(BrowserViewMode.Grid, link);
            Assert.True(next.ViewMode == BrowserViewMode.Grid && link.ViewMode is null);
            link.Stop();
            Assert.Null(FolderView.Parse("grid weight up"));
            Assert.Equal(new FolderView(null, SortKey.Kind, false), FolderView.Parse("default kind desc"));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void NavigationClearsTheSearchWithoutASecondLoad() => UiThread.Run(async () =>
    {
        int loads = 0;
        var model = new BrowserModel(MegaEngine.EngineKind.FolderLink, new Location.Folder(1), (_, _, _) =>
        {
            loads++;
            return Listed(new Listing { Items = [NodeItem.Make(5, "Child", isFolder: true)] });
        }, _ => Task.FromResult<IReadOnlyList<NodeItem>>([]));
        Assert.True(await UiThread.Eventually(() => loads == 1 && !model.IsLoading));
        model.SearchText = "x";
        Assert.True(await UiThread.Eventually(() => model.IsSearching && model.Items.Count == 0));
        // Going to the shown place while searching shows it again.
        model.Go(new Location.Folder(1));
        Assert.False(model.IsSearching);
        Assert.Equal("", model.SearchText);
        Assert.True(await UiThread.Eventually(() => model.Items.Count == 1));
        Assert.Equal(2, loads);
        model.Stop();
    });

    // MARK: The list keeps its containers on a reload

    private static List<ulong> Ids(IEnumerable<NodeItem> items) => items.Select(i => i.Id).ToList();

    [Fact]
    public void ReloadChangesOnlyWhatChanged()
    {
        var shown = new ObservableCollection<NodeItem>([NodeItem.Make(1, "a"), NodeItem.Make(2, "b"), NodeItem.Make(3, "c")]);
        var events = 0;
        shown.CollectionChanged += (_, _) => events++;
        var renamed = NodeItem.Make(3, "c2");
        Assert.True(ItemsDiff.Apply(shown, [NodeItem.Make(1, "a"), renamed, NodeItem.Make(4, "d")]));
        Assert.Equal([1UL, 3UL, 4UL], Ids(shown));
        Assert.Equal("c2", shown[1].Name);
        // Remove 2, replace 3, insert 4.
        Assert.Equal(3, events);
        // A new order replaces the list.
        Assert.False(ItemsDiff.Apply(shown, [NodeItem.Make(4, "d"), NodeItem.Make(1, "a")]));
        // Another place replaces it too.
        Assert.False(ItemsDiff.Apply(shown, []));
    }

    // MARK: Drag selection and typing

    [Fact]
    public void DragSelectionTouchesRowsAndCells()
    {
        // The list: rows of 32 with 4 between them.
        var rows = new ItemsLayout(0, 0, 500, 32, 500, 36, 1);
        Assert.Equal([1, 2], rows.Hits(new Rect(new Point(10, 40), new Point(20, 100)), 10));
        // From below the last row, upwards.
        Assert.Equal([8, 9], rows.Hits(new Rect(new Point(10, 400), new Point(20, 300)), 10));
        // Between two rows: none.
        Assert.Empty(rows.Hits(new Rect(new Point(10, 33), new Point(20, 35)), 10));

        // The grid: cells of 100 × 150, 104 × 154 apart, 4 in a row, 10 items.
        var cells = new ItemsLayout(0, 0, 100, 150, 104, 154, 4);
        Assert.Equal([0, 1, 2, 4, 5, 6], cells.Hits(new Rect(new Point(50, 50), new Point(260, 200)), 10));
        Assert.Empty(cells.Hits(new Rect(new Point(101, 0), new Point(103, 10)), 10));
        // The last row has 2 items.
        Assert.Equal([8, 9], cells.Hits(new Rect(new Point(0, 310), new Point(400, 320)), 10));
        Assert.Empty(cells.Hits(new Rect(new Point(0, 0), new Point(400, 400)), 0));
    }

    [Fact]
    public void TypingFindsTheNextName()
    {
        NodeItem[] items = [NodeItem.Make(1, "Alpha"), NodeItem.Make(2, "beta"), NodeItem.Make(3, "Bravo"), NodeItem.Make(4, "charlie"), NodeItem.Make(5, "Beta 2")];
        Assert.Equal(1, TypeAhead.Find(items, "b", -1));
        // The same letter again goes to the next name with it, and wraps.
        Assert.Equal(2, TypeAhead.Find(items, "b", 1));
        Assert.Equal(4, TypeAhead.Find(items, "bb", 2));
        Assert.Equal(1, TypeAhead.Find(items, "b", 4));
        // More letters search from the focused item.
        Assert.Equal(1, TypeAhead.Find(items, "bet", 1));
        Assert.Equal(4, TypeAhead.Find(items, "bet", 2));
        Assert.Equal(0, TypeAhead.Find(items, "ALP", 3));
        Assert.Null(TypeAhead.Find(items, "x", 0));
        Assert.Null(TypeAhead.Find(items, "bx", 0));
        Assert.Null(TypeAhead.Find([], "a", -1));
    }

    // MARK: Link dialog

    [Fact]
    public void PasswordProtectionNeverFallsBackToPlaintext()
    {
        const string plain = "https://mega.nz/file/fixture#fixtureKey";
        Assert.Empty(LinkPresentation.Lines([plain], [], usePassword: true, separateKey: false));
        Assert.Equal(["protected-fixture"], LinkPresentation.Lines([plain], ["protected-fixture"], usePassword: true, separateKey: true));
        Assert.Equal(["https://mega.nz/file/fixture", "Key: fixtureKey"], LinkPresentation.Lines([plain], [], usePassword: false, separateKey: true));
    }

    [Fact]
    public void SeparateKeyCopiesHaveNoKeyInTheLink()
    {
        string[] links = ["https://mega.nz/file/abc#key1", "https://mega.nz/folder/def#key2"];
        Assert.Equal(["https://mega.nz/file/abc", "https://mega.nz/folder/def"], LinkPresentation.WithoutKeys(links));
        Assert.Equal(["key1", "key2"], LinkPresentation.Keys(links));
    }

    // MARK: With the engine

    [Fact]
    [Trait("Category", "Engine")]
    public void EngineBrowserShowsAMissingFolderAndSearches() => UiThread.Run(async () =>
    {
        string root = Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("MEGAGLASS_TEST_DATA", root);
        var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, Guid.NewGuid().ToString(), root, 1, Path.Combine(root, "thumbnails"));
        try
        {
            // A folder link that is not open has no nodes: the folder is missing, with no place to go.
            var model = new BrowserModel(engine, new Location.Folder(1));
            Assert.True(await UiThread.Eventually(() => !model.IsLoading && model.IsMissing));
            Assert.Empty(model.Items);
            Assert.Empty(model.Crumbs);
            Assert.False(model.CanUpload);
            model.SearchText = "fixture";
            Assert.True(await UiThread.Eventually(() => model.IsSearching && !model.IsLoading));
            await Task.Delay(400);
            Assert.Null(model.ErrorMessage);
            Assert.Empty(model.Items);
            model.Stop();
        }
        finally
        {
            await engine.Destroy();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    });
}
