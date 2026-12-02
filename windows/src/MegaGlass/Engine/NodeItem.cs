// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Windows.UI;

namespace MegaGlass.Engine;

/// A light, immutable copy of a node for the UI. Lists are built on a background thread, so
/// views never call into the engine while they draw.
public sealed record NodeItem
{
    public ulong Id { get; init; }
    public string Name { get; init; } = "";
    public bool IsFolder { get; init; }
    /// A file's size, or the size of a folder with all its subfolders when the list has it.
    public long Size { get; init; }
    public DateTimeOffset Modified { get; init; } = DateTimeOffset.MinValue;
    public DateTimeOffset Created { get; init; } = DateTimeOffset.MinValue;
    /// Only for the kinds that MEGA makes pictures of. On other files, a picture that the
    /// uploader set would hide the real type ("invoice.pdf" art on a script).
    public bool HasThumbnail { get; init; }
    public bool HasPreview { get; init; }
    public int Label { get; init; }
    public bool IsFavourite { get; init; }
    public bool IsExported { get; init; }
    public bool IsOutShare { get; init; }
    public bool IsInShare { get; init; }
    public bool IsTakenDown { get; init; }
    public int NodeType { get; init; }
    public ulong ParentHandle { get; init; } = Native.InvalidHandle;
    public ulong RestoreHandle { get; init; } = Native.InvalidHandle;
    public FileKind Kind { get; init; } = FileKind.Other;
    /// What the file is. Types that the app does not group get the name that Windows gives
    /// them ("Windows Batch File"): "Document" would hide what they are.
    public string KindTitle { get; init; } = "";
    /// Length of a video or audio file in seconds; 0 when it is not known.
    public int Duration { get; init; }
    /// Size of a video in pixels; 0 when it is not known.
    public int Width { get; init; }
    public int Height { get; init; }
    /// A hash of the MEGA fingerprint (size, content samples, date). Equal: the same file. 0: none.
    public ulong Fingerprint { get; init; }

    public string FileExtension => ExtensionOf(Name);

    /// The extension that the file has on this PC, in lower case and with no dot. Windows
    /// removes the dots and spaces at the end of a name: "setup.exe." is saved as "setup.exe",
    /// so it is a program here too, not a file with no type.
    public static string ExtensionOf(string name) => Path.GetExtension(name.TrimEnd('.', ' ')).TrimStart('.').ToLowerInvariant();
    public bool IsShared => IsOutShare || IsInShare;
    public string SizeText => IsFolder && Size <= 0 ? "–" : Format.Bytes(Size);
    public string ModifiedText => Format.Date(Modified);

    public static NodeItem Make(ulong id, string name, bool isFolder = false, long size = 0, DateTimeOffset? modified = null,
                                ulong fingerprint = 0)
    {
        string clean = LocalFileSafety.DisplayName(name);
        string ext = ExtensionOf(clean);
        var kind = isFolder ? FileKind.Folder : FileKinds.Of(ext);
        var date = modified ?? DateTimeOffset.MinValue;
        return new NodeItem
        {
            Id = id, Name = clean, IsFolder = isFolder, Size = size, Modified = date, Created = date,
            Kind = kind, KindTitle = FileKinds.Title(kind, ext), Fingerprint = fingerprint,
        };
    }

    internal static NodeItem From(in MgNodeInfo info)
    {
        string name = LocalFileSafety.DisplayName(Native.Utf8(info.Name) ?? "Untitled");
        bool folder = (info.Flags & Native.NodeFolder) != 0;
        string ext = ExtensionOf(name);
        var kind = folder ? FileKind.Folder : FileKinds.Of(ext);
        var created = Format.FromUnix(info.Created);
        return new NodeItem
        {
            Id = info.Handle,
            Name = name,
            IsFolder = folder,
            Kind = kind,
            KindTitle = FileKinds.Title(kind, ext),
            Size = Math.Max(0, info.Size),
            Created = created,
            // The modification time of a folder is not set: its creation time is the date.
            Modified = folder ? created : (info.Modified > 0 ? Format.FromUnix(info.Modified) : created),
            HasThumbnail = kind.HasPictures() && (info.Flags & Native.NodeHasThumbnail) != 0,
            HasPreview = kind.HasPictures() && (info.Flags & Native.NodeHasPreview) != 0,
            Label = info.Label,
            IsFavourite = (info.Flags & Native.NodeFavourite) != 0,
            IsExported = (info.Flags & Native.NodeExported) != 0,
            IsOutShare = (info.Flags & Native.NodeOutShare) != 0,
            IsInShare = (info.Flags & Native.NodeInShare) != 0,
            IsTakenDown = (info.Flags & Native.NodeTakenDown) != 0,
            NodeType = info.Type,
            ParentHandle = info.ParentHandle,
            RestoreHandle = info.RestoreHandle,
            // From the file's media attributes, decrypted with its key: no download.
            Duration = kind.IsStreamable() ? Math.Max(0, info.Duration) : 0,
            Width = kind == FileKind.Video ? Math.Max(0, info.Width) : 0,
            Height = kind == FileKind.Video ? Math.Max(0, info.Height) : 0,
            Fingerprint = folder ? 0 : info.Fingerprint,
        };
    }

    /// Reads and frees a native node list.
    internal static unsafe List<NodeItem> ReadList(nint list)
    {
        if (list == 0) return [];
        try
        {
            int count = Native.mg_list_count(list);
            var items = new List<NodeItem>(count);
            MgNodeInfo* data = Native.mg_list_items(list);
            for (int i = 0; i < count; i++) items.Add(From(data[i]));
            return items;
        }
        finally
        {
            Native.mg_list_free(list);
        }
    }
}

public enum FileKind { Folder, Image, Video, Audio, Pdf, Document, Spreadsheet, Presentation, Archive, Code, Text, Other }

public static partial class FileKinds
{
    public static FileKind Of(string ext) => ext switch
    {
        "jpg" or "jpeg" or "jpe" or "jfif" or "png" or "dib" or "gif" or "heic" or "heif" or "hif" or "webp" or "tif" or "tiff"
            or "bmp" or "avif" or "jp2" or "j2k" or "svg" or "raw" or "dng" or "cr2" or "cr3" or "crw" or "nef" or "nrw"
            or "arw" or "srf" or "sr2" or "raf" or "orf" or "rw2" or "pef" or "srw" or "3fr" or "erf" or "mrw" or "psd"
            or "ico" or "icns" or "tga" or "exr" or "jxl" or "jxr" or "wdp" => FileKind.Image,
        "mp4" or "mov" or "m4v" or "mkv" or "avi" or "webm" or "wmv" or "flv" or "3gp" or "3g2" or "mpg" or "mpeg"
            or "ts" or "mts" or "m2ts" => FileKind.Video,
        "mp3" or "m4a" or "aac" or "flac" or "wav" or "aiff" or "aif" or "ogg" or "opus" or "wma" or "alac" => FileKind.Audio,
        "pdf" => FileKind.Pdf,
        "doc" or "docx" or "pages" or "odt" or "rtf" or "rtfd" => FileKind.Document,
        "xls" or "xlsx" or "numbers" or "ods" or "csv" or "tsv" => FileKind.Spreadsheet,
        "ppt" or "pptx" or "key" or "odp" => FileKind.Presentation,
        "zip" or "rar" or "7z" or "tar" or "gz" or "tgz" or "bz2" or "xz" or "zst" or "dmg" or "iso" or "pkg" or "cab"
            or "msi" => FileKind.Archive,
        "swift" or "js" or "ts" or "tsx" or "jsx" or "py" or "rb" or "go" or "rs" or "c" or "h" or "cpp" or "hpp" or "m"
            or "mm" or "java" or "kt" or "cs" or "php" or "html" or "css" or "scss" or "json" or "xml" or "yml" or "yaml"
            or "toml" or "sh" or "zsh" or "ps1" or "bat" or "cmd" or "sql" or "lua" or "xaml" => FileKind.Code,
        "txt" or "md" or "markdown" or "log" or "ini" or "conf" or "nfo" or "srt" or "vtt" => FileKind.Text,
        _ => FileKind.Other,
    };

    public static string Title(this FileKind kind) => kind switch
    {
        FileKind.Folder => "Folder",
        FileKind.Image => "Image",
        FileKind.Video => "Video",
        FileKind.Audio => "Audio",
        FileKind.Pdf => "PDF Document",
        FileKind.Document => "Document",
        FileKind.Spreadsheet => "Spreadsheet",
        FileKind.Presentation => "Presentation",
        FileKind.Archive => "Archive",
        FileKind.Code => "Source Code",
        FileKind.Text => "Text",
        _ => "Document",
    };

    public static bool IsStreamable(this FileKind kind) => kind is FileKind.Video or FileKind.Audio;

    /// The kinds that MEGA clients make thumbnails and previews for (audio: the cover).
    public static bool HasPictures(this FileKind kind) => kind is FileKind.Image or FileKind.Video or FileKind.Audio or FileKind.Pdf;

    private static readonly ConcurrentDictionary<string, string> typeNames = new();

    /// The title for a file of this kind with this extension: for other files, the type name
    /// that Windows gives the extension.
    public static string Title(FileKind kind, string ext)
    {
        if (kind != FileKind.Other || string.IsNullOrEmpty(ext)) return kind.Title();
        return typeNames.GetOrAdd(ext, static e => ShellTypeName(e) ?? e.ToUpperInvariant() + " File");
    }

    private static unsafe string? ShellTypeName(string ext)
    {
        // SHGFI_USEFILEATTRIBUTES: from the extension only; the file need not exist.
        ShFileInfo info = default;
        nint result = SHGetFileInfoW("." + ext, 0x80 /* FILE_ATTRIBUTE_NORMAL */, &info, (uint)sizeof(ShFileInfo),
                                     0x400 | 0x10 /* SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES */);
        if (result == 0) return null;
        string name = new string(info.TypeName);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ShFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint SHGetFileInfoW(string path, uint attributes, ShFileInfo* info, uint size, uint flags);
}

public enum NodeLabel { None = 0, Red, Orange, Yellow, Green, Blue, Purple, Grey }

public static class NodeLabels
{
    public static readonly NodeLabel[] All = Enum.GetValues<NodeLabel>();

    public static string Title(this NodeLabel label) => label switch
    {
        NodeLabel.None => "None",
        NodeLabel.Red => "Red",
        NodeLabel.Orange => "Orange",
        NodeLabel.Yellow => "Yellow",
        NodeLabel.Green => "Green",
        NodeLabel.Blue => "Blue",
        NodeLabel.Purple => "Purple",
        NodeLabel.Grey => "Grey",
        _ => "None",
    };

    /// The label colours of the official MEGA apps.
    public static Color Color(this NodeLabel label) => label switch
    {
        NodeLabel.Red => Windows.UI.Color.FromArgb(255, 0xF2, 0x4B, 0x4B),
        NodeLabel.Orange => Windows.UI.Color.FromArgb(255, 0xF5, 0x95, 0x2B),
        NodeLabel.Yellow => Windows.UI.Color.FromArgb(255, 0xF2, 0xC9, 0x24),
        NodeLabel.Green => Windows.UI.Color.FromArgb(255, 0x4F, 0xC2, 0x5B),
        NodeLabel.Blue => Windows.UI.Color.FromArgb(255, 0x3B, 0x8B, 0xF6),
        NodeLabel.Purple => Windows.UI.Color.FromArgb(255, 0xA5, 0x5C, 0xE6),
        NodeLabel.Grey => Windows.UI.Color.FromArgb(255, 0x9E, 0x9E, 0x9E),
        _ => Windows.UI.Color.FromArgb(0, 0, 0, 0),
    };
}

public static partial class Format
{
    public static DateTimeOffset FromUnix(long seconds)
        => seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(seconds, 253_402_300_799)).ToLocalTime() : DateTimeOffset.MinValue;

    /// Sizes as File Explorer shows them ("1.21 MB", in the language of Windows).
    public static string Bytes(long value)
    {
        if (value < 0) value = 0;
        Span<char> buffer = stackalloc char[64];
        unsafe
        {
            fixed (char* text = buffer)
            {
                // SFBS_FLAGS_ROUND_TO_NEAREST_DISPLAYED_DIGIT
                if (StrFormatByteSizeEx((ulong)value, 1, text, (uint)buffer.Length) == 0)
                {
                    return new string(text);
                }
            }
        }
        return value.ToString("N0", CultureInfo.CurrentCulture) + " bytes";
    }

    public static string Speed(long bytesPerSecond) => bytesPerSecond > 0 ? $"{Bytes(bytesPerSecond)}/s" : "–";

    public static string Date(DateTimeOffset date)
        => date == DateTimeOffset.MinValue ? "–" : date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// Length of a video or audio file, as a player shows it: 4:05, 1:02:03.
    public static string Playtime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= int.MaxValue) return "–";
        var time = TimeSpan.FromSeconds(Math.Floor(seconds));
        return seconds >= 3600 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                               : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    /// A short remaining time: "2 min 5 s", "1 h 4 min".
    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "–";
        var time = TimeSpan.FromSeconds(Math.Round(seconds));
        if (time.TotalHours >= 1) return $"{(int)time.TotalHours} h {time.Minutes} min";
        if (time.TotalMinutes >= 1) return $"{time.Minutes} min {time.Seconds} s";
        return $"{time.Seconds} s";
    }

    [LibraryImport("shlwapi.dll")]
    private static unsafe partial int StrFormatByteSizeEx(ulong size, int flags, char* buffer, uint length);
}
