// SPDX-License-Identifier: GPL-3.0-only
using static MegaGlass.Features.Tray.TrayNative;

namespace MegaGlass.Features.Tray;

/// The three icons of the notification area at one size: the app icon, and the app icon with a
/// badge for activity (blue, arrows) or for a sync that needs you (amber, "!"). The badges are
/// drawn into the pixels with anti-aliased shapes: GDI drawing would lose the alpha channel.
internal sealed unsafe class TrayIconImages : IDisposable
{
    public int Size { get; }
    public nint Idle { get; }
    public nint Busy { get; }
    public nint Attention { get; }

    private TrayIconImages(int size, nint idle, nint busy, nint attention)
    {
        Size = size;
        Idle = idle;
        Busy = busy;
        Attention = attention;
    }

    public nint For(TrayIconState state) => state switch
    {
        TrayIconState.Busy => Busy,
        TrayIconState.Attention => Attention,
        _ => Idle,
    };

    public static TrayIconImages Create(int size)
    {
        size = Math.Clamp(size, 16, 256);
        uint[] pixels = BasePixels(size) ?? Fallback(size);
        return new TrayIconImages(size, MakeIcon(pixels, size), MakeIcon(WithBadge(pixels, size, TrayIconState.Busy), size),
                                  MakeIcon(WithBadge(pixels, size, TrayIconState.Attention), size));
    }

    public void Dispose()
    {
        foreach (nint icon in new[] { Idle, Busy, Attention })
        {
            if (icon != 0) DestroyIcon(icon);
        }
    }

    // MARK: Pixels (BGRA, straight alpha, top-down rows)

    /// The app icon at this size: Assets\MegaGlass.ico, else the icon inside the program.
    private static uint[]? BasePixels(int size)
    {
        string file = Path.Combine(AppContext.BaseDirectory, "Assets", "MegaGlass.ico");
        nint icon = File.Exists(file) ? LoadImageFromFile(0, file, IMAGE_ICON, size, size, LR_LOADFROMFILE) : 0;
        // 32512: the resource ID of the .NET application icon.
        if (icon == 0) icon = LoadImageResource(GetModuleHandleW(null), 32512, IMAGE_ICON, size, size, 0);
        if (icon == 0) return null;
        try
        {
            return ReadIcon(icon, size);
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    private static uint[]? ReadIcon(nint icon, int size)
    {
        IconInfo info;
        if (!GetIconInfo(icon, &info)) return null;
        try
        {
            if (info.Color == 0) return null;
            Bitmap bitmap;
            if (GetObjectW(info.Color, sizeof(Bitmap), &bitmap) == 0 || bitmap.Width != size || Math.Abs(bitmap.Height) != size) return null;
            var pixels = ReadBitmap(info.Color, size);
            if (pixels is null) return null;
            // An icon without alpha: its mask says which pixels show.
            if (pixels.All(p => p >> 24 == 0))
            {
                var mask = info.Mask != 0 ? ReadBitmap(info.Mask, size) : null;
                for (int i = 0; i < pixels.Length; i++)
                {
                    bool transparent = mask is not null && (mask[i] & 0xFFFFFF) != 0;
                    pixels[i] = transparent ? 0 : pixels[i] | 0xFF000000;
                }
            }
            return pixels;
        }
        finally
        {
            if (info.Color != 0) DeleteObject(info.Color);
            if (info.Mask != 0) DeleteObject(info.Mask);
        }
    }

    private static uint[]? ReadBitmap(nint bitmap, int size)
    {
        var pixels = new uint[size * size];
        var header = new BitmapInfo
        {
            Header = new BitmapInfoHeader { Size = (uint)sizeof(BitmapInfoHeader), Width = size, Height = -size, Planes = 1, BitCount = 32 },
        };
        nint dc = GetDC(0);
        try
        {
            fixed (uint* data = pixels)
            {
                return GetDIBits(dc, bitmap, 0, (uint)size, data, &header, 0) == size ? pixels : null;
            }
        }
        finally
        {
            ReleaseDC(0, dc);
        }
    }

    /// A red disc, if no app icon can be loaded.
    private static uint[] Fallback(int size)
    {
        var pixels = new uint[size * size];
        float r = size / 2f - 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float coverage = Disc(x + 0.5f, y + 0.5f, size / 2f, size / 2f, r);
                if (coverage > 0) pixels[y * size + x] = Over(0, 0xD2, 0x1F, 0x24, coverage);
            }
        }
        return pixels;
    }

    internal static uint[] WithBadge(uint[] source, int size, TrayIconState state)
    {
        var pixels = (uint[])source.Clone();
        // The badge fills the bottom-right corner, with a clear ring that parts it from the icon.
        float radius = size * 0.31f;
        float cx = size - radius, cy = size - radius;
        float gap = Math.Max(1f, size / 16f);
        (byte r, byte g, byte b) fill = state == TrayIconState.Attention ? ((byte)0xFF, (byte)0xB9, (byte)0x00) : ((byte)0x00, (byte)0x78, (byte)0xD4);
        (byte r, byte g, byte b) mark = state == TrayIconState.Attention ? ((byte)0x1A, (byte)0x1A, (byte)0x1A) : ((byte)0xFF, (byte)0xFF, (byte)0xFF);
        float stroke = Math.Max(1f, radius * 0.24f);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                float ring = Disc(px, py, cx, cy, radius + gap);
                if (ring <= 0) continue;
                int i = y * size + x;
                uint pixel = pixels[i];
                // Clears the icon under the ring.
                float alpha = (pixel >> 24) / 255f * (1 - ring);
                pixel = (pixel & 0x00FFFFFF) | ((uint)Math.Round(alpha * 255) << 24);
                pixel = Over(pixel, fill.r, fill.g, fill.b, Disc(px, py, cx, cy, radius));
                // The mark, in units of the badge radius around its centre.
                float u = (px - cx) / radius, v = (py - cy) / radius;
                float half = stroke / 2 / radius;
                float coverage = state == TrayIconState.Attention ? ExclamationMark(u, v, half, radius) : Arrows(u, v, half, radius);
                pixel = Over(pixel, mark.r, mark.g, mark.b, coverage * Disc(px, py, cx, cy, radius));
                pixels[i] = pixel;
            }
        }
        return pixels;
    }

    /// An up arrow on the left and a down arrow on the right: transfers and syncs.
    private static float Arrows(float u, float v, float half, float radius)
    {
        float up = Math.Max(Segment(u, v, -0.32f, 0.52f, -0.32f, -0.48f, half, radius),
                   Math.Max(Segment(u, v, -0.32f, -0.52f, -0.60f, -0.20f, half, radius),
                            Segment(u, v, -0.32f, -0.52f, -0.04f, -0.20f, half, radius)));
        float down = Math.Max(Segment(u, v, 0.32f, -0.52f, 0.32f, 0.48f, half, radius),
                     Math.Max(Segment(u, v, 0.32f, 0.52f, 0.04f, 0.20f, half, radius),
                              Segment(u, v, 0.32f, 0.52f, 0.60f, 0.20f, half, radius)));
        return Math.Max(up, down);
    }

    private static float ExclamationMark(float u, float v, float half, float radius)
    {
        float bar = Segment(u, v, 0, -0.52f, 0, 0.10f, half * 1.25f, radius);
        float dot = Disc(u * radius, v * radius, 0, 0.48f * radius, half * 1.35f * radius);
        return Math.Max(bar, dot);
    }

    /// Coverage of a line with round ends from (ax, ay) to (bx, by), in badge units.
    private static float Segment(float u, float v, float ax, float ay, float bx, float by, float half, float radius)
    {
        float dx = bx - ax, dy = by - ay;
        float t = Math.Clamp(((u - ax) * dx + (v - ay) * dy) / (dx * dx + dy * dy), 0, 1);
        float ex = u - (ax + t * dx), ey = v - (ay + t * dy);
        float distance = MathF.Sqrt(ex * ex + ey * ey) * radius;
        return Math.Clamp(half * radius - distance + 0.5f, 0, 1);
    }

    /// Coverage of a pixel centre by a disc, with one pixel of anti-aliasing.
    private static float Disc(float x, float y, float cx, float cy, float radius)
    {
        float dx = x - cx, dy = y - cy;
        return Math.Clamp(radius - MathF.Sqrt(dx * dx + dy * dy) + 0.5f, 0, 1);
    }

    /// Paints a colour with `coverage` over a pixel (straight alpha).
    private static uint Over(uint pixel, byte r, byte g, byte b, float coverage)
    {
        if (coverage <= 0) return pixel;
        float da = (pixel >> 24) / 255f;
        float outA = coverage + da * (1 - coverage);
        if (outA <= 0) return 0;
        float Blend(float source, uint shift) => (source * coverage + ((pixel >> (int)shift) & 0xFF) * da * (1 - coverage)) / outA;
        uint nr = (uint)Math.Round(Blend(r, 16)), ng = (uint)Math.Round(Blend(g, 8)), nb = (uint)Math.Round(Blend(b, 0));
        return ((uint)Math.Round(outA * 255) << 24) | (nr << 16) | (ng << 8) | nb;
    }

    private static nint MakeIcon(uint[] pixels, int size)
    {
        var header = new BitmapInfo
        {
            Header = new BitmapInfoHeader { Size = (uint)sizeof(BitmapInfoHeader), Width = size, Height = -size, Planes = 1, BitCount = 32 },
        };
        void* bits;
        nint dc = GetDC(0);
        nint color = CreateDIBSection(dc, &header, 0, &bits, 0, 0);
        ReleaseDC(0, dc);
        if (color == 0) return 0;
        fixed (uint* data = pixels) Buffer.MemoryCopy(data, bits, (long)size * size * 4, (long)size * size * 4);
        // An empty AND mask: the alpha channel of the colour bitmap decides.
        var maskBits = new byte[(size + 15) / 16 * 2 * size];
        nint mask;
        fixed (byte* data = maskBits) mask = CreateBitmap(size, size, 1, 1, data);
        var info = new IconInfo { IsIcon = 1, Mask = mask, Color = color };
        nint icon = CreateIconIndirect(&info);
        DeleteObject(color);
        if (mask != 0) DeleteObject(mask);
        return icon;
    }
}
