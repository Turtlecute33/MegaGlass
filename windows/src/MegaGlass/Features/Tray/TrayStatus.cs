// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Transfers;
using MegaGlass.Model;

namespace MegaGlass.Features.Tray;

public enum TrayIconState { Idle, Busy, Attention }

/// What the notification-area icon and its status flyout tell: the transfers, the syncs and the
/// account. The values follow the app at most a few times per second.
public sealed partial class TrayStatus : ObservableObject, IDisposable
{
    /// The status flyout lists the first few active transfers.
    public const int ShownTransfers = 4;

    private readonly AppModel app;
    private bool scheduled;
    private bool disposed;

    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string Tooltip { get; private set; } = "MegaGlass";
    [ObservableProperty] public partial TrayIconState IconState { get; private set; }
    [ObservableProperty] public partial bool ShowsTransfers { get; private set; }
    [ObservableProperty] public partial string DownloadSpeedText { get; private set; } = "";
    [ObservableProperty] public partial string UploadSpeedText { get; private set; } = "";
    [ObservableProperty] public partial double DownloadSpeedOpacity { get; private set; } = 0.4;
    [ObservableProperty] public partial double UploadSpeedOpacity { get; private set; } = 0.4;
    [ObservableProperty] public partial string MoreText { get; private set; } = "";
    [ObservableProperty] public partial bool ShowsMore { get; private set; }
    [ObservableProperty] public partial bool ShowsSyncs { get; private set; }
    [ObservableProperty] public partial string SyncText { get; private set; } = "";
    [ObservableProperty] public partial bool ShowsStorage { get; private set; }
    [ObservableProperty] public partial double StorageFraction { get; private set; }
    [ObservableProperty] public partial string StorageText { get; private set; } = "";
    [ObservableProperty] public partial bool ShowsPauseButton { get; private set; }
    [ObservableProperty] public partial string PauseButtonText { get; private set; } = "Pause";
    /// The first active transfers, while the flyout is open.
    public ObservableCollection<TransferItem> TopTransfers { get; } = [];

    /// The flyout is on screen: it needs the transfer rows too.
    public bool IsFlyoutOpen
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value) Refresh();
            else TopTransfers.Clear();
        }
    }

    public TrayStatus(AppModel app)
    {
        this.app = app;
        app.Transfers.PropertyChanged += OnChanged;
        app.Syncs.PropertyChanged += OnChanged;
        app.Syncs.Syncs.CollectionChanged += OnSyncsChanged;
        app.Session.PropertyChanged += OnChanged;
        app.Transfers.ListChanged += Schedule;
        Refresh();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        app.Transfers.PropertyChanged -= OnChanged;
        app.Syncs.PropertyChanged -= OnChanged;
        app.Syncs.Syncs.CollectionChanged -= OnSyncsChanged;
        app.Session.PropertyChanged -= OnChanged;
        app.Transfers.ListChanged -= Schedule;
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Schedule();

    private void OnSyncsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Schedule();

    /// Many changes in a burst (each transfer flush changes several values) become one refresh.
    private void Schedule()
    {
        if (scheduled || disposed) return;
        scheduled = true;
        _ = Task.Delay(IsFlyoutOpen ? 200 : 600).ContinueWith(_ => MainThread.Post(() =>
        {
            scheduled = false;
            if (!disposed) Refresh();
        }), TaskScheduler.Default);
    }

    public void Refresh()
    {
        var transfers = app.Transfers;
        var syncs = app.Syncs;
        var facts = new TrayFacts(syncs.StoppedCount, syncs.IsStalled, syncs.IsSyncing, transfers.ActiveDownloadCount,
                                  transfers.ActiveUploadCount, transfers.DownloadSpeed, transfers.UploadSpeed, transfers.IsPaused,
                                  app.Session.IsSignedIn);
        StatusText = Status(facts);
        Tooltip = TooltipText(facts);
        IconState = Icon(facts);

        bool active = transfers.HasActivity;
        ShowsTransfers = active;
        DownloadSpeedText = Format.Speed(transfers.DownloadSpeed);
        UploadSpeedText = Format.Speed(transfers.UploadSpeed);
        DownloadSpeedOpacity = transfers.DownloadSpeed > 0 ? 1 : 0.4;
        UploadSpeedOpacity = transfers.UploadSpeed > 0 ? 1 : 0.4;
        int more = transfers.ActiveCount - ShownTransfers;
        ShowsMore = more > 0;
        MoreText = more > 0 ? $"and {more} more" : "";
        if (IsFlyoutOpen) ListSync.Apply(TopTransfers, transfers.Items.Where(i => !i.IsFinished).Take(ShownTransfers).ToList());

        ShowsSyncs = syncs.Syncs.Count > 0;
        SyncText = SyncSummary(syncs.Syncs.Count, syncs.StoppedCount, syncs.IsStalled, syncs.IsSyncing);

        if (app.Session.IsSignedIn && app.Session.Account is { } account)
        {
            ShowsStorage = true;
            StorageFraction = account.StorageFraction;
            StorageText = $"{Format.Bytes(account.StorageUsed)} of {Format.Bytes(account.StorageMax)}";
        }
        else
        {
            ShowsStorage = false;
        }

        ShowsPauseButton = active || transfers.IsPaused;
        PauseButtonText = transfers.IsPaused ? "Resume" : "Pause";
    }

    // MARK: Texts

    /// The state of the app in a few words, for the top of the flyout.
    public static string Status(TrayFacts facts)
    {
        if (facts.StoppedSyncs > 0) return "Sync stopped";
        if (facts.Stalled) return "Needs attention";
        int transfers = facts.ActiveDownloads + facts.ActiveUploads;
        if (transfers > 0) return transfers == 1 ? "1 transfer" : $"{transfers} transfers";
        if (facts.Syncing) return "Syncing";
        return facts.SignedIn ? "Up to date" : "Logged out";
    }

    public static string SyncSummary(int count, int stopped, bool stalled, bool syncing)
    {
        string syncs = count == 1 ? "1 sync or backup" : $"{count} syncs and backups";
        string state = stopped > 0 ? $"{stopped} stopped" : stalled ? "need attention" : syncing ? "syncing" : "up to date";
        return $"{syncs} · {state}";
    }

    public static TrayIconState Icon(TrayFacts facts)
    {
        if (facts.StoppedSyncs > 0 || facts.Stalled) return TrayIconState.Attention;
        if (facts.ActiveDownloads + facts.ActiveUploads > 0 || facts.Syncing) return TrayIconState.Busy;
        return TrayIconState.Idle;
    }

    /// The tooltip of the icon says what is happening: "Downloading 3 items, 4.2 MB/s".
    /// The notification area shows up to 127 characters.
    public static string TooltipText(TrayFacts facts)
    {
        var lines = new List<string> { "MegaGlass" };
        if (facts.StoppedSyncs > 0) lines.Add(facts.StoppedSyncs == 1 ? "A sync or backup stopped" : $"{facts.StoppedSyncs} syncs or backups stopped");
        else if (facts.Stalled) lines.Add("Some sync items need your attention");
        int transfers = facts.ActiveDownloads + facts.ActiveUploads;
        if (transfers > 0)
        {
            if (facts.Paused)
            {
                lines.Add($"Transfers paused ({Items(transfers)})");
            }
            else
            {
                if (facts.ActiveDownloads > 0) lines.Add(Moving("Downloading", facts.ActiveDownloads, facts.DownloadSpeed));
                if (facts.ActiveUploads > 0) lines.Add(Moving("Uploading", facts.ActiveUploads, facts.UploadSpeed));
            }
        }
        if (facts.Syncing && transfers == 0) lines.Add("Syncing");
        if (lines.Count == 1) lines.Add(facts.SignedIn ? "Up to date" : "Logged out");
        string text = string.Join("\n", lines);
        return text.Length <= 127 ? text : text[..126] + "…";
    }

    private static string Moving(string verb, int count, long speed)
        => speed > 0 ? $"{verb} {Items(count)}, {Format.Speed(speed)}" : $"{verb} {Items(count)}";

    private static string Items(int count) => count == 1 ? "1 item" : $"{count} items";
}

/// The values that the tray texts and the icon come from.
public readonly record struct TrayFacts(int StoppedSyncs, bool Stalled, bool Syncing, int ActiveDownloads, int ActiveUploads,
                                        long DownloadSpeed, long UploadSpeed, bool Paused, bool SignedIn);
