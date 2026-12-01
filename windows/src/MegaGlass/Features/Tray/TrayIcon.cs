// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Model;
using static MegaGlass.Features.Tray.TrayNative;

namespace MegaGlass.Features.Tray;

/// The icon in the notification area (the menu bar extra of the macOS app). A click opens the
/// status flyout, a right click the menu, a double click the main window. Its tooltip says what
/// is happening, and a badge shows activity or a sync that needs you.
///
/// The icon's window is a hidden top-level window, not a message-only one: only top-level windows
/// hear the "TaskbarCreated" broadcast after Explorer restarts. It belongs to the UI thread, so
/// its messages arrive there.
public sealed unsafe class TrayIcon : IDisposable
{
    private const string ClassName = "MegaGlass.NotificationIcon";
    private const uint CallbackMessage = WM_APP + 1;
    private const uint IconId = 1;
    private const int CommandOpen = 1, CommandPause = 2, CommandQuit = 3, CommandLock = 4;
    /// A click that hides the flyout (by taking its focus) must not open it again.
    private const long ReopenDelay = 400;

    private readonly AppModel app;
    private readonly Action showWindow;
    private readonly Action quit;
    /// With the app lock on: locks the app (it starts again).
    private readonly Action? lockNow;
    private readonly TrayStatus status;
    private readonly uint taskbarCreated;
    private GCHandle self;
    private nint window;
    private TrayIconImages? images;
    private TrayFlyoutWindow? flyout;
    private bool visible, added, disposed;
    private string shownTip = "";
    private nint shownIcon;
    private long lastDoubleClick = long.MinValue / 2, lastKeySelect = long.MinValue / 2;
    private int addAttempts;

    public TrayIcon(AppModel app, Action showWindow, Action quit, Action? lockNow = null)
    {
        this.app = app;
        this.showWindow = showWindow;
        this.quit = quit;
        this.lockNow = lockNow;
        status = new TrayStatus(app);
        status.PropertyChanged += OnStatusChanged;
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        CreateWindow();
    }

    private void CreateWindow()
    {
        nint instance = GetModuleHandleW(null);
        fixed (char* name = ClassName)
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                WndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc,
                Instance = instance,
                ClassName = (nint)name,
            };
            // A second registration (a second icon) fails with "class exists": the class is the same.
            RegisterClassExW(&windowClass);
        }
        self = GCHandle.Alloc(this);
        window = CreateWindowExW(WS_EX_TOOLWINDOW, ClassName, "MegaGlass notification icon", WS_POPUP,
                                 0, 0, 0, 0, 0, 0, instance, GCHandle.ToIntPtr(self));
        // A MegaGlass that runs as administrator still hears that Explorer restarted.
        if (window != 0 && taskbarCreated != 0) ChangeWindowMessageFilterEx(window, taskbarCreated, 1 /* MSGFLT_ALLOW */, 0);
    }

    /// Shows or removes the icon (Settings > Show the icon in the notification area).
    public void SetVisible(bool visible)
    {
        if (disposed) return;
        this.visible = visible;
        if (visible)
        {
            addAttempts = 0;
            Add();
        }
        else
        {
            flyout?.Hide();
            Remove();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        status.PropertyChanged -= OnStatusChanged;
        status.Dispose();
        Remove();
        flyout?.CloseForQuit();
        flyout = null;
        if (window != 0)
        {
            SetWindowLongPtrW(window, GWLP_USERDATA, 0);
            DestroyWindow(window);
            window = 0;
        }
        if (self.IsAllocated) self.Free();
        images?.Dispose();
        images = null;
    }

    // MARK: Shell_NotifyIcon

    private NotifyIconData Data() => new() { Size = (uint)sizeof(NotifyIconData), Window = window, Id = IconId };

    private void Add()
    {
        if (disposed || !visible || added || window == 0) return;
        images ??= TrayIconImages.Create(IconSize());
        var data = Data();
        data.Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.CallbackMessage = CallbackMessage;
        data.Icon = images.For(status.IconState);
        SetTip(ref data, status.Tooltip);
        if (!Shell_NotifyIconW(NIM_ADD, &data))
        {
            // Explorer is not ready (the first seconds after you sign in). "TaskbarCreated" adds
            // the icon when Explorer starts; a busy Explorer gets a few more tries.
            RetryAdd();
            return;
        }
        data.Version = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, &data);
        added = true;
        shownIcon = data.Icon;
        shownTip = status.Tooltip;
    }

    private void RetryAdd()
    {
        if (++addAttempts > 10) return;
        _ = Task.Delay(TimeSpan.FromSeconds(3)).ContinueWith(_ => MainThread.Post(Add), TaskScheduler.Default);
    }

    private void Update()
    {
        if (!added || images is null) return;
        nint icon = images.For(status.IconState);
        string tip = status.Tooltip;
        if (icon == shownIcon && tip == shownTip) return;
        var data = Data();
        data.Flags = NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.Icon = icon;
        SetTip(ref data, tip);
        if (!Shell_NotifyIconW(NIM_MODIFY, &data))
        {
            // The icon is gone (Explorer restarted before its broadcast arrived): add it again.
            added = false;
            Add();
            return;
        }
        shownIcon = icon;
        shownTip = tip;
    }

    private void Remove()
    {
        if (!added) return;
        var data = Data();
        Shell_NotifyIconW(NIM_DELETE, &data);
        added = false;
    }

    private static void SetTip(ref NotifyIconData data, string text)
    {
        int length = Math.Min(text.Length, 127);
        fixed (char* tip = data.Tip)
        {
            text.AsSpan(0, length).CopyTo(new Span<char>(tip, 128));
            tip[length] = '\0';
        }
    }

    /// The small icon size at the DPI of the primary monitor, where the taskbar draws it.
    private int IconSize()
    {
        uint dpi = window != 0 ? GetDpiForWindow(window) : 96;
        int size = GetSystemMetricsForDpi(SM_CXSMICON, dpi == 0 ? 96 : dpi);
        return size > 0 ? size : 16;
    }

    private void RebuildImages()
    {
        int size = IconSize();
        if (images?.Size == size) return;
        var old = images;
        images = TrayIconImages.Create(size);
        shownIcon = 0;
        Update();
        old?.Dispose();
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrayStatus.IconState) or nameof(TrayStatus.Tooltip)) Update();
    }

    // MARK: Window messages (UI thread)

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            // CREATESTRUCTW starts with lpCreateParams: the handle of this TrayIcon.
            if (message == WM_NCCREATE && lParam != 0) SetWindowLongPtrW(hwnd, GWLP_USERDATA, *(nint*)lParam);
            nint data = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
            if (data != 0 && GCHandle.FromIntPtr(data).Target is TrayIcon icon && icon.Handle(message, wParam, lParam) is { } result)
            {
                return result;
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Notification icon: {error}");
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private nint? Handle(uint message, nint wParam, nint lParam)
    {
        if (disposed) return null;
        if (message == CallbackMessage)
        {
            // NOTIFYICON_VERSION_4: the event in the low word of lParam, the anchor point in wParam.
            var anchor = new Point { X = (short)(wParam & 0xFFFF), Y = (short)((wParam >> 16) & 0xFFFF) };
            OnIconEvent((uint)(lParam & 0xFFFF), anchor);
            return 0;
        }
        if (message == taskbarCreated && taskbarCreated != 0)
        {
            // Explorer restarted: its icons are gone, and the DPI may have changed.
            added = false;
            RebuildImages();
            addAttempts = 0;
            Add();
            return 0;
        }
        if (message is WM_DPICHANGED or WM_DISPLAYCHANGE or WM_SETTINGCHANGE) RebuildImages();
        return null;
    }

    private void OnIconEvent(uint kind, Point anchor)
    {
        long now = Environment.TickCount64;
        switch (kind)
        {
            case NIN_SELECT:
                // The clicks of a double click also select: the window opens, not the flyout.
                if (now - lastDoubleClick < GetDoubleClickTime()) return;
                ToggleFlyout(anchor);
                break;
            case NIN_KEYSELECT:
                // Enter sends it twice.
                if (now - lastKeySelect < 300) return;
                lastKeySelect = now;
                ToggleFlyout(anchor);
                break;
            case WM_LBUTTONDBLCLK:
                lastDoubleClick = now;
                OpenMain();
                break;
            case WM_CONTEXTMENU:
                flyout?.Hide();
                ShowMenu(anchor);
                break;
        }
    }

    private void ToggleFlyout(Point anchor)
    {
        flyout ??= new TrayFlyoutWindow(status, OpenMain, () => app.Transfers.TogglePauseAll(), Quit);
        if (flyout.IsOpen)
        {
            flyout.Hide();
            return;
        }
        if (Environment.TickCount64 - flyout.HiddenAt < ReopenDelay) return;
        flyout.Open(IconRect(), anchor);
    }

    private Rect? IconRect()
    {
        var identifier = new NotifyIconIdentifier { Size = (uint)sizeof(NotifyIconIdentifier), Window = window, Id = IconId };
        Rect rect;
        return Shell_NotifyIconGetRect(&identifier, &rect) == 0 && rect.Width > 0 ? rect : null;
    }

    private void ShowMenu(Point anchor)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            var transfers = app.Transfers;
            AppendMenuW(menu, MF_STRING, CommandOpen, "Open MegaGlass");
            uint pauseFlags = MF_STRING | (transfers.HasActivity || transfers.IsPaused ? 0 : MF_GRAYED);
            AppendMenuW(menu, pauseFlags, CommandPause, transfers.IsPaused ? "Resume all transfers" : "Pause all transfers");
            if (lockNow is not null) AppendMenuW(menu, MF_STRING, CommandLock, "Lock MegaGlass");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CommandQuit, "Quit MegaGlass");
            // In bold: what a double click does.
            SetMenuDefaultItem(menu, CommandOpen, 0);
            // The menu closes on a click elsewhere only when its window is in the foreground.
            SetForegroundWindow(window);
            uint align = GetSystemMetrics(SM_MENUDROPALIGNMENT) != 0 ? TPM_RIGHTALIGN : TPM_LEFTALIGN;
            int command = TrackPopupMenuEx(menu, align | TPM_BOTTOMALIGN | TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                                           anchor.X, anchor.Y, window, 0);
            PostMessageW(window, WM_NULL, 0, 0);
            switch (command)
            {
                case CommandOpen: OpenMain(); break;
                case CommandPause: transfers.TogglePauseAll(); break;
                case CommandLock: lockNow?.Invoke(); break;
                case CommandQuit: Quit(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void OpenMain()
    {
        flyout?.Hide();
        showWindow();
    }

    private void Quit()
    {
        flyout?.Hide();
        quit();
    }
}
