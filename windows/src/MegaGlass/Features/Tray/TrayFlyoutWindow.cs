// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using static MegaGlass.Features.Tray.TrayNative;

namespace MegaGlass.Features.Tray;

/// The status flyout of the notification-area icon: a borderless, always-on-top acrylic window
/// next to the icon, as the flyouts of the Windows 11 taskbar. It hides when it loses the focus
/// and stays alive for the next click.
internal sealed unsafe partial class TrayFlyoutWindow : Window
{
    private const double WidthDip = 340;
    private const double MarginDip = 12;

    private readonly TrayStatus status;
    private readonly TrayFlyout content;
    private bool closing;
    private bool fitQueued;
    private Rect? iconRect;
    private Point anchor;

    public nint Handle { get; }
    public bool IsOpen { get; private set; }
    /// Environment.TickCount64 when it last hid.
    public long HiddenAt { get; private set; } = long.MinValue / 2;

    public TrayFlyoutWindow(TrayStatus status, Action openMain, Action togglePause, Action quit)
    {
        this.status = status;
        content = new TrayFlyout(status);
        content.OpenRequested += openMain;
        content.PauseRequested += togglePause;
        content.QuitRequested += quit;
        content.CloseRequested += Hide;
        content.Loaded += (_, _) => QueueFit();
        Content = content;
        Title = "MegaGlass status";
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SystemBackdrop = new DesktopAcrylicBackdrop();

        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &round, sizeof(int));

        Activated += OnActivated;
        AppWindow.Closing += (_, args) =>
        {
            // Alt+F4 hides it; only the app closes it.
            if (closing) return;
            args.Cancel = true;
            Hide();
        };
        status.PropertyChanged += OnStatusChanged;
        status.TopTransfers.CollectionChanged += (_, _) => QueueFit();
    }

    /// Opens next to the icon (`icon`), or at the point that the shell gave (`point`).
    public void Open(Rect? icon, Point point)
    {
        iconRect = icon;
        anchor = point;
        IsOpen = true;
        status.IsFlyoutOpen = true;
        Place();
        Activate();
        SetForegroundWindow(Handle);
        content.FocusFirst();
        QueueFit();
    }

    public void Hide()
    {
        if (!IsOpen) return;
        IsOpen = false;
        HiddenAt = Environment.TickCount64;
        status.IsFlyoutOpen = false;
        AppWindow.Hide();
    }

    public void CloseForQuit()
    {
        closing = true;
        status.PropertyChanged -= OnStatusChanged;
        Close();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) Hide();
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e) => QueueFit();

    /// Transfers that come and go change the height: the window follows after the layout.
    private void QueueFit()
    {
        if (!IsOpen || fitQueued) return;
        fitQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            fitQueued = false;
            if (IsOpen) Place();
        });
    }

    /// The height that the content wants. Before the first show the content may not measure yet:
    /// a typical height then, and the Loaded event fits the window again.
    private double ContentHeight()
    {
        try
        {
            content.Measure(new Windows.Foundation.Size(WidthDip, double.PositiveInfinity));
            double height = content.DesiredSize.Height;
            return height > 0 ? height : 320;
        }
        catch (Exception)
        {
            return 320;
        }
    }

    /// Puts the window in the work area of the icon's monitor, at the edge of the taskbar.
    private void Place(int attempt = 0)
    {
        var center = iconRect is { } rect ? new Point { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 } : anchor;
        if (iconRect is null && center.X == 0 && center.Y == 0)
        {
            Point cursor;
            if (GetCursorPos(&cursor)) center = cursor;
        }
        nint monitor = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (!GetMonitorInfoW(monitor, &info)) return;
        uint dpiX = 96, dpiY = 96;
        if (GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, &dpiX, &dpiY) != 0 || dpiX == 0) dpiX = GetDpiForWindow(Handle);
        double scale = (dpiX == 0 ? 96 : dpiX) / 96.0;

        var client = new SizeInt32((int)Math.Ceiling(WidthDip * scale), (int)Math.Ceiling(ContentHeight() * scale));
        if (AppWindow.ClientSize.Width != client.Width || AppWindow.ClientSize.Height != client.Height) AppWindow.ResizeClient(client);
        var size = AppWindow.Size;
        int margin = (int)Math.Round(MarginDip * scale);
        var work = info.Work;
        var screen = info.Monitor;
        int x, y;
        if (work.Top > screen.Top)
        {
            // The taskbar is at the top.
            x = center.X - size.Width / 2;
            y = work.Top + margin;
        }
        else if (work.Left > screen.Left)
        {
            x = work.Left + margin;
            y = center.Y - size.Height / 2;
        }
        else if (work.Right < screen.Right)
        {
            x = work.Right - margin - size.Width;
            y = center.Y - size.Height / 2;
        }
        else
        {
            // The taskbar is at the bottom, or it hides itself (then the icon tells the edge).
            bool top = work.Bottom == screen.Bottom && center.Y < (screen.Top + screen.Bottom) / 2;
            x = center.X - size.Width / 2;
            y = top ? work.Top + margin : work.Bottom - margin - size.Height;
        }
        x = Math.Max(work.Left + margin, Math.Min(x, work.Right - margin - size.Width));
        y = Math.Max(work.Top + margin, Math.Min(y, work.Bottom - margin - size.Height));
        if (AppWindow.Position.X != x || AppWindow.Position.Y != y) AppWindow.Move(new PointInt32(x, y));
        // Moving to a monitor with another scale resizes the window: place it again at that scale.
        if (attempt == 0 && GetDpiForWindow(Handle) is var now && now != 0 && now != dpiX) Place(1);
    }
}
