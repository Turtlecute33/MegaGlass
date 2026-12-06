// SPDX-License-Identifier: GPL-3.0-only
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MegaGlass.Features.Preview;

/// One page of the PDF view.
public sealed partial class PdfPageItem(int index, double aspect) : ObservableObject
{
    public int Index { get; } = index;
    /// The height of the page over its width.
    public double Aspect { get; } = aspect;
    [ObservableProperty] public partial double Width { get; set; }
    [ObservableProperty] public partial double Height { get; set; }
    [ObservableProperty] public partial ImageSource? Image { get; private set; }
    /// The width in pixels of the rendered picture; 0 when there is none.
    internal uint RenderedWidth { get; set; }

    /// The old picture leaves the GPU at once, after the view shows the new one.
    internal void SetImage(ImageSource? image)
    {
        var old = Image;
        Image = image;
        if (image is null) RenderedWidth = 0;
        (old as IDisposable)?.Dispose();
    }
}

/// The pages of a PDF (Windows.Data.Pdf) in a virtualized vertical list, at the width of the
/// view. The pages near the view are rendered on demand, again after a zoom or a resize.
public sealed partial class PdfView : UserControl
{
    /// At most 16 million pixels for each rendered page (64 MB).
    private const double MaxPixels = 16_000_000;
    private const double TopMargin = 16, Spacing = 12, SideMargin = 24;

    private PdfDocument? document;
    private IRandomAccessStream? stream;
    private List<PdfPageItem> pages = [];
    private double[] tops = [];
    private readonly HashSet<PdfPageItem> prepared = [];
    private readonly SemaphoreSlim renders = new(2, 2);
    private readonly DispatcherQueueTimer refresh;
    private double layoutWidth;
    private float renderedZoom = 1;
    private int generation;

    public PdfView()
    {
        InitializeComponent();
        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromMilliseconds(250);
        refresh.IsRepeating = false;
        refresh.Tick += (_, _) => RenderPrepared();
    }

    /// A PDF that needs a password to open.
    public static bool IsPasswordError(Exception error) => error.HResult == unchecked((int)0x8007052B);

    /// Opens a PDF file. Throws when Windows cannot read it. The view keeps the file open until Close.
    public async Task Open(string path, CancellationToken cancellation)
    {
        Close();
        int current = generation;
        IRandomAccessStream file = await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
        try
        {
            var loaded = await PdfDocument.LoadFromStreamAsync(file).AsTask(cancellation);
            var aspects = new double[loaded.PageCount];
            for (uint i = 0; i < loaded.PageCount; i++)
            {
                using (var page = loaded.GetPage(i))
                {
                    var size = page.Size;
                    aspects[i] = size.Width > 0 && size.Height > 0 ? size.Height / size.Width : 11 / 8.5;
                }
                // A long document: the window stays responsive while the sizes load.
                if (i % 64 == 63) await Task.Yield();
                cancellation.ThrowIfCancellationRequested();
            }
            if (current != generation) throw new OperationCanceledException();
            document = loaded;
            stream = file;
            pages = [.. aspects.Select((aspect, index) => new PdfPageItem(index, aspect))];
            layoutWidth = 0;
            Layout();
            Pages.ItemsSource = pages;
            Scroller.ChangeView(0, 0, 1, disableAnimation: true);
            renderedZoom = 1;
            UpdatePageLabel();
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// Lets the file go and frees the pictures.
    public void Close()
    {
        generation++;
        refresh.Stop();
        Pages.ItemsSource = null;
        foreach (var page in pages) page.SetImage(null);
        pages = [];
        tops = [];
        prepared.Clear();
        document = null;
        stream?.Dispose();
        stream = null;
        PageLabel.Text = "";
    }

    public void FocusView() => Scroller.Focus(FocusState.Programmatic);

    /// Zooms by `factor` (1: fit width again).
    public void Zoom(double factor)
    {
        float zoom = Scroller.ZoomFactor;
        float target = factor == 1 ? 1 : (float)Math.Clamp(zoom * factor, Scroller.MinZoomFactor, Scroller.MaxZoomFactor);
        // The same part of the page stays in view.
        Scroller.ChangeView(Scroller.HorizontalOffset / zoom * target, Scroller.VerticalOffset / zoom * target, target);
    }

    private void OnZoomOut(object sender, RoutedEventArgs e) => Zoom(1 / 1.25);
    private void OnZoomIn(object sender, RoutedEventArgs e) => Zoom(1.25);
    private void OnZoomFit(object sender, RoutedEventArgs e) => Zoom(1);

    /// Each page is as wide as the view; its height follows its own shape.
    private void Layout()
    {
        double available = Scroller.ActualWidth > 0 ? Scroller.ActualWidth : (Parent as FrameworkElement)?.ActualWidth ?? 800;
        double width = Math.Max(120, Math.Round(available - 2 * SideMargin));
        if (Math.Abs(width - layoutWidth) < 1) return;
        layoutWidth = width;
        tops = new double[pages.Count];
        double top = TopMargin;
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            page.Width = width;
            page.Height = Math.Round(width * page.Aspect);
            tops[i] = top;
            top += page.Height + Spacing;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (pages.Count == 0) return;
        double before = layoutWidth;
        Layout();
        if (layoutWidth != before) RestartRefresh();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdatePageLabel();
        if (e.IsIntermediate || Math.Abs(Scroller.ZoomFactor - renderedZoom) < 0.01) return;
        renderedZoom = Scroller.ZoomFactor;
        RestartRefresh();
    }

    private void RestartRefresh()
    {
        refresh.Stop();
        refresh.Start();
    }

    /// "Page 3 of 12": the page at the upper part of the view.
    private void UpdatePageLabel()
    {
        if (pages.Count == 0)
        {
            PageLabel.Text = "";
            return;
        }
        float zoom = Scroller.ZoomFactor;
        double position = (Scroller.VerticalOffset + Scroller.ViewportHeight * 0.3) / zoom;
        int index = Array.BinarySearch(tops, position);
        if (index < 0) index = Math.Max(0, ~index - 1);
        PageLabel.Text = $"Page {Math.Min(index, pages.Count - 1) + 1} of {pages.Count}";
    }

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index < 0 || args.Index >= pages.Count) return;
        var page = pages[args.Index];
        prepared.Add(page);
        Render(page).Forget();
    }

    private void OnElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if ((args.Element as FrameworkElement)?.DataContext is not PdfPageItem page)
        {
            int index = sender.GetElementIndex(args.Element);
            if (index < 0 || index >= pages.Count) return;
            page = pages[index];
        }
        // Pages far from the view keep no picture.
        prepared.Remove(page);
        page.SetImage(null);
    }

    private void RenderPrepared()
    {
        foreach (var page in prepared.ToList()) Render(page).Forget();
    }

    /// Renders a page at the size that it shows at, in physical pixels.
    private async Task Render(PdfPageItem page)
    {
        if (document is not { } pdf) return;
        double scale = (XamlRoot?.RasterizationScale ?? 1) * Scroller.ZoomFactor;
        double width = page.Width * scale, height = page.Height * scale;
        if (width * height > MaxPixels)
        {
            double factor = Math.Sqrt(MaxPixels / (width * height));
            width *= factor;
            height *= factor;
        }
        uint pixelWidth = (uint)Math.Max(1, Math.Round(width)), pixelHeight = (uint)Math.Max(1, Math.Round(height));
        if (page.Image is not null && page.RenderedWidth == pixelWidth) return;
        int current = generation;
        await renders.WaitAsync();
        try
        {
            // The page can leave the view while it waits.
            if (current != generation || !prepared.Contains(page)) return;
            using var output = new InMemoryRandomAccessStream();
            using (var pdfPage = pdf.GetPage((uint)page.Index))
            {
                await pdfPage.RenderToStreamAsync(output, new PdfPageRenderOptions
                {
                    DestinationWidth = pixelWidth,
                    DestinationHeight = pixelHeight,
                    BitmapEncoderId = BitmapEncoder.BmpEncoderId,
                });
            }
            if (current != generation || !prepared.Contains(page)) return;
            output.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(output);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            if (current != generation || !prepared.Contains(page))
            {
                source.Dispose();
                return;
            }
            page.SetImage(source);
            page.RenderedWidth = pixelWidth;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"PDF page {page.Index + 1}: {error.Message}");
        }
        finally
        {
            renders.Release();
        }
    }
}
