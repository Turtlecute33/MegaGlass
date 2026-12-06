// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using MegaGlass.Engine;
using MegaGlass.Features.Transfers;
using Xunit;

namespace MegaGlass.Tests;

public class TransferTests
{
    /// A snapshot as the engine sends it for a listed transfer (the defaults of the Swift fixture).
    internal static TransferSnapshot Snapshot(int tag, bool isDownload = true, string name = "Item", long totalBytes = 100,
                                              long transferredBytes = 0, int state = TransferState.Active,
                                              string? errorMessage = null, bool finished = false)
        => new()
        {
            Tag = tag,
            IsDownload = isDownload,
            Name = name,
            ParentHandle = ulong.MaxValue,
            TotalBytes = totalBytes,
            TransferredBytes = transferredBytes,
            State = state,
            ErrorMessage = errorMessage,
            Finished = finished,
        };

    [Fact]
    public void TerminalStateRejectsLateAndRepeatedCallbacks()
    {
        var item = new TransferItem(Snapshot(1, errorMessage: "Retrying"));
        item.Update(Snapshot(1, transferredBytes: 50));
        Assert.Null(item.ErrorMessage);
        item.Update(Snapshot(1, transferredBytes: 100, state: TransferState.Complete, finished: true));
        var date = item.FinishedAt;
        item.Update(Snapshot(1, transferredBytes: 20));
        item.Update(Snapshot(1, state: TransferState.Failed, errorMessage: "Late failure", finished: true));
        Assert.Equal(TransferState.Complete, item.State);
        Assert.Equal(100, item.TransferredBytes);
        Assert.Equal(date, item.FinishedAt);
        Assert.Equal("Downloaded", item.StatusText);
    }

    [Theory]
    [InlineData(TransferState.Failed)]
    [InlineData(TransferState.Cancelled)]
    public void FailuresNeverAppearComplete(int state)
    {
        var item = new TransferItem(Snapshot(1, state: state, errorMessage: "Fixture failure", finished: true));
        Assert.True(item.IsFinished);
        Assert.NotEqual(TransferState.Complete, item.State);
        Assert.NotEqual("Downloaded", item.StatusText);
        Assert.False(item.CanReveal);
    }

    [Fact]
    public void MultiTransferProgressDoesNotOverflowAndResetIsComplete()
    {
        var center = TransferCenter.Detached();
        ProgressAndReset(center);
    }

    /// The same, with the account engine attached (the native engine must load).
    [Fact]
    [Trait("Category", "Engine")]
    public async Task MultiTransferProgressWithAnEngine()
    {
        string root = Path.Combine(Path.GetTempPath(), "megaglass-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var engine = new MegaEngine(MegaEngine.EngineKind.FolderLink, Guid.NewGuid().ToString(), root, 1, Path.Combine(root, "thumbnails"));
        try
        {
            var center = new TransferCenter(engine);
            // A new engine has no transfers to resume.
            await center.LoadExisting();
            Assert.Empty(center.Items);
            ProgressAndReset(center);
        }
        finally
        {
            await engine.Destroy();
            AppPaths.RemoveAll(root);
        }
    }

    private static void ProgressAndReset(TransferCenter center)
    {
        int finishes = 0;
        center.OnFinished = _ => finishes++;
        center.Apply(
        [
            Snapshot(1, totalBytes: long.MaxValue, transferredBytes: long.MaxValue / 2),
            Snapshot(2, isDownload: false, totalBytes: long.MaxValue, transferredBytes: long.MaxValue / 2),
        ]);
        Assert.True(Math.Abs(center.OverallProgress - 0.5) < 0.001);
        Assert.Equal(2, center.ActiveCount);
        Assert.Equal(1, center.ActiveDownloadCount);
        Assert.Equal(1, center.ActiveUploadCount);
        center.Apply([Snapshot(1, state: TransferState.Failed, errorMessage: "Offline", finished: true)]);
        center.Apply([Snapshot(1, state: TransferState.Complete, finished: true)]);
        Assert.Equal(1, finishes);
        Assert.Equal(TransferState.Failed, center.Items[0].State);
        center.Reset();
        Assert.Empty(center.Items);
        Assert.Equal(0, center.ActiveCount);
        Assert.False(center.HasActivity);
        Assert.Equal(0, center.OverallProgress);
        center.Shutdown();
    }

    [Fact]
    public void CancelAllNamesOnlyTheTransfersThatRunWhenItAsks()
    {
        var center = TransferCenter.Detached();
        center.Apply([Snapshot(1), Snapshot(2, isDownload: false), Snapshot(3, state: TransferState.Complete, finished: true)]);
        var tags = center.ActiveTags();
        // A transfer that starts while the dialog asks is not in the list.
        center.Apply([Snapshot(4)]);
        Assert.Equal([1, 2], tags.Order());
        Assert.Equal(3, center.ActiveCount);
        center.CancelAll(tags);
        center.Shutdown();
    }

    [Fact]
    public void ClearedTransfersCannotBeResurrectedByQueuedProgress()
    {
        var feed = new TransferFeed();
        feed.Enqueue(Snapshot(5, state: TransferState.Complete, finished: true));
        feed.Enqueue(Snapshot(5, transferredBytes: 10));
        Assert.True(feed.Drain().Single().Finished);
        feed.Forget(5);
        feed.Enqueue(Snapshot(5, transferredBytes: 10));
        Assert.Empty(feed.Drain());
    }

    [Fact]
    public void SpeedLimitsAreClampedWithoutOverflow()
    {
        Assert.Equal(0, TransferCenter.BytesPerSecond(-1));
        Assert.Equal(5120, TransferCenter.BytesPerSecond(5));
        Assert.True(TransferCenter.BytesPerSecond(int.MaxValue) > 0);
    }

    // MARK: Windows port

    [Fact]
    public void OnlyTransfersThatYouStartedAreListed()
    {
        var feed = new TransferFeed();
        feed.Record(Snapshot(1) with { FolderTransferTag = 7 });
        feed.Record(Snapshot(2) with { IsStreaming = true });
        feed.Record(Snapshot(3) with { AppData = TransferSnapshot.PreviewTag });
        feed.Record(Snapshot(4) with { IsSync = true });
        feed.Record(Snapshot(5));
        Assert.Equal(new[] { 5 }, feed.Drain().Select(s => s.Tag));
    }

    [Fact]
    public void FeedKeepsTheNewestSnapshotInArrivalOrder()
    {
        var feed = new TransferFeed();
        int dirty = 0;
        feed.OnDirty = () => dirty++;
        feed.Enqueue(Snapshot(2, transferredBytes: 1));
        feed.Enqueue(Snapshot(1, transferredBytes: 1));
        feed.Enqueue(Snapshot(2, transferredBytes: 9));
        var drained = feed.Drain();
        Assert.Equal(new[] { 2, 1 }, drained.Select(s => s.Tag));
        Assert.Equal(9, drained[0].TransferredBytes);
        // One wake-up for each batch, not for each callback.
        Assert.Equal(1, dirty);
    }

    [Fact]
    public void RemovedAndClearedItemsStayGone()
    {
        var center = TransferCenter.Detached();
        int changes = 0;
        center.ListChanged += () => changes++;
        center.Apply([Snapshot(1), Snapshot(2, state: TransferState.Complete, finished: true), Snapshot(3, state: TransferState.Failed, finished: true)]);
        Assert.Equal(1, changes);
        Assert.Equal(2, center.FinishedCount);
        center.Remove(center.Items.First(i => i.Id == 1));
        center.ClearFinished();
        Assert.Empty(center.Items);
        // Late callbacks of the removed transfers do not bring them back.
        center.Apply([Snapshot(1, transferredBytes: 50), Snapshot(3, state: TransferState.Failed, finished: true)]);
        Assert.Empty(center.Items);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void FinishedHistoryIsBounded()
    {
        var center = TransferCenter.Detached();
        center.Apply(Enumerable.Range(1, TransferCenter.FinishedLimit + 20)
                               .Select(tag => Snapshot(tag, state: TransferState.Complete, finished: true)).ToList());
        Assert.Equal(TransferCenter.FinishedLimit, center.Items.Count);
        // The oldest go first.
        Assert.Equal(21, center.Items[0].Id);
    }

    [Fact]
    public void StatusTextFollowsTheState()
    {
        Assert.Equal("Waiting", new TransferItem(Snapshot(1, state: TransferState.Queued)).StatusText);
        Assert.Equal("Paused", new TransferItem(Snapshot(1, state: TransferState.Paused)).StatusText);
        Assert.Equal("Retrying: Busy", new TransferItem(Snapshot(1, state: TransferState.Retrying, errorMessage: "Busy")).StatusText);
        Assert.Equal("Uploaded", new TransferItem(Snapshot(1, isDownload: false, state: TransferState.Complete, finished: true)).StatusText);
        Assert.Equal("Offline", new TransferItem(Snapshot(1, state: TransferState.Failed, errorMessage: "Offline", finished: true)).StatusText);
        Assert.Equal("Scanning", new TransferItem(Snapshot(1) with { Stage = TransferState.StageScan }).StatusText);
        Assert.EndsWith(" left", new TransferItem(Snapshot(1) with { Speed = 10 }).StatusText);
        var folder = new TransferItem(Snapshot(1) with { IsFolder = true });
        Assert.False(folder.CanPause);
        Assert.True(folder.CanCancel);
    }

    [Fact]
    public void ListSyncKeepsRowsAndOrder()
    {
        object a = "a", b = "b", c = "c", d = "d";
        var target = new ObservableCollection<object> { a, b, c };
        int resets = 0;
        target.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++; };
        ListSync.Apply(target, [d, a, c]);
        Assert.Equal(new[] { d, a, c }, target);
        ListSync.Apply(target, [c, a]);
        Assert.Equal(new[] { c, a }, target);
        ListSync.Apply(target, []);
        Assert.Empty(target);
        Assert.Equal(0, resets);
    }

    /// A transfer that finishes goes from the top of the active rows to below them: the list
    /// changes twice, and the rows between keep their place (no move for each of them).
    [Fact]
    public void ListSyncMovesOneItemDownWithTwoChanges()
    {
        var items = Enumerable.Range(0, 200).Select(i => (object)$"item {i}").ToList();
        var target = new ObservableCollection<object>(items);
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        target.CollectionChanged += (_, e) => changes.Add(e.Action);
        var desired = items.Skip(1).Take(149).Append(items[0]).Concat(items.Skip(150)).ToList();
        ListSync.Apply(target, desired);
        Assert.Equal(desired, target);
        Assert.Equal(2, changes.Count);
        Assert.DoesNotContain(System.Collections.Specialized.NotifyCollectionChangedAction.Move, changes);
        Assert.DoesNotContain(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, changes);
    }

    [Fact]
    public void ListSyncReachesAnyOrder()
    {
        var random = new Random(7);
        var pool = Enumerable.Range(0, 40).Select(i => (object)$"item {i}").ToList();
        var target = new ObservableCollection<object>();
        for (int round = 0; round < 300; round++)
        {
            var desired = pool.Where(_ => random.Next(3) > 0).OrderBy(_ => random.Next()).ToList();
            ListSync.Apply(target, desired);
            Assert.Equal(desired, target);
        }
    }
}
