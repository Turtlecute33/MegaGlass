// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using MegaGlass.Engine;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MegaGlass.UI;

/// The icons that File Explorer shows for each file type, made once per extension. They come
/// from the extension alone (the file need not exist), so no icon handler of another app runs.
/// UI thread.
public static unsafe partial class FileIcons
{
    private static readonly Dictionary<(string Key, bool Large), ImageSource?> cache = [];
    /// Many extensions have the same system icon (.001, .002 and so on): they share one bitmap.
    private static readonly Dictionary<(int Index, bool Large), ImageSource?> byIndex = [];

    /// `large`: for the grid and the details pane (up to 256 pixels); otherwise 32 pixels, for
    /// lists. Null when Windows has no icon (the views then draw a glyph).
    public static ImageSource? Icon(NodeItem item, bool large = false) => ForExtension(item.FileExtension, item.IsFolder, large);

    public static ImageSource? Icon(string name, bool isFolder, bool large = false)
        => ForExtension(Path.GetExtension(name).TrimStart('.').ToLowerInvariant(), isFolder, large);

    private static ImageSource? ForExtension(string ext, bool isFolder, bool large)
    {
        // Only plain extensions: whoever uploads a file chooses its name.
        if (ext.Length > 24 || ext.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-')) ext = "";
        string key = isFolder ? "/folder" : ext;
        if (cache.TryGetValue((key, large), out var icon)) return icon;
        try
        {
            icon = Make(isFolder ? "folder" : ext.Length > 0 ? "file." + ext : "file", isFolder, large);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"File icon {key}: {error.Message}");
            icon = null;
        }
        cache[(key, large)] = icon;
        return icon;
    }

    private static ImageSource? Make(string path, bool isFolder, bool large)
    {
        ShFileInfo info = default;
        uint attributes = isFolder ? FileAttributeDirectory : FileAttributeNormal;
        if (SHGetFileInfoW(path, attributes, &info, (uint)sizeof(ShFileInfo), ShgfiSysIconIndex | ShgfiUseFileAttributes) == 0) return null;
        var key = (info.IconIndex, large);
        if (byIndex.TryGetValue(key, out var shared)) return shared;
        Pixels? pixels = null;
        if (large)
        {
            pixels = Read(info.IconIndex, ShilJumbo);
            // Types without a 256 pixel icon get a small icon in the corner of the jumbo image:
            // the 48 pixel icon then looks better.
            if (pixels is { } jumbo && jumbo.ContentWidth <= 48 && jumbo.ContentHeight <= 48) pixels = Read(info.IconIndex, ShilExtraLarge);
        }
        pixels ??= Read(info.IconIndex, ShilLarge);
        if (pixels is not { } image) return byIndex[key] = null;
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        image.Data.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return byIndex[key] = bitmap;
    }

    /// Premultiplied BGRA pixels, and the size of the part that is not transparent.
    private sealed record Pixels(int Width, int Height, byte[] Data, int ContentWidth, int ContentHeight);

    private static Pixels? Read(int index, int list)
    {
        var iid = ImageListId;
        if (SHGetImageList(list, iid, out nint imageList) < 0 || imageList == 0) return null;
        nint icon = 0;
        try
        {
            // IImageList::GetIcon is the 11th method of the interface (after IUnknown's three).
            var vtable = *(nint**)imageList;
            var getIcon = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)vtable[10];
            if (getIcon(imageList, index, IldTransparent, &icon) < 0 || icon == 0) return null;
            return FromIcon(icon);
        }
        finally
        {
            if (icon != 0) DestroyIcon(icon);
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)imageList)[2];
            release(imageList);
        }
    }

    private static Pixels? FromIcon(nint icon)
    {
        IconInfo info;
        if (GetIconInfo(icon, &info) == 0) return null;
        try
        {
            if (info.Color == 0) return null;
            Bitmap bitmap;
            if (GetObjectW(info.Color, sizeof(Bitmap), &bitmap) == 0) return null;
            int width = bitmap.Width, height = Math.Abs(bitmap.Height);
            if (width <= 0 || height <= 0 || width > 512 || height > 512) return null;
            byte[] data = Bits(info.Color, width, height);
            bool hasAlpha = false;
            for (int i = 3; i < data.Length; i += 4)
            {
                if (data[i] != 0) { hasAlpha = true; break; }
            }
            if (!hasAlpha && info.Mask != 0)
            {
                // An old icon without alpha: its mask says which pixels show.
                byte[] mask = Bits(info.Mask, width, height);
                for (int i = 0; i < data.Length; i += 4) data[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
            }
            int right = 0, bottom = 0;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    byte alpha = data[i + 3];
                    if (alpha == 0)
                    {
                        data[i] = data[i + 1] = data[i + 2] = 0;
                        continue;
                    }
                    right = Math.Max(right, x + 1);
                    bottom = Math.Max(bottom, y + 1);
                    // WriteableBitmap takes premultiplied alpha; icons have straight alpha.
                    data[i] = (byte)(data[i] * alpha / 255);
                    data[i + 1] = (byte)(data[i + 1] * alpha / 255);
                    data[i + 2] = (byte)(data[i + 2] * alpha / 255);
                }
            }
            return new Pixels(width, height, data, right, bottom);
        }
        finally
        {
            if (info.Color != 0) DeleteObject(info.Color);
            if (info.Mask != 0) DeleteObject(info.Mask);
        }
    }

    /// The pixels of a bitmap as 32-bit top-down BGRA.
    private static byte[] Bits(nint bitmap, int width, int height)
    {
        byte[] data = new byte[width * height * 4];
        // A BITMAPINFO with room for a colour table.
        byte* header = stackalloc byte[sizeof(BitmapInfoHeader) + 256 * 4];
        new Span<byte>(header, sizeof(BitmapInfoHeader) + 256 * 4).Clear();
        var bmi = (BitmapInfoHeader*)header;
        bmi->Size = (uint)sizeof(BitmapInfoHeader);
        bmi->Width = width;
        bmi->Height = -height;
        bmi->Planes = 1;
        bmi->BitCount = 32;
        bmi->Compression = 0; // BI_RGB
        nint dc = GetDC(0);
        try
        {
            fixed (byte* bits = data) GetDIBits(dc, bitmap, 0, (uint)height, bits, header, 0 /* DIB_RGB_COLORS */);
        }
        finally
        {
            ReleaseDC(0, dc);
        }
        return data;
    }

    private const uint FileAttributeDirectory = 0x10, FileAttributeNormal = 0x80;
    private const uint ShgfiSysIconIndex = 0x4000, ShgfiUseFileAttributes = 0x10;
    private const int ShilLarge = 0, ShilExtraLarge = 2, ShilJumbo = 4;
    private const uint IldTransparent = 0x1;
    private static readonly Guid ImageListId = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public nint Mask;
        public nint Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfoW(string path, uint attributes, ShFileInfo* info, uint size, uint flags);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetImageList(int list, in Guid iid, out nint imageList);

    [LibraryImport("user32.dll")]
    private static partial int GetIconInfo(nint icon, IconInfo* info);

    [LibraryImport("user32.dll")]
    private static partial int DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial int GetObjectW(nint handle, int size, void* data);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(nint dc, nint bitmap, uint start, uint lines, void* bits, void* info, uint usage);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint handle);
}
