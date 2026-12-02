// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;
using Microsoft.UI.Dispatching;
using static MegaGlass.Features.Tray.TrayNative;

namespace MegaGlass.Features.Security;

/// What Windows tells the app about the session and the power. A hidden top-level window gets
/// the messages on the UI thread, as the notification icon does: only top-level windows get the
/// power broadcast and the end of the session.
///
/// - The automatic lock, while the app is unlocked (`locks`): when Windows locks the session or
///   another user takes the screen, and after a time with no input. Both follow the settings.
/// - Sleep and hibernation, while the app is unlocked: the app locks at once, on the thread of
///   the message. Windows gives an app about 2 seconds, then the PC sleeps; a hibernation writes
///   the memory to the disk, and the keys must not be in it.
/// - Sign-out, restart and shutdown, with or without the app lock: Windows ends the app with no
///   quit, so the decrypted files of this run are removed here.
internal sealed unsafe partial class AutoLock : IDisposable
{
    private const string ClassName = "MegaGlass.AutoLock";
    private const uint WM_ENDSESSION = 0x0016, WM_POWERBROADCAST = 0x0218, WM_WTSSESSION_CHANGE = 0x02B1;
    private const int PBT_APMSUSPEND = 0x4;
    private const int WTS_CONSOLE_DISCONNECT = 0x2, WTS_REMOTE_DISCONNECT = 0x4, WTS_SESSION_LOCK = 0x7;
    private const uint NOTIFY_FOR_THIS_SESSION = 0;
    private static readonly TimeSpan IdleCheck = TimeSpan.FromSeconds(30), PendingCheck = TimeSpan.FromSeconds(1);

    private readonly AppSettings settings;
    private readonly bool locks;
    private readonly Func<bool> lockNow;
    private readonly Action lockAtOnce;
    private readonly Action sessionEnds;
    private readonly DispatcherQueueTimer idleTimer;
    private GCHandle self;
    private nint window;
    private bool registered, disposed;
    /// A lock that waits for a change of the password or of the lock to end.
    private bool pending;

    /// `locks`: the app lock is on. `lockNow` returns false when the lock must wait (a change of
    /// the password or of the lock runs). `lockAtOnce` and `sessionEnds` do not return before
    /// the work is done: the PC sleeps, or Windows ends the app, right after them.
    public AutoLock(AppSettings settings, bool locks, Func<bool> lockNow, Action lockAtOnce, Action sessionEnds)
    {
        this.settings = settings;
        this.locks = locks;
        this.lockNow = lockNow;
        this.lockAtOnce = lockAtOnce;
        this.sessionEnds = sessionEnds;
        CreateWindow();
        idleTimer = MainThread.Queue.CreateTimer();
        idleTimer.Interval = IdleCheck;
        idleTimer.Tick += (_, _) => CheckIdle();
        if (locks) idleTimer.Start();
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
        if (window != 0 && locks) registered = WTSRegisterSessionNotification(window, NOTIFY_FOR_THIS_SESSION);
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
        if (disposed) return;
        if (message == WM_ENDSESSION)
        {
            // wParam is false when another app stopped the end of the session.
            if (wParam != 0) sessionEnds();
            return;
        }
        if (!settings.LockOnSleep) return;
        if (message == WM_POWERBROADCAST && wParam == PBT_APMSUSPEND)
        {
            // The state of the lock now, not at the start of the app: the lock can be turned on
            // in this run, and the PC can sleep before the app starts again.
            // Not later: the PC sleeps before a posted call runs to its end.
            if (Vault.Shared.State == VaultState.Unlocked) lockAtOnce();
            return;
        }
        if (!locks) return;
        bool session = message == WM_WTSSESSION_CHANGE
                       && (wParam == WTS_SESSION_LOCK || wParam == WTS_CONSOLE_DISCONNECT || wParam == WTS_REMOTE_DISCONNECT);
        // Later: the lock ends the process, and the window message must return first.
        if (session) MainThread.Post(Request);
    }

    private void CheckIdle()
    {
        if (disposed) return;
        // Right after the sign-in to Windows the session service can refuse the window: without
        // this, the app would never lock with the screen in this run.
        if (locks && !registered && window != 0) registered = WTSRegisterSessionNotification(window, NOTIFY_FOR_THIS_SESSION);
        if (pending)
        {
            Request();
            return;
        }
        int minutes = settings.AutoLockMinutes;
        if (minutes <= 0) return;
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
        // Not in the middle of a change of the password or of the lock: right after it.
        bool waits = !lockNow();
        if (waits == pending || disposed) return;
        pending = waits;
        idleTimer.Stop();
        idleTimer.Interval = waits ? PendingCheck : IdleCheck;
        idleTimer.Start();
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
