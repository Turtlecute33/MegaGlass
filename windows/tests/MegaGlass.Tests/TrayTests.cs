// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Tray;
using Xunit;

namespace MegaGlass.Tests;

/// The texts and the icon of the notification area (MenuBarIcon and MenuBarView of the macOS app).
public class TrayTests
{
    private static readonly TrayFacts Quiet = new(0, false, false, 0, 0, 0, 0, false, true);

    [Fact]
    public void StatusNamesTheMostUrgentState()
    {
        Assert.Equal("Up to date", TrayStatus.Status(Quiet));
        Assert.Equal("Logged out", TrayStatus.Status(Quiet with { SignedIn = false }));
        Assert.Equal("Syncing", TrayStatus.Status(Quiet with { Syncing = true }));
        Assert.Equal("3 transfers", TrayStatus.Status(Quiet with { Syncing = true, ActiveDownloads = 2, ActiveUploads = 1 }));
        Assert.Equal("Needs attention", TrayStatus.Status(Quiet with { Stalled = true, ActiveDownloads = 2 }));
        Assert.Equal("Sync stopped", TrayStatus.Status(Quiet with { StoppedSyncs = 1, Stalled = true }));
    }

    [Fact]
    public void IconShowsActivityAndAttention()
    {
        Assert.Equal(TrayIconState.Idle, TrayStatus.Icon(Quiet));
        Assert.Equal(TrayIconState.Busy, TrayStatus.Icon(Quiet with { ActiveUploads = 1 }));
        Assert.Equal(TrayIconState.Busy, TrayStatus.Icon(Quiet with { Syncing = true }));
        Assert.Equal(TrayIconState.Attention, TrayStatus.Icon(Quiet with { Syncing = true, Stalled = true }));
        Assert.Equal(TrayIconState.Attention, TrayStatus.Icon(Quiet with { StoppedSyncs = 2 }));
    }

    [Fact]
    public void TooltipSaysWhatIsHappening()
    {
        Assert.Equal("MegaGlass\nUp to date", TrayStatus.TooltipText(Quiet));
        string busy = TrayStatus.TooltipText(Quiet with { ActiveDownloads = 3, DownloadSpeed = 4_400_000, ActiveUploads = 1 });
        Assert.Equal($"MegaGlass\nDownloading 3 items, {Format.Speed(4_400_000)}\nUploading 1 item", busy);
        Assert.Equal("MegaGlass\nTransfers paused (2 items)", TrayStatus.TooltipText(Quiet with { ActiveDownloads = 2, Paused = true }));
        Assert.Equal("MegaGlass\nA sync or backup stopped\nSyncing", TrayStatus.TooltipText(Quiet with { StoppedSyncs = 1, Syncing = true }));
        string longest = TrayStatus.TooltipText(new TrayFacts(12, true, true, 123456, 654321, long.MaxValue, long.MaxValue, false, true));
        Assert.True(longest.Length <= 127);
    }

    [Fact]
    public void SyncSummaryCountsSyncsAndBackups()
    {
        Assert.Equal("1 sync or backup · up to date", TrayStatus.SyncSummary(1, 0, false, false));
        Assert.Equal("3 syncs and backups · 1 stopped", TrayStatus.SyncSummary(3, 1, true, true));
        Assert.Equal("2 syncs and backups · need attention", TrayStatus.SyncSummary(2, 0, true, true));
        Assert.Equal("2 syncs and backups · syncing", TrayStatus.SyncSummary(2, 0, false, true));
    }

    [Fact]
    public void BadgeIsDrawnInTheCornerOnly()
    {
        const int size = 32;
        var pixels = Enumerable.Repeat(0xFFD21F24u, size * size).ToArray();
        foreach (var state in new[] { TrayIconState.Busy, TrayIconState.Attention })
        {
            var badged = TrayIconImages.WithBadge(pixels, size, state);
            Assert.Equal(pixels[0], badged[0]);
            Assert.Equal(pixels[size / 4 * size + size / 4], badged[size / 4 * size + size / 4]);
            // The badge rim: opaque, in the badge colour (blue or amber), not the icon red.
            uint rim = badged[(size - 2) * size + (size - 11)];
            Assert.Equal(0xFFu, rim >> 24);
            Assert.NotEqual(pixels[0], rim);
        }
    }
}
