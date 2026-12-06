// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using MegaGlass.Engine;
using Microsoft.Win32;

namespace MegaGlass.Features.Preview;

/// What the preview window does with a file. No UI types here: the tests use these rules.
public static partial class PreviewRules
{
    /// Above this size, a preview asks first: it must decrypt the whole file.
    public const long LargeFile = 200_000_000;
    /// For larger originals the 1000 px preview is enough.
    public const long LargePicture = 60_000_000;
    /// The longest side of a decoded picture, in pixels.
    public const uint MaxPicturePixels = 6000;
    /// A larger animated GIF shows its first picture only: an animation is the whole file in memory.
    public const ulong MaxAnimatedBytes = 64_000_000;

    /// How the window shows a file.
    public enum Viewer
    {
        /// Video and audio, streamed from the engine's local HTTP server.
        Media,
        Picture,
        Pdf,
        Text,
        /// No viewer in the window: the app that Windows opens the type with.
        External,
    }

    /// `isText`: a .ts or .mts file that is TypeScript, not video.
    public static Viewer ViewerFor(NodeItem item, bool isText)
    {
        if (isText || IsText(item)) return Viewer.Text;
        return item.Kind switch
        {
            FileKind.Video or FileKind.Audio => Viewer.Media,
            FileKind.Image => Viewer.Picture,
            FileKind.Pdf => Viewer.Pdf,
            _ => Viewer.External,
        };
    }

    /// Text and code, and the plain-text types of other kinds (CSV), show as text.
    public static bool IsText(NodeItem item)
        => item.Kind is FileKind.Text or FileKind.Code || TextExtensions.Contains(item.FileExtension);

    /// Code shows in a monospaced font with no wrap; so do files where columns or text art matter.
    public static bool IsMonospaced(NodeItem item, bool isText)
        => isText || item.Kind == FileKind.Code || MonospacedText.Contains(item.FileExtension);

    /// Files that the window cannot show are not downloaded for a preview. An extension that
    /// Windows does not know has no preview, unless it is text or code: those show as text all
    /// the same. Mail messages can load remote pictures in their app, so they get no preview.
    /// Programs, installers and disk images have none either. Large files need a click,
    /// because the preview decrypts the whole file.
    public static (string Message, bool CanForce)? NoAutomaticPreview(NodeItem item, bool allowLarge)
    {
        string ext = item.FileExtension;
        bool hasViewer = ViewerFor(item, isText: false) != Viewer.External;
        bool unsupported = item.Kind == FileKind.Archive || SplitArchivePart().IsMatch(ext)
            || Programs.Contains(ext) || DiskImages.Contains(ext) || MailTypes.Contains(ext) || Shortcuts.Contains(ext)
            || (!hasViewer && !IsKnownType(ext));
        if (unsupported)
        {
            return ("There is no preview for this kind of file. Download it to open it.", false);
        }
        if (item.Size > LargeFile && !allowLarge)
        {
            return ("This file is large. A preview downloads and decrypts all of it first.", true);
        }
        return null;
    }

    /// Types that run code or change the system when Windows opens them. The window never
    /// opens them in another app, also when it shows their text.
    public static bool IsRunnable(string ext)
        => Programs.Contains(ext) || Scripts.Contains(ext) || Shortcuts.Contains(ext) || DiskImages.Contains(ext);

    /// Containers that Media Foundation does not open. Other formats go to the player first:
    /// it tells when it cannot play them.
    public static readonly IReadOnlySet<string> UnplayableMedia = new HashSet<string> { "flv" };

    /// The type of a stream, so that Windows opens it with the app for this kind of file and
    /// not with the browser.
    public static string? MimeType(string ext) => ext switch
    {
        "mp4" => "video/mp4",
        "m4v" => "video/x-m4v",
        "mov" => "video/quicktime",
        "mkv" => "video/x-matroska",
        "webm" => "video/webm",
        "avi" => "video/x-msvideo",
        "wmv" => "video/x-ms-wmv",
        "flv" => "video/x-flv",
        "3gp" => "video/3gpp",
        "3g2" => "video/3gpp2",
        "mpg" or "mpeg" => "video/mpeg",
        "ts" or "mts" or "m2ts" => "video/mp2t",
        "mp3" => "audio/mpeg",
        "m4a" or "alac" => "audio/mp4",
        "aac" => "audio/aac",
        "flac" => "audio/flac",
        "wav" => "audio/wav",
        "aif" or "aiff" => "audio/aiff",
        "ogg" => "audio/ogg",
        "opus" => "audio/opus",
        "wma" => "audio/x-ms-wma",
        _ => null,
    };

    private static readonly HashSet<string> TextExtensions =
    [
        "csv", "tsv", "cfg", "properties", "env", "diff", "patch", "tex", "rst", "adoc", "lrc", "gradle", "cmake", "reg", "inf",
    ];

    private static readonly HashSet<string> MonospacedText = ["nfo", "diz", "log", "csv", "tsv", "diff", "patch"];

    private static readonly HashSet<string> Programs =
    [
        "exe", "com", "scr", "pif", "cpl", "dll", "sys", "drv", "ocx", "msi", "msp", "mst", "msix", "msixbundle", "appx",
        "appxbundle", "appinstaller", "application", "appref-ms", "jar", "gadget", "msc", "chm", "hta", "scf", "xll",
        "diagcab", "settingcontent-ms", "library-ms", "search-ms", "searchconnector-ms",
        "msu", "ppkg", "rdp", "theme", "themepack", "deskthemepack", "wsb", "vsto", "jnlp", "shb", "shs", "xbap",
    ];

    /// Scripts (and registry files) show as text, but they run when Windows opens them.
    private static readonly HashSet<string> Scripts =
    [
        "bat", "cmd", "ps1", "psm1", "psd1", "vbs", "vbe", "js", "jse", "wsf", "wsh", "wsc", "sct", "sh", "reg", "inf",
        // Interpreters that installers associate (Python, Ruby, Perl, PHP, Lua, Tcl, AutoHotkey,
        // AutoIt) run these when Windows opens them, and ignore the Mark of the Web.
        "py", "pyw", "pyz", "pyzw", "pyc", "rb", "rbw", "pl", "php", "lua", "tcl", "ahk", "au3", "a3x",
        "vb", "ws", "ps1xml", "psc1",
    ];

    private static readonly HashSet<string> Shortcuts = ["lnk", "url", "website"];
    private static readonly HashSet<string> DiskImages = ["iso", "img", "vhd", "vhdx", "vmdk", "dmg", "wim", "esd"];
    private static readonly HashSet<string> MailTypes = ["eml", "emlx", "msg", "mbox", "oft"];

    /// Parts of a split archive: name.r00, name.z01, name.001.
    [GeneratedRegex(@"^(r\d{2}|z\d{2}|\d{3})$")]
    private static partial Regex SplitArchivePart();

    private static readonly ConcurrentDictionary<string, bool> knownTypes = new();

    /// Windows has a type for the extension (an app opens it, or the system knows it).
    private static bool IsKnownType(string ext)
    {
        if (ext.Length == 0) return false;
        return knownTypes.GetOrAdd(ext, static e =>
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey("." + e);
                return key is not null;
            }
            catch (Exception)
            {
                return false;
            }
        });
    }
}

/// The bar that shows for a moment after a skip with the keys.
public readonly record struct SeekState(double Time, double Start, double Duration, DateTimeOffset At)
{
    /// The time before the first skip of this series is `Start`.
    public double? Fraction => double.IsFinite(Duration) && Duration > 0 && double.IsFinite(Time)
        ? Math.Clamp(Time / Duration, 0, 1) : null;

    /// How far the series of skips moved: "+10 s", "−1:05".
    public string Moved
    {
        get
        {
            double delta = Time - Start;
            if (!double.IsFinite(delta) || Math.Abs(delta) >= 1e9) return "";
            double size = Math.Abs(delta);
            string amount = size >= 60 ? Format.Playtime(size) : $"{(int)Math.Round(size)} s";
            return (delta < 0 ? "−" : "+") + amount;
        }
    }
}

public static class MediaSkip
{
    /// ← → and J L skip this many seconds.
    public const double Seconds = 10;

    /// The new time of a skip from `current`. A duration that is not known (not finite, or 0
    /// as Media Foundation reports it) does not limit the skip.
    public static double Target(double current, double seconds, double duration)
    {
        double target = (double.IsFinite(current) ? current : 0) + seconds;
        if (double.IsFinite(duration) && duration > 0) target = Math.Min(target, Math.Max(0, duration - 0.5));
        return double.IsFinite(target) ? Math.Max(0, target) : 0;
    }
}

/// Reads text files for the text view.
public static class TextPreview
{
    /// The view shows the start of a long file, as Quick Look does on macOS. The window can
    /// open all of it in another app.
    public const int MaxBytes = 1 << 20;

    /// The text of the first MaxBytes of a file; `Total`: the size of the file.
    public static (string Text, long Shown, long Total) Read(string path, string ext)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long total = file.Length;
        int count = (int)Math.Min(total, MaxBytes);
        var buffer = new byte[count];
        file.ReadExactly(buffer);
        return (Decode(buffer, truncated: total > count, ext), count, total);
    }

    /// The encoding comes from a byte order mark; else UTF-16 without one, then UTF-8. Bytes that
    /// are not UTF-8 are text of the Windows code page (OEM for NFO art), as Notepad reads them.
    /// `truncated`: the data ends in the middle of the file, maybe in the middle of a character.
    public static string Decode(ReadOnlySpan<byte> data, bool truncated, string ext = "")
    {
        Encoding encoding;
        int skip = 0;
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) { encoding = Encoding.UTF8; skip = 3; }
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00])) { encoding = new UTF32Encoding(false, false); skip = 4; }
        else if (data.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF])) { encoding = new UTF32Encoding(true, false); skip = 4; }
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) { encoding = new UnicodeEncoding(false, false); skip = 2; }
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) { encoding = new UnicodeEncoding(true, false); skip = 2; }
        else encoding = Utf16WithoutMark(data) ?? (IsUtf8(data, truncated) ? Encoding.UTF8 : Legacy(ext));

        var body = data[skip..];
        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(body.Length)];
        // Without flush, the bytes of a character cut at the end do not become U+FFFD.
        int length = decoder.GetChars(body, chars, flush: !truncated);
        // A NUL ends the text in some controls: it shows as U+FFFD, as other bytes that are not text do.
        return new string(chars, 0, length).Replace('\0', '�');
    }

    private static bool IsUtf8(ReadOnlySpan<byte> data, bool truncated)
    {
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetDecoder().GetCharCount(data, flush: !truncated);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// Text that Windows wrote as UTF-16 with no byte order mark: one byte of each pair is zero.
    private static Encoding? Utf16WithoutMark(ReadOnlySpan<byte> data)
    {
        int pairs = Math.Min(data.Length, 4096) / 2;
        if (pairs < 2) return null;
        int evenZeros = 0, oddZeros = 0;
        for (int i = 0; i < pairs; i++)
        {
            if (data[2 * i] == 0) evenZeros++;
            if (data[2 * i + 1] == 0) oddZeros++;
        }
        if (oddZeros > pairs * 0.4 && evenZeros < pairs * 0.05) return new UnicodeEncoding(false, false);
        if (evenZeros > pairs * 0.4 && oddZeros < pairs * 0.05) return new UnicodeEncoding(true, false);
        return null;
    }

    private static readonly Lazy<bool> codePages = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    });

    private static Encoding Legacy(string ext)
    {
        try
        {
            _ = codePages.Value;
            // 0: the ANSI code page of Windows.
            return Encoding.GetEncoding(ext is "nfo" or "diz" ? 437 : 0);
        }
        catch (Exception)
        {
            return Encoding.UTF8;
        }
    }
}
