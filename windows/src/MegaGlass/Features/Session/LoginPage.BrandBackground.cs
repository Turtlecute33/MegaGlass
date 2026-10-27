// SPDX-License-Identifier: GPL-3.0-only
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MegaGlass.Features.Session;

/// A calm MEGA-red gradient behind the acrylic card of the login and the account load: the
/// 3 by 3 mesh gradient of the macOS app, drawn once into a small image that the GPU stretches.
public sealed partial class BrandBackground : UserControl
{
    private const int Pixels = 96;

    /// The colours of the mesh, row by row from the top left (as in the macOS app).
    private static readonly (double R, double G, double B)[] mesh =
    [
        (0.55, 0.0, 0.05), (0.851, 0.0, 0.027), (0.95, 0.35, 0.25),
        (0.25, 0.02, 0.08), (0.7, 0.05, 0.12), (0.851, 0.0, 0.027),
        (0.08, 0.02, 0.06), (0.3, 0.02, 0.1), (0.55, 0.0, 0.08),
    ];

    private static byte[]? pixels;

    public BrandBackground()
    {
        IsHitTestVisible = false;
        IsTabStop = false;
        var bitmap = new WriteableBitmap(Pixels, Pixels);
        (pixels ??= Render()).CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        Content = new Image { Source = bitmap, Stretch = Stretch.Fill };
    }

    /// BGRA pixels, with a smooth (Catmull-Rom) curve through the colours of each row and column.
    private static byte[] Render()
    {
        var result = new byte[Pixels * Pixels * 4];
        for (int y = 0; y < Pixels; y++)
        {
            double v = y / (double)(Pixels - 1) * 2;
            for (int x = 0; x < Pixels; x++)
            {
                double u = x / (double)(Pixels - 1) * 2;
                int index = (y * Pixels + x) * 4;
                result[index] = Channel(u, v, c => c.B);
                result[index + 1] = Channel(u, v, c => c.G);
                result[index + 2] = Channel(u, v, c => c.R);
                result[index + 3] = 0xFF;
            }
        }
        return result;
    }

    private static byte Channel(double u, double v, Func<(double R, double G, double B), double> channel)
    {
        Span<double> rows = stackalloc double[3];
        for (int row = 0; row < 3; row++)
        {
            rows[row] = Curve(channel(mesh[row * 3]), channel(mesh[row * 3 + 1]), channel(mesh[row * 3 + 2]), u);
        }
        double value = Curve(rows[0], rows[1], rows[2], v);
        return (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
    }

    /// A Catmull-Rom curve through three points at 0, 1 and 2 (the ends repeat).
    private static double Curve(double a, double b, double c, double t)
    {
        double p0, p1, p2, p3, s;
        if (t < 1) { p0 = a; p1 = a; p2 = b; p3 = c; s = t; }
        else { p0 = a; p1 = b; p2 = c; p3 = c; s = t - 1; }
        return 0.5 * (2 * p1 + (-p0 + p2) * s + (2 * p0 - 5 * p1 + 4 * p2 - p3) * s * s + (-p0 + 3 * p1 - 3 * p2 + p3) * s * s * s);
    }
}
