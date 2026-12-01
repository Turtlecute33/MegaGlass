// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;
using Microsoft.UI.Dispatching;
using static MegaGlass.Features.Tray.TrayNative;

namespace MegaGlass.Features.Security;

/// The automatic lock, while the app is unlocked: when Windows locks the session, another user
/// takes the screen or the PC goes to sleep, and after a time with no input. Both follow the
/// settings. A hidden top-level window gets the messages on the UI thread, as the notification
/// icon does: only top-level windows get the power broadcast.
internal sealed unsafe partial class AutoLock : IDisposable
{
    private const string ClassName = "MegaGlass.AutoLock";
    private const uint WM_POWERBROADCAST = 0x0218, WM_WTSSESSION_CHANGE = 0x02B1;
    private const int PBT_APMSUSPEND = 0x4;
    private const int WTS_CONSOLE_DISCONNECT = 0x2, WTS_REMOTE_DISCONNECT = 0x4, WTS_SESSION_LOCK = 0x7;
    private const uint NOTIFY_FOR_THIS_SESSION = 0;

    private readonly AppSettings settings;
    private readonly Action lockNow;
    private readonly DispatcherQueueTimer idleTimer;
    private GCHandle self;
    private nint window;
    private bool registered, disposed;

    public AutoLock(AppSettings settings, Action lockNow)
    {
        this.settings = settings;
        this.lockNow = lockNow;
        CreateWindow();
        idleTimer = MainThread.Queue.CreateTimer();
        idleTimer.Interval = TimeSpan.FromSeconds(30);
        idleTimer.Tick += (_, _) => CheckIdle();
        idleTimer.Start();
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
            RegisterClassExW(&windowClass);
        }
        self = GCHandle.Alloc(this);
        window = CreateWindowExW(WS_EX_TOOLWINDOW, ClassName, "MegaGlass automatic lock", WS_POPUP,
                                 0, 0, 0, 0, 0, 0, instance, GCHandle.ToIntPtr(self));
        if (window != 0) registered = WTSRegisterSessionNotification(window, NOTIFY_FOR_THIS_SESSION);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        idleTimer.Stop();
        if (window != 0)
        {
            if (registered) WTSUnRegisterSessionNotification(window);
            SetWindowLongPtrW(window, GWLP_USERDATA, 0);
            DestroyWindow(window);
            window = 0;
        }
        if (self.IsAllocated) self.Free();
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            // CREATESTRUCTW starts with lpCreateParams: the handle of this AutoLock.
            if (message == WM_NCCREATE && lParam != 0) SetWindowLongPtrW(hwnd, GWLP_USERDATA, *(nint*)lParam);
            nint data = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
            if (data != 0 && GCHandle.FromIntPtr(data).Target is AutoLock owner) owner.Handle(message, wParam);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Automatic lock: {error}");
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void Handle(uint message, nint wParam)
    {
        if (disposed || !settings.LockOnSleep) return;
        bool session = message == WM_WTSSESSION_CHANGE
                       && (wParam == WTS_SESSION_LOCK || wParam == WTS_CONSOLE_DISCONNECT || wParam == WTS_REMOTE_DISCONNECT);
        bool sleep = message == WM_POWERBROADCAST && wParam == PBT_APMSUSPEND;
        // Later: the lock ends the process, and the window message must return first.
        if (session || sleep) MainThread.Post(Request);
    }

    private void CheckIdle()
    {
        int minutes = settings.AutoLockMinutes;
        if (disposed || minutes <= 0) return;
        var info = new LastInputInfo { Size = (uint)sizeof(LastInputInfo) };
        if (!GetLastInputInfo(&info)) return;
        // The last input of this session, not only of this app. The tick count goes back to 0
        // after 49.7 days; the difference stays correct.
        uint idle = unchecked((uint)Environment.TickCount - info.Time);
        if (idle >= (uint)minutes * 60_000u) Request();
    }

    private void Request()
    {
        if (disposed || Vault.Shared.State != VaultState.Unlocked) return;
        lockNow();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(LastInputInfo* info);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint window, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint window);
}
