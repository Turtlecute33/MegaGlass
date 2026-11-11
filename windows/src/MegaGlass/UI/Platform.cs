// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using System.Runtime.InteropServices;
using Windows.Storage.Pickers;

namespace MegaGlass.UI;

public static class AppInfo
{
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.1.0";
}

/// Casts of WinUI objects that also hold with Native AOT.
public static class WinUI
{
    /// `value` as the WinUI class or interface `T`, or null. With Native AOT an object that WinUI
    /// returns can come as a base type (ItemsPanelRoot as Panel, not ItemsStackPanel), and `is`
    /// fails: As asks the object itself, as the generated XAML code does.
    public static T? As<T>(object? value) where T : class
    {
        if (value is T typed) return typed;
        if (value is null) return null;
        try { return WinRT.CastExtensions.As<T>(value); }
        catch (InvalidCastException) { return null; }
    }
}

/// The first size of a window.
public static partial class WindowPlacement
{
    /// Gives `window` a size in effective pixels, not larger than the work area of its display,
    /// and moves it so that all of it is inside that area. A size in pixels alone can be larger
    /// than a small or scaled display: the bottom of the window is then under the taskbar.
    public static void Fit(Microsoft.UI.Windowing.AppWindow window, nint hwnd, int width, int height)
    {
        double scale = GetDpiForWindow(hwnd) / 96.0;
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(window.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        int w = Math.Min((int)Math.Round(width * scale), area.Width);
        int h = Math.Min((int)Math.Round(height * scale), area.Height);
        var at = window.Position;
        int x = Math.Clamp(at.X, area.X, area.X + area.Width - w);
        int y = Math.Clamp(at.Y, area.Y, area.Y + area.Height - h);
        window.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
}

/// The rows of an ItemsRepeater.
public static class RepeaterRows
{
    /// Gives each row its item as DataContext. The repeater sets it only for templates with no
    /// x:Bind; with x:Bind the row has none, and a button or a menu of the row cannot find its
    /// item (its handler returns and the click does nothing).
    public static void KeepDataContext(Microsoft.UI.Xaml.Controls.ItemsRepeater repeater)
        => repeater.ElementPrepared += (sender, args) =>
        {
            if (WinUI.As<Microsoft.UI.Xaml.FrameworkElement>(args.Element) is { } row) row.DataContext = sender.ItemsSourceView.GetAt(args.Index);
        };
}

/// Segoe Fluent Icons glyphs that the app uses (the Windows counterpart of SF Symbols).
public static class Glyphs
{
    public const string Checkmark = "";
    public const string Download = "";
    public const string Upload = "";
    public const string Link = "";
    public const string Delete = "";
    public const string Folder = "";
    public const string FolderOpen = "";
    public const string Copy = "";
    public const string People = "";
    public const string Contact = "";
    public const string Warning = "";
    public const string Error = "";
    public const string Clipboard = "";
    public const string Attention = "";
    public const string Restore = "";
    public const string Cloud = "";
    public const string Recent = "";
    public const string Heart = "";
    public const string HeartFill = "";
    public const string Backup = "";
    public const string Shared = "";
    public const string SharedOut = "";
    public const string Transfers = "";
    public const string Sync = "";
    public const string SyncError = "";
    public const string Wand = "";
    public const string Add = "";
    public const string Lock = "";
    public const string Document = "";
    public const string Pause = "";
    public const string Cancel = "";
    public const string Refresh = "";
    public const string Search = "";
    public const string Info = "";
    public const string List = "";
    public const string Grid = "";
    public const string Up = "";
    public const string Rename = "";
    public const string Move = "";
    public const string Tag = "";
    public const string Preview = "";
    public const string Shield = "";
}

/// File and folder pickers for the window with `hwnd` (unpackaged apps must say which window).
public static class Pickers
{
    public static async Task<string?> PickFolder(nint hwnd, string commitText)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads, CommitButtonText = commitText };
        picker.FileTypeFilter.Add("*");
        if (hwnd != 0) WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public static async Task<IReadOnlyList<string>> PickFiles(nint hwnd)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, CommitButtonText = "Upload" };
        picker.FileTypeFilter.Add("*");
        if (hwnd != 0) WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList() ?? [];
    }
}

/// Flashes the taskbar button of the main window until it comes to the front.
public static partial class WindowAttention
{
    public static nint MainWindow { get; set; }

    public static void Request()
    {
        if (MainWindow == 0) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = MainWindow,
            Flags = 0x2 | 0xC, // FLASHW_TRAY | FLASHW_TIMERNOFG
            Count = 3,
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashInfo info);
}

/// While transfers or syncs run, Windows must not run the app slowly in the background
/// (power throttling and EcoQoS on Windows 11). The PC can still go to sleep.
public static partial class PowerThrottling
{
    private static bool busy;

    public static void SetBusy(bool value)
    {
        if (busy == value) return;
        busy = value;
        var state = new ThrottlingState
        {
            Version = 1,
            ControlMask = 0x1, // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
            StateMask = 0,     // off while busy
        };
        if (!value) state.ControlMask = 0; // back to the system's choice
        SetProcessInformation(GetCurrentProcess(), 4 /* ProcessPowerThrottling */, ref state, (uint)Marshal.SizeOf<ThrottlingState>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref ThrottlingState information, uint size);
}
