// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MegaGlass.Engine;

namespace MegaGlass.Features.Links;

/// Writes to the clipboard and remembers the change, so the clipboard watch does not act on the
/// app's own copies. Links hold decryption keys: the copy stays on this PC (no cloud clipboard)
/// and out of the clipboard history and clipboard managers.
public static class Pasteboard
{
    /// The clipboard sequence number after the app's last copy.
    public static uint OwnSequenceNumber { get; private set; }
    /// A paste command reads at most this much text: more is not a list of links, and the app
    /// would hold a second copy of it in memory.
    public const int MaxPasteLength = 2_000_000;

    /// True when the text is on the clipboard. Call it on the UI thread: the clipboard window of
    /// the app owns the copy.
    public static bool Copy(string text)
    {
        nint owner = ClipboardNative.Window();
        if (!ClipboardNative.Open(owner)) return false;
        bool copied;
        try
        {
            ClipboardNative.EmptyClipboard();
            copied = ClipboardNative.SetText(text);
            if (copied)
            {
                // The markers of Windows: no clipboard history, no cloud clipboard, and
                // clipboard managers leave the copy alone. All three, or no copy: a link with
                // its key must not go to the history or the cloud because a marker failed.
                bool marked = ClipboardNative.SetDword(ClipboardNative.ExcludeFromMonitors, 0);
                marked &= ClipboardNative.SetDword(ClipboardNative.CanIncludeInHistory, 0);
                marked &= ClipboardNative.SetDword(ClipboardNative.CanUploadToCloud, 0);
                if (!marked)
                {
                    ClipboardNative.EmptyClipboard();
                    copied = false;
                }
            }
        }
        finally
        {
            ClipboardNative.CloseClipboard();
        }
        OwnSequenceNumber = ClipboardNative.GetClipboardSequenceNumber();
        return copied;
    }

    /// The text on the clipboard; null when there is none, or more than `MaxPasteLength`
    /// characters. Off the UI thread: the app that copied can render the text only now, and a
    /// slow app must not stop this one.
    public static Task<string?> ReadText() => Task.Run(() =>
    {
        if (!ClipboardNative.Open(0)) return null;
        try { return ClipboardNative.ReadText(MaxPasteLength); }
        finally { ClipboardNative.CloseClipboard(); }
    });
}

/// Opt-in: when you copy a MEGA or protector link anywhere, the app takes it. Windows tells the
/// app about each clipboard change (no polling). The text is read only when it is plain text of
/// at most 100 000 characters, and it goes to the app only when it holds a web address. Copies of
/// the app itself, and copies that password managers mark as secret, are not read.
public sealed partial class ClipboardWatcher
{
    /// Larger text is not a copied link.
    public const int MaxLength = 100_000;

    public Action<string>? OnText { get; set; }
    public bool IsRunning { get; private set; }

    /// The sequence number of the last change that was handled.
    private uint lastSequence;
    /// One read at a time; a change during a read is handled after it.
    private bool checking;
    private bool again;
    /// Each SetEnabled makes the reads of before stale.
    private int generation;
    /// The same text again soon after is the same copy (some apps write it twice).
    private (string Text, long Time)? last;

    public void SetEnabled(bool enabled)
    {
        // The clipboard window belongs to the UI thread.
        if (!MainThread.HasThreadAccess && HasUiThread())
        {
            MainThread.Post(() => SetEnabled(enabled));
            return;
        }
        generation++;
        if (enabled == IsRunning) return;
        IsRunning = enabled;
        if (enabled)
        {
            lastSequence = ClipboardNative.GetClipboardSequenceNumber();
            ClipboardNative.Listen(this);
        }
        else
        {
            ClipboardNative.StopListening(this);
        }
    }

    private static bool HasUiThread()
    {
        try { return MainThread.Queue is not null; }
        catch (InvalidOperationException) { return false; }
    }

    /// The clipboard changed (on the UI thread).
    internal void Changed()
    {
        if (!IsRunning) return;
        uint sequence = ClipboardNative.GetClipboardSequenceNumber();
        if (sequence == lastSequence) return;
        if (checking)
        {
            again = true;
            return;
        }
        lastSequence = sequence;
        if (sequence == Pasteboard.OwnSequenceNumber) return;
        checking = true;
        int current = generation;
        // The text is read off the UI thread: a large copy, or an app that renders its copy
        // only now, takes time. The result comes back to the UI thread.
        Task.Run(() => Read(sequence)).ContinueWith(read =>
        {
            string? text = read.IsCompletedSuccessfully ? read.Result : null;
            MainThread.Post(() => Finish(text, sequence, current));
        }, TaskScheduler.Default);
    }

    private void Finish(string? text, uint sequence, int current)
    {
        checking = false;
        // A newer copy has its own change.
        if (text is not null && current == generation && IsRunning && ClipboardNative.GetClipboardSequenceNumber() == sequence)
        {
            long now = Environment.TickCount64;
            if (last is not { } previous || previous.Text != text || now - previous.Time >= 2000)
            {
                last = (text, now);
                OnText?.Invoke(text);
            }
        }
        if (again)
        {
            again = false;
            Changed();
        }
    }

    private static string? Read(uint sequence)
    {
        if (!ClipboardNative.Open(0)) return null;
        string? text;
        try
        {
            if (ClipboardNative.GetClipboardSequenceNumber() != sequence || ClipboardNative.IsSecret()) return null;
            text = ClipboardNative.ReadText(MaxLength);
        }
        finally
        {
            ClipboardNative.CloseClipboard();
        }
        return CopiedText(text);
    }

    /// The copied text when it holds a web address (the whole text or a part of it) and is not
    /// too large; else null.
    public static string? CopiedText(string? text)
        => text is { Length: > 0 and <= MaxLength } && WebAddress().IsMatch(text) ? text : null;

    /// An address with a scheme, a MEGA address without one, or a "www." address.
    [GeneratedRegex(@"(?:https?|mega)://|(?<![A-Za-z0-9.-])(?:www\.)?mega\.(?:nz|co\.nz|app|io)/|(?<![A-Za-z0-9.-])www\.[A-Za-z0-9-]+\.",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebAddress();
}

/// The Win32 clipboard: a message-only window of the UI thread that owns the app's copies and
/// gets WM_CLIPBOARDUPDATE, and the reads and writes.
internal static unsafe partial class ClipboardNative
{
    private const uint TextFormat = 13; // CF_UNICODETEXT
    private const uint ClipboardUpdate = 0x031D; // WM_CLIPBOARDUPDATE
    private static readonly nint MessageOnly = -3; // HWND_MESSAGE

    /// Any data in this format keeps the copy out of the clipboard history, the cloud clipboard
    /// and clipboard managers.
    public static readonly uint ExcludeFromMonitors = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    /// DWORD 0: not in the clipboard history.
    public static readonly uint CanIncludeInHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    /// DWORD 0: not on the cloud clipboard.
    public static readonly uint CanUploadToCloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    /// The older marker of clipboard viewers, which password managers also set.
    private static readonly uint ViewerIgnore = RegisterClipboardFormatW("Clipboard Viewer Ignore");

    private static nint window;
    private static readonly List<ClipboardWatcher> watchers = [];

    /// The clipboard window, made on first use on the UI thread; 0 on other threads.
    public static nint Window()
    {
        if (window != 0 || !MainThread.HasThreadAccess) return window;
        const string name = "MegaGlass.Clipboard";
        fixed (char* className = name)
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                WindowProc = &WindowProc,
                Instance = GetModuleHandleW(null),
                ClassName = className,
            };
            // Fails with ERROR_CLASS_ALREADY_EXISTS on a second call: the class stays registered.
            RegisterClassExW(&windowClass);
        }
        window = CreateWindowExW(0, name, "", 0, 0, 0, 0, 0, MessageOnly, 0, GetModuleHandleW(null), 0);
        return window;
    }

    public static void Listen(ClipboardWatcher watcher)
    {
        if (watchers.Contains(watcher)) return;
        watchers.Add(watcher);
        if (watchers.Count == 1 && Window() is var handle and not 0) AddClipboardFormatListener(handle);
    }

    public static void StopListening(ClipboardWatcher watcher)
    {
        if (!watchers.Remove(watcher) || watchers.Count > 0 || window == 0) return;
        RemoveClipboardFormatListener(window);
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint handle, uint message, nint wParam, nint lParam)
    {
        if (message != ClipboardUpdate) return DefWindowProcW(handle, message, wParam, lParam);
        foreach (var watcher in watchers.ToList())
        {
            try { watcher.Changed(); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine($"Clipboard: {error}"); }
        }
        return 0;
    }

    /// Another app can hold the clipboard for a moment: a few tries.
    public static bool Open(nint owner)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    public static bool SetText(string text)
    {
        nuint bytes = (nuint)(text.Length + 1) * sizeof(char);
        nint memory = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, bytes);
        if (memory == 0) return false;
        char* target = (char*)GlobalLock(memory);
        if (target == null)
        {
            GlobalFree(memory);
            return false;
        }
        text.AsSpan().CopyTo(new Span<char>(target, text.Length));
        target[text.Length] = '\0';
        GlobalUnlock(memory);
        // The clipboard owns the memory after a success.
        if (SetClipboardData(TextFormat, memory) != 0) return true;
        GlobalFree(memory);
        return false;
    }

    /// True when the value is on the open clipboard.
    public static bool SetDword(uint format, uint value)
    {
        if (format == 0) return false;
        nint memory = GlobalAlloc(0x0002, sizeof(uint));
        if (memory == 0) return false;
        uint* target = (uint*)GlobalLock(memory);
        if (target == null)
        {
            GlobalFree(memory);
            return false;
        }
        *target = value;
        GlobalUnlock(memory);
        // The clipboard owns the memory after a success.
        if (SetClipboardData(format, memory) != 0) return true;
        GlobalFree(memory);
        return false;
    }

    /// A copy that its app marks as secret (password managers) or as not for clipboard
    /// managers. The clipboard is open.
    public static bool IsSecret()
    {
        if (ExcludeFromMonitors != 0 && IsClipboardFormatAvailable(ExcludeFromMonitors)) return true;
        if (ViewerIgnore != 0 && IsClipboardFormatAvailable(ViewerIgnore)) return true;
        if (CanIncludeInHistory == 0 || !IsClipboardFormatAvailable(CanIncludeInHistory)) return false;
        nint memory = GetClipboardData(CanIncludeInHistory);
        if (memory == 0 || GlobalSize(memory) < sizeof(uint)) return false;
        uint* value = (uint*)GlobalLock(memory);
        if (value == null) return false;
        try { return *value == 0; }
        finally { GlobalUnlock(memory); }
    }

    /// The text of the open clipboard, or null when it has none or more than `maxLength`
    /// characters (the size is checked before the text is read).
    public static string? ReadText(int maxLength)
    {
        if (!IsClipboardFormatAvailable(TextFormat)) return null;
        nint memory = GetClipboardData(TextFormat);
        if (memory == 0) return null;
        nuint size = GlobalSize(memory);
        // The terminating null takes one more character.
        if (size / sizeof(char) > (nuint)maxLength + 1) return null;
        char* text = (char*)GlobalLock(memory);
        if (text == null) return null;
        try
        {
            var span = new ReadOnlySpan<char>(text, (int)(size / sizeof(char)));
            int end = span.IndexOf('\0');
            return new string(end < 0 ? span : span[..end]);
        }
        finally
        {
            GlobalUnlock(memory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
        public nint SmallIcon;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("user32.dll")]
    public static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(nint window);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WindowClass* windowClass);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y,
                                                int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);
}
