// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace MegaGlass;

public static partial class Program
{
    /// One MegaGlass at a time: a second copy would run a second engine on the same account
    /// folder, databases and caches. Links that start a second copy go to the first one.
    private const string InstanceKey = "app.megaglass.main";
    private static Mutex? instanceMutex;

    [STAThread]
    public static int Main(string[] args)
    {
        // A crash must not leave a copy of the memory on disk: a Windows crash dump (LocalDumps)
        // holds the session, the keys of the app lock and the file names. Windows makes no dump
        // and shows no error dialog for a process with this mode.
        SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!ClaimInstance(relaunch: args.Contains(Features.Security.Relaunch.Argument))) return 0;
        Application.Start(callback =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }

    /// `relaunch`: the app lock started this copy while the old copy quits. This copy waits for
    /// the old one (up to 15 s) and does not give it the launch: the old copy must end, so that its
    /// keys leave the memory. When it does not end in time, this copy ends. The 15 s are run
    /// time, not clock time: the PC can sleep in the middle of a lock.
    private static bool ClaimInstance(bool relaunch)
    {
        int tries = relaunch ? 150 : 0;
        var key = AppInstance.FindOrRegisterForKey(InstanceKey);
        while (!key.IsCurrent && tries > 0)
        {
            Thread.Sleep(100);
            tries--;
            key = AppInstance.FindOrRegisterForKey(InstanceKey);
        }
        if (!key.IsCurrent)
        {
            if (relaunch) return false;
            // The running copy comes to the front with the links of this launch.
            AllowSetForegroundWindow(key.ProcessId);
            Redirect(key, AppInstance.GetCurrent().GetActivatedEventArgs());
            return false;
        }
        // A copy from another folder has another app identity: the mutex finds it. A test profile
        // (MEGAGLASS_TEST_DATA) has its own data folder, so it can run next to the app.
        string profile = Engine.AppPaths.ProfileTag;
        instanceMutex = new Mutex(true, @"Local\app.megaglass.instance" + (profile.Length > 0 ? "." + profile : ""), out bool created);
        if (created) return true;
        if (relaunch)
        {
            try
            {
                do
                {
                    if (instanceMutex.WaitOne(100)) return true;
                }
                while (tries-- > 0);
                return false;
            }
            catch (AbandonedMutexException)
            {
                // The old copy ended without a release: the mutex is ours now.
                return true;
            }
        }
        foreach (var process in Process.GetProcessesByName("MegaGlass"))
        {
            if (process.Id == Environment.ProcessId || process.MainWindowHandle == 0) continue;
            ShowWindow(process.MainWindowHandle, 9 /* SW_RESTORE */);
            SetForegroundWindow(process.MainWindowHandle);
        }
        return false;
    }

    /// Waits for the redirection while the STA thread pumps COM calls, as the Windows App SDK asks.
    private static void Redirect(AppInstance key, AppActivationArguments arguments)
    {
        nint done = CreateEventW(0, 1, 0, 0);
        Task.Run(() =>
        {
            try { key.RedirectActivationToAsync(arguments).AsTask().Wait(TimeSpan.FromSeconds(10)); }
            catch (Exception) { }
            SetEvent(done);
        });
        CoWaitForMultipleObjects(0 /* CWMO_DEFAULT */, 0xFFFFFFFF, 1, [done], out _);
        CloseHandle(done);
    }

    private const uint SEM_FAILCRITICALERRORS = 0x0001, SEM_NOGPFAULTERRORBOX = 0x0002;

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateEventW(nint attributes, int manualReset, int initialState, nint name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("ole32.dll")]
    private static partial int CoWaitForMultipleObjects(uint flags, uint timeout, uint count, nint[] handles, out uint index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
}
