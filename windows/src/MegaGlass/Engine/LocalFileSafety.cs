// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;

namespace MegaGlass.Engine;

public static class LocalFileSafety
{
    /// Whoever uploads a file chooses its name. Direction marks can show "invoice‮fdp.exe"
    /// as "invoiceexe.pdf", and control characters and line breaks can hide a part of a name.
    /// Names on screen and on disk drop the marks and replace the controls with U+FFFD.
    public static string DisplayName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            int value = rune.Value;
            switch (value)
            {
                // Not U+200C and U+200D: emoji sequences and many scripts need them.
                case 0x061C or 0x200B or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x2069) or 0xFEFF:
                    continue;
                case (>= 0x00 and <= 0x1F) or (>= 0x7F and <= 0x9F) or 0x2028 or 0x2029:
                    builder.Append('�');
                    break;
                default:
                    builder.Append(rune.ToString());
                    break;
            }
        }
        return builder.ToString();
    }

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    ];

    /// The local name of a download or a preview: one path component that Windows accepts.
    /// The characters that NTFS does not allow become "_", a reserved device name ("CON",
    /// "nul.txt") gets a "_" in front, and the trailing dots and spaces that Windows removes go.
    public static string Filename(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (char c in DisplayName(name))
        {
            builder.Append(c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : c);
        }
        string cleaned = builder.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (cleaned.Length == 0) return "Untitled";
        string stem = cleaned.Split('.')[0].TrimEnd(' ');
        if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase)) cleaned = "_" + cleaned;
        return Shortened(cleaned);
    }

    /// NTFS, exFAT and FAT allow 255 UTF-16 units in a name. A longer name keeps its extension,
    /// and room stays for the " (2)" that the SDK adds when the name is already in use.
    private static string Shortened(string name, int limit = 240)
    {
        if (name.Length <= limit) return name;
        string ext = Path.GetExtension(name);
        string suffix = ext.Length is 0 or > 17 ? "" : ext;
        string stemSource = suffix.Length == 0 ? name : name[..^suffix.Length];
        int used = suffix.Length;
        var stem = new StringBuilder();
        // Whole characters (text elements) from the start, while they fit.
        var elements = StringInfo.GetTextElementEnumerator(stemSource);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            if (used + element.Length > limit) break;
            used += element.Length;
            stem.Append(element);
        }
        string result = stem.ToString().TrimEnd('.', ' ');
        return result.Length == 0 ? "Untitled" + suffix : result + suffix;
    }

    /// Marks a downloaded file as from the internet, as a browser does (the Mark of the Web):
    /// SmartScreen and Office then check it before it runs or opens. No origin URL: a link
    /// holds its key. False when the file has no mark after the call.
    public static bool MarkOfTheWeb(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            return true;
        }
        catch (Exception)
        {
            // A file system without alternate data streams (FAT, exFAT, some network shares).
            return false;
        }
    }

    public static void ValidateDownloadDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new IOException("Choose a folder on this PC for downloads.");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"The folder “{path}” does not exist.");
        // Writability can change at any time (permissions, a removed drive): check now.
        string probe = Path.Combine(path, $".megaglass-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            throw new UnauthorizedAccessException($"MegaGlass cannot write to “{path}”.", error);
        }
    }
}
