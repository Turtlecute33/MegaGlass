// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;

namespace MegaGlass.Features.Transfers;

/// All listed transfers of the account engine. Engine callbacks arrive on engine threads many
/// times per second; the feed merges them and the UI applies them at most ~6 times per second.
public sealed partial class TransferCenter : ObservableObject
{
    /// Finished transfers (and their retry entries) stay bounded during long use.
    public const int FinishedLimit = 500;

    private readonly MegaEngine? engine;
    private readonly Dictionary<int, TransferItem> byTag = [];
    private TransferFeed feed = new();
    private Action<TransferSnapshot>? listener;
    private Guid generation = Guid.NewGuid();
    private bool stopped;
    private bool pausePending;
    private bool flushScheduled;
    private bool clearedOldPreviews;
    private CancellationTokenSource? hideTimer;
    private bool moving;

    private AppSettings? limitsSource;
    private readonly Lock limitsLock = new();
    private Limits? pendingLimits;
    private bool limitsRunning;

    public ObservableCollection<TransferItem> Items { get; } = [];
    [ObservableProperty] public partial long DownloadSpeed { get; private set; }
    [ObservableProperty] public partial long UploadSpeed { get; private set; }
    [ObservableProperty] public partial bool IsPaused { get; private set; }
    /// Stays on for a few seconds after the last transfer, so the status does not blink between
    /// small files.
    [ObservableProperty] public partial bool ShowsActivity { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivity))]
    public partial int ActiveCount { get; private set; }

    [ObservableProperty] public partial int ActiveDownloadCount { get; private set; }
    [ObservableProperty] public partial int ActiveUploadCount { get; private set; }
    [ObservableProperty] public partial int FinishedCount { get; private set; }
    [ObservableProperty] public partial double OverallProgress { get; private set; }

    public MegaEngine Engine => engine ?? throw new InvalidOperationException("This transfer list has no engine.");
    public bool HasActivity => ActiveCount > 0;
    public Action<Exception>? OnError { get; set; }
    public Action<TransferItem>? OnFinished { get; set; }

    /// The items of the list came or went, or some finished: the sections must be rebuilt.
    /// Progress changes do not raise it (the items notify those).
    public event Action? ListChanged;

    public TransferCenter(MegaEngine engine) : this(engine, attach: true) { }

    private TransferCenter(MegaEngine? engine, bool attach)
    {
        this.engine = engine;
        if (attach) Attach();
    }

    /// A list with no engine, for tests: snapshots arrive only through Apply.
    internal static TransferCenter Detached() => new(null, attach: false);

    public IEnumerable<TransferItem> Active => Items.Where(i => !i.IsFinished);
    public IEnumerable<TransferItem> Finished => Items.Where(i => i.IsFinished);

    // MARK: Feed

    private void Attach()
    {
        if (engine is null) return;
        var feed = this.feed;
        var generation = this.generation;
        feed.OnDirty = () => MainThread.Post(() =>
        {
            if (stopped || this.generation != generation) return;
            ScheduleFlush();
        });
        listener = snapshot => Receive(feed, snapshot);
        engine.TransferEvent += listener;
    }

    private void Detach()
    {
        if (engine is not null && listener is not null) engine.TransferEvent -= listener;
        listener = null;
    }

    /// On an engine thread.
    private static void Receive(TransferFeed feed, TransferSnapshot snapshot)
    {
        // A file that you downloaded, alone or in a folder, gets the Mark of the Web before the
        // list shows it as done. Not marked: the files of syncs, the preview cache and streams.
        if (snapshot.Finished && snapshot.ErrorCode == MegaError.Ok && snapshot.IsUserDownload && snapshot.Path is { } path)
        {
            LocalFileSafety.MarkOfTheWeb(path);
        }
        feed.Record(snapshot);
    }

    public void Shutdown()
    {
        if (stopped) return;
        stopped = true;
        generation = Guid.NewGuid();
        hideTimer?.Cancel();
        Detach();
    }

    public void Reset()
    {
        Detach();
        generation = Guid.NewGuid();
        feed = new TransferFeed();
        byTag.Clear();
        Items.Clear();
        hideTimer?.Cancel();
        hideTimer = null;
        ShowsActivity = false;
        IsPaused = false;
        pausePending = false;
        DownloadSpeed = 0;
        UploadSpeed = 0;
        UpdateCounts();
        ListChanged?.Invoke();
        if (!stopped) Attach();
    }

    /// Picks up the transfers that the engine resumed from its cache after login.
    public async Task LoadExisting()
    {
        if (engine is not { } source || stopped) return;
        var generation = this.generation;
        // Preview downloads of the last run have no window now: the engine must not resume them
        // (quota, and decrypted files that nothing owns). Only once: later loads (an account
        // reload) can have live previews.
        bool clearPreviews = !clearedOldPreviews;
        clearedOldPreviews = true;
        var snapshots = await EngineQueue.Run(() =>
        {
            var transfers = source.TransfersNow();
            if (clearPreviews)
            {
                foreach (var transfer in transfers.Where(t => t.AppData == TransferSnapshot.PreviewTag)) source.CancelTransfer(transfer.Tag);
            }
            return transfers.Where(t => t.IsListed).ToList();
        });
        if (generation != this.generation || stopped) return;
        Apply(snapshots);
        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        if (stopped || flushScheduled) return;
        flushScheduled = true;
        var generation = this.generation;
        _ = Task.Delay(160).ContinueWith(_ => MainThread.Post(() =>
        {
            flushScheduled = false;
            if (stopped) return;
            if (generation != this.generation)
            {
                ScheduleFlush();
                return;
            }
            Flush().Forget();
        }), TaskScheduler.Default);
    }

    private async Task Flush()
    {
        var generation = this.generation;
        Apply(feed.Drain());
        // Paused, waiting and retrying transfers do not move: no polling for them (it costs
        // battery). The engine callbacks start the list again.
        bool moving = !IsPaused && this.moving;
        (long Down, long Up) speeds = (0, 0);
        if (moving && engine is { } source)
        {
            speeds = await EngineQueue.Run(() => (source.CurrentSpeedNow(upload: false), source.CurrentSpeedNow(upload: true)));
        }
        if (generation != this.generation || stopped) return;
        DownloadSpeed = moving ? speeds.Down : 0;
        UploadSpeed = moving ? speeds.Up : 0;
        if (ActiveCount > 0)
        {
            hideTimer?.Cancel();
            hideTimer = null;
            ShowsActivity = true;
            // Keeps the speed readout live while transfers move.
            if (moving) ScheduleFlush();
        }
        else if (ShowsActivity && hideTimer is null)
        {
            var timer = hideTimer = new CancellationTokenSource();
            _ = Task.Delay(TimeSpan.FromSeconds(3), timer.Token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                MainThread.Post(() =>
                {
                    if (hideTimer != timer) return;
                    ShowsActivity = ActiveCount > 0;
                    hideTimer = null;
                });
            }, TaskScheduler.Default);
        }
    }

    /// Applies merged snapshots on the UI thread.
    public void Apply(IReadOnlyList<TransferSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;
        bool changed = false;
        foreach (var snapshot in snapshots)
        {
            if (feed.IsRetired(snapshot.Tag)) continue;
            if (byTag.TryGetValue(snapshot.Tag, out var item))
            {
                bool wasFinished = item.IsFinished;
                item.Update(snapshot);
                if (!wasFinished && item.IsFinished)
                {
                    changed = true;
                    OnFinished?.Invoke(item);
                }
            }
            else
            {
                item = new TransferItem(snapshot);
                byTag[snapshot.Tag] = item;
                Items.Add(item);
                changed = true;
                if (item.IsFinished) OnFinished?.Invoke(item);
            }
        }
        // Keeps the history and the retry entries bounded during long-running sync and transfer use.
        int excess = Items.Count(i => i.IsFinished) - FinishedLimit;
        if (excess > 0)
        {
            foreach (var old in Items.Where(i => i.IsFinished).Take(excess).ToList()) Forget(old);
        }
        UpdateCounts();
        if (changed || excess > 0) ListChanged?.Invoke();
    }

    private void UpdateCounts()
    {
        int downloads = 0, uploads = 0, finished = 0;
        double total = 0, done = 0;
        bool moving = false;
        foreach (var item in Items)
        {
            if (item.IsFinished)
            {
                finished++;
                continue;
            }
            if (item.IsDownload) downloads++;
            else uploads++;
            // Doubles: the sum of many large sizes does not overflow.
            total += Math.Max(0, item.TotalBytes);
            done += Math.Max(0, item.TransferredBytes);
            if (item.State is TransferState.Active or TransferState.Completing) moving = true;
        }
        this.moving = moving;
        ActiveDownloadCount = downloads;
        ActiveUploadCount = uploads;
        ActiveCount = downloads + uploads;
        FinishedCount = finished;
        OverallProgress = total > 0 ? Math.Min(1, done / total) : 0;
    }

    // MARK: Actions

    public void TogglePauseAll() => TogglePauseAllAsync().Forget();

    private async Task TogglePauseAllAsync()
    {
        if (pausePending || stopped || engine is not { } source) return;
        pausePending = true;
        var generation = this.generation;
        bool pause = !IsPaused;
        try
        {
            await source.PauseAll(pause);
            if (generation != this.generation || stopped) return;
            IsPaused = pause;
            // The speeds go to zero, or the list polls them again.
            ScheduleFlush();
        }
        catch (Exception error)
        {
            if (generation == this.generation) OnError?.Invoke(error);
        }
        finally
        {
            if (generation == this.generation) pausePending = false;
        }
    }

    public void Pause(TransferItem item, bool pause)
    {
        if (!item.CanPause) return;
        engine?.PauseTransfer(item.Id, pause);
    }

    public void Cancel(TransferItem item) => engine?.CancelTransfer(item.Id);

    /// Only the transfers in the list: open previews keep their downloads.
    /// The transfers that run now. Cancel all asks about these and then cancels only these: a
    /// transfer that starts while it asks goes on.
    public IReadOnlyList<int> ActiveTags() => Items.Where(i => !i.IsFinished).Select(i => i.Id).ToList();

    public void CancelAll(IReadOnlyList<int> tags)
    {
        var chosen = tags.ToHashSet();
        foreach (var item in Items.Where(i => !i.IsFinished && chosen.Contains(i.Id))) engine?.CancelTransfer(item.Id);
    }

    public void MoveToTop(TransferItem item)
    {
        if (engine is not { } source || !item.CanPause) return;
        int tag = item.Id;
        // It takes the engine lock: not on the UI thread.
        EngineQueue.Run(() => source.MoveTransferToFirstNow(tag)).Forget();
    }

    public void Retry(TransferItem item)
    {
        if (engine is not { } source || stopped || !item.CanRetry) return;
        int tag = item.Id;
        // The engine keeps the failed transfer for the retry: the list forgets only its row.
        RemoveRow(item);
        UpdateCounts();
        ListChanged?.Invoke();
        RetryAsync(source, tag, generation).Forget();
    }

    private async Task RetryAsync(MegaEngine source, int tag, Guid generation)
    {
        // The retry reads nodes with the engine lock: not on the UI thread. The new transfer
        // arrives through the engine events, with a new tag.
        bool started = await EngineQueue.Run(() => source.RetryTransferNow(tag));
        if (!started && generation == this.generation && !stopped)
        {
            OnError?.Invoke(new MegaFailure(MegaError.NoEnt, "This transfer can no longer be retried. Start it again."));
        }
    }

    public void Remove(TransferItem item)
    {
        Forget(item);
        UpdateCounts();
        ListChanged?.Invoke();
    }

    public void ClearFinished()
    {
        var finished = Items.Where(i => i.IsFinished).ToList();
        if (finished.Count == 0) return;
        foreach (var item in finished)
        {
            byTag.Remove(item.Id);
            feed.Forget(item.Id);
            engine?.ForgetFailedTransfer(item.Id);
        }
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].IsFinished) Items.RemoveAt(i);
        }
        UpdateCounts();
        ListChanged?.Invoke();
    }

    private void Forget(TransferItem item)
    {
        RemoveRow(item);
        engine?.ForgetFailedTransfer(item.Id);
    }

    private void RemoveRow(TransferItem item)
    {
        byTag.Remove(item.Id);
        Items.Remove(item);
        feed.Forget(item.Id);
    }

    /// Opens File Explorer at a finished download.
    public async Task Reveal(TransferItem item)
    {
        if (!item.IsDownload || item.Path is not { } path) return;
        try
        {
            await ShellFolders.ShowInFolder(path);
        }
        catch (Exception error)
        {
            OnError?.Invoke(error);
        }
    }

    // MARK: Limits

    private readonly record struct Limits(int Downloads, int Uploads, long DownloadBytes, long UploadBytes);

    /// Applies the connection and speed settings now, and again when they change.
    public void ApplyLimits(AppSettings settings)
    {
        if (!ReferenceEquals(limitsSource, settings))
        {
            if (limitsSource is not null) limitsSource.PropertyChanged -= OnLimitsChanged;
            limitsSource = settings;
            settings.PropertyChanged += OnLimitsChanged;
        }
        if (engine is not { } source) return;
        var limits = new Limits(Math.Clamp(settings.DownloadConnections, 1, 32), Math.Clamp(settings.UploadConnections, 1, 32),
                                BytesPerSecond(settings.DownloadLimitKB), BytesPerSecond(settings.UploadLimitKB));
        // The setters take the engine lock: not on the UI thread. One worker at a time, and it
        // takes the newest values: the last setting that you made is the one the engine keeps.
        lock (limitsLock)
        {
            pendingLimits = limits;
            if (limitsRunning) return;
            limitsRunning = true;
        }
        EngineQueue.Run(() =>
        {
            while (true)
            {
                Limits next;
                lock (limitsLock)
                {
                    if (pendingLimits is not { } value)
                    {
                        limitsRunning = false;
                        return;
                    }
                    next = value;
                    pendingLimits = null;
                }
                source.SetLimitsNow(next.Downloads, next.Uploads, next.DownloadBytes, next.UploadBytes);
            }
        }).Forget();
    }

    private void OnLimitsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is AppSettings settings && e.PropertyName is nameof(AppSettings.DownloadConnections) or nameof(AppSettings.UploadConnections)
                or nameof(AppSettings.DownloadLimitKB) or nameof(AppSettings.UploadLimitKB))
        {
            ApplyLimits(settings);
        }
    }

    public static long BytesPerSecond(int kilobytes) => Math.Max(0, kilobytes) * 1024L;
}
