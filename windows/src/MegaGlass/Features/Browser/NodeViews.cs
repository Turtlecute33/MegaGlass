// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.UI;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace MegaGlass.Features.Browser;

/// Segoe Fluent Icons glyphs of the browser that the shared Glyphs class does not have.
internal static class BrowserGlyphs
{
    public const string NewFolder = "";
    public const string Sort = "";
    public const string View = "";
    public const string Open = "";
    public const string Import = "";
    public const string Edit = "";
    public const string Versions = "";
    public const string Stack = "";
    public const string ChevronUp = "";
    public const string ChevronDown = "";
    public const string Share = "";
}

/// A file icon, or the file's thumbnail. A thumbnail decoded before shows at once; others load
/// in the background and stop when the cell is recycled or shows another item.
public sealed partial class NodeIcon : Grid
{
    private readonly Image icon = new() { Stretch = Stretch.Uniform };
    private readonly FontIcon glyph = new() { Visibility = Visibility.Collapsed };
    private readonly Border picture = new() { Visibility = Visibility.Collapsed };
    private readonly ImageBrush brush = new() { Stretch = Stretch.UniformToFill };
    private CancellationTokenSource? loading;
    private NodeItem? item;
    private ThumbnailStore? store;
    private NodeRef? node;
    private double size;
    private double? cornerRadius;

    public NodeIcon() : this(20) { }

    /// `cornerRadius`: of the thumbnail; null for a radius that follows the size.
    public NodeIcon(double size, double? cornerRadius = null)
    {
        this.cornerRadius = cornerRadius;
        picture.Background = brush;
        Children.Add(icon);
        Children.Add(glyph);
        Children.Add(picture);
        IconSize = size;
        Loaded += (_, _) => { if (item is not null && loading is null && picture.Visibility != Visibility.Visible) LoadThumbnail(); };
        // Not when the element came back already (Unloaded can arrive after the next Loaded).
        Unloaded += (_, _) => { if (!IsLoaded) Cancel(); };
    }

    public double IconSize
    {
        get => size;
        set
        {
            if (size == value) return;
            size = value;
            Width = Height = value;
            picture.CornerRadius = new CornerRadius(cornerRadius ?? Math.Round(value * 0.16));
            glyph.FontSize = Math.Max(12, value * 0.8);
            if (item is { } shown) Show(shown, store, node);
        }
    }

    /// The icons of the grid and the details pane come from the large shell icons.
    private bool Large => size > 40;

    /// The width the thumbnails decode to: two sizes, so the list and the grid share images.
    private int DecodeWidth => Large ? 256 : 80;

    /// `node`: a node that the engine cannot look up by handle (a file link).
    public void Show(NodeItem item, ThumbnailStore? store, NodeRef? node = null)
    {
        Cancel();
        this.item = item;
        this.store = store;
        this.node = node;
        if (FileIcons.Icon(item, Large) is { } source)
        {
            icon.Source = source;
            icon.Visibility = Visibility.Visible;
            glyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            icon.Source = null;
            icon.Visibility = Visibility.Collapsed;
            glyph.Glyph = item.IsFolder ? Glyphs.Folder : Glyphs.Document;
            glyph.Visibility = Visibility.Visible;
        }
        if (item.HasThumbnail && store is not null && ImageCache.Get(store, item.Id, DecodeWidth) is { } cached)
        {
            ShowPicture(cached);
            return;
        }
        brush.ImageSource = null;
        picture.Visibility = Visibility.Collapsed;
        LoadThumbnail();
    }

    /// For a recycled cell: stops the load and forgets the item.
    public void Clear()
    {
        Cancel();
        item = null;
        node = null;
        brush.ImageSource = null;
        picture.Visibility = Visibility.Collapsed;
    }

    private void Cancel()
    {
        loading?.Cancel();
        loading = null;
    }

    private void ShowPicture(ImageSource image)
    {
        brush.ImageSource = image;
        picture.Visibility = Visibility.Visible;
        icon.Visibility = Visibility.Collapsed;
        glyph.Visibility = Visibility.Collapsed;
    }

    private void LoadThumbnail()
    {
        if (item is not { HasThumbnail: true } shown || store is null) return;
        var cancel = loading = new CancellationTokenSource();
        Fetch(shown, store, node, DecodeWidth, cancel).Forget();
    }

    private async Task Fetch(NodeItem shown, ThumbnailStore source, NodeRef? owner, int width, CancellationTokenSource cancel)
    {
        try
        {
            string? path = await source.Thumbnail(shown.Id, owner, cancel.Token);
            if (path is null || cancel.IsCancellationRequested) return;
            var image = await ImageCache.Load(source, shown.Id, width, path, cancel.Token);
            if (image is null || cancel.IsCancellationRequested || !ReferenceEquals(item, shown)) return;
            ShowPicture(image);
        }
        finally
        {
            if (loading == cancel) loading = null;
            cancel.Dispose();
        }
    }
}

/// Small status marks after a name: link, shared, favourite, taken down, label.
public sealed partial class NodeBadges : StackPanel
{
    private readonly FontIcon link = Badge(Glyphs.Link, "Public link");
    private readonly FontIcon shared = Badge(Glyphs.People, "Shared");
    private readonly FontIcon favourite = Badge(Glyphs.HeartFill, "Favourite");
    private readonly FontIcon takenDown = Badge(Glyphs.Error, "Taken down");
    private readonly Ellipse label = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };

    public NodeBadges()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 4;
        VerticalAlignment = VerticalAlignment.Center;
        favourite.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE9, 0x3E, 0x7B));
        favourite.Opacity = 1;
        takenDown.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE5, 0x38, 0x3D));
        takenDown.Opacity = 1;
        Children.Add(link);
        Children.Add(shared);
        Children.Add(favourite);
        Children.Add(takenDown);
        Children.Add(label);
    }

    private static FontIcon Badge(string glyph, string name)
    {
        // Secondary marks: the text colour of the row, lighter (it follows the theme).
        var icon = new FontIcon { Glyph = glyph, FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(icon, name);
        ToolTipService.SetToolTip(icon, name);
        return icon;
    }

    public void Show(NodeItem item)
    {
        link.Visibility = item.IsExported ? Visibility.Visible : Visibility.Collapsed;
        shared.Visibility = item.IsShared ? Visibility.Visible : Visibility.Collapsed;
        favourite.Visibility = item.IsFavourite ? Visibility.Visible : Visibility.Collapsed;
        takenDown.Visibility = item.IsTakenDown ? Visibility.Visible : Visibility.Collapsed;
        var nodeLabel = Enum.IsDefined((NodeLabel)item.Label) ? (NodeLabel)item.Label : NodeLabel.None;
        if (nodeLabel == NodeLabel.None)
        {
            label.Visibility = Visibility.Collapsed;
        }
        else
        {
            label.Fill = new SolidColorBrush(nodeLabel.Color());
            ToolTipService.SetToolTip(label, nodeLabel.Title());
            label.Visibility = Visibility.Visible;
        }
        bool any = item.IsExported || item.IsShared || item.IsFavourite || item.IsTakenDown || nodeLabel != NodeLabel.None;
        Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// The length of a video on its thumbnail.
public sealed partial class DurationBadge : Grid
{
    private readonly TextBlock text = new()
    {
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Colors.White),
    };

    public DurationBadge()
    {
        Padding = new Thickness(6, 1, 6, 2);
        CornerRadius = new CornerRadius(8);
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xA6, 0x14, 0x14, 0x14));
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Bottom;
        IsHitTestVisible = false;
        Children.Add(text);
    }

    public void Show(int seconds)
    {
        text.Text = Format.Playtime(seconds);
        Visibility = seconds > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}

/// The widths of the list columns, shared by the header and the rows. Narrow windows hide the
/// less important columns, as File Explorer does.
public sealed class ListColumns
{
    public const double NameMinimum = 200;
    public double Modified { get; private set; } = 160;
    public double Type { get; private set; } = 150;
    public double Size { get; private set; } = 90;
    public double Length { get; private set; } = 64;

    /// True when the widths changed.
    public bool Fit(double available)
    {
        double modified = available >= 460 ? 160 : 0;
        double type = available >= 620 ? 150 : 0;
        double length = available >= 720 ? 64 : 0;
        if (modified == Modified && type == Type && length == Length) return false;
        Modified = modified;
        Type = type;
        Length = length;
        return true;
    }

    public void Apply(Grid grid)
    {
        double[] widths = [0, Modified, Type, Size, Length];
        for (int i = 1; i < widths.Length; i++) grid.ColumnDefinitions[i].Width = new GridLength(widths[i]);
        // A grid does not clip its cells: the content of a hidden column must go too.
        foreach (var child in grid.Children)
        {
            int column = Grid.GetColumn((FrameworkElement)child);
            if (column >= 1 && column < widths.Length) child.Visibility = widths[column] > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
