// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Storage;
using Windows.System;

namespace MegaGlass.Features.Preview;

/// The apps that Windows opens files with: the counterpart of Quick Look's "Open with" and of
/// the external player of the macOS app.
internal static partial class DefaultApps
{
    /// The name of the app that opens files with this extension ("Word", "VLC media player"),
    /// or null when no app does.
    public static unsafe string? Name(string ext)
    {
        if (string.IsNullOrEmpty(ext)) return null;
        const int capacity = 260;
        char* buffer = stackalloc char[capacity];
        uint size = capacity;
        // ASSOCF_INIT_IGNOREUNKNOWN, ASSOCSTR_FRIENDLYAPPNAME
        if (AssocQueryStringW(0x400, 4, "." + ext, null, buffer, ref size) != 0 || size <= 1) return null;
        string name = new string(buffer, 0, (int)Math.Min(size - 1, capacity)).Trim();
        return name.Length == 0 ? null : name;
    }

    /// Opens a local file with its default app, or with the app that you choose.
    public static async Task<bool> OpenFile(string path, nint window, bool choose)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var options = new LauncherOptions { DisplayApplicationPicker = choose };
            Initialize(options, window);
            if (await Launcher.LaunchFileAsync(file, options)) return true;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Launcher: {error}");
        }
        // The shell opens it as File Explorer does ("openas": the Open with dialog).
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = choose ? "openas" : "" });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// Opens a local stream with the app for its type (`ext`), or with the app that you choose.
    /// The type tells Windows to use a media app, not the browser that http addresses open in.
    public static async Task<bool> OpenStream(Uri url, string ext, nint window, bool choose)
    {
        try
        {
            var options = new LauncherOptions { DisplayApplicationPicker = choose };
            if (PreviewRules.MimeType(ext) is { } type) options.ContentType = type;
            Initialize(options, window);
            return await Launcher.LaunchUriAsync(url, options);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Launcher: {error}");
            return false;
        }
    }

    /// An unpackaged app says which window the app picker belongs to.
    private static void Initialize(LauncherOptions options, nint window)
    {
        if (window == 0) return;
        try { WinRT.Interop.InitializeWithWindow.Initialize(options, window); }
        catch (Exception) { }
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int AssocQueryStringW(uint flags, int what, string association, string? extra, char* output, ref uint size);
}
