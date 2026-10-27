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
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!ClaimInstance()) return 0;
        Application.Start(callback =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }

    private static bool ClaimInstance()
    {
        var key = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!key.IsCurrent)
        {
            // The running copy comes to the front with the links of this launch.
            AllowSetForegroundWindow(key.ProcessId);
            Redirect(key, AppInstance.GetCurrent().GetActivatedEventArgs());
            return false;
        }
        // A copy from another folder has another app identity: the mutex finds it.
        instanceMutex = new Mutex(true, @"Local\app.megaglass.instance", out bool created);
        if (created) return true;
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
