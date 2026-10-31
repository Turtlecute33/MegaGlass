// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace MegaGlass.Features.Browser;

/// The mouse and typing in the list and the grid, as in File Explorer: drag selection, Ctrl +
/// wheel for the size of the view, and typing to find a name.
public sealed partial class BrowserPage
{
    /// A drag selection, from the press of the left button to its release.
    private sealed class Marquee(ListViewBase view, Point origin, HashSet<ulong> kept)
    {
        public ListViewBase View { get; } = view;
        /// Where the press was, in the items panel: it moves with the items when they scroll.
        public Point Origin { get; } = origin;
        /// With Ctrl or Shift, the items that were selected before stay selected.
        public HashSet<ulong> Kept { get; } = kept;
        /// The pointer, in the view.
        public Point Last { get; set; }
        public Pointer? Captured { get; set; }
        /// What holds the capture: the row or cell under the pointer when the drag starts, or the view.
        public UIElement? Holder { get; set; }
        public ScrollViewer? Scroller { get; set; }
        /// Where the items are in the items panel.
        public ItemsLayout? Layout { get; set; }
        /// The indices of the items in the rectangle.
        public List<int>? Hits { get; set; }
        /// The selection that the drag made.
        public HashSet<ulong>? Selection { get; set; }
    }

    /// How far the pointer moves before a press becomes a drag selection (SM_CXDRAG).
    private const double DragDistance = 4;

    private Marquee? marquee;
    private DispatcherQueueTimer? marqueeScroll;
    private int wheelDelta;
    private string typed = "";
    private long typedAt;

    private void AddInputHandlers()
    {
        foreach (var view in new ListViewBase[] { ItemList, ItemGrid })
        {
            // The rows and cells handle the presses of their items.
            view.AddHandler(PointerPressedEvent, new PointerEventHandler(OnViewPointerPressed), handledEventsToo: true);
            view.AddHandler(PointerMovedEvent, new PointerEventHandler(OnViewPointerMoved), handledEventsToo: true);
            view.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnViewPointerReleased), handledEventsToo: true);
            view.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnViewPointerReleased), handledEventsToo: true);
            view.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnViewPointerCaptureLost), handledEventsToo: true);
        }
        ContentHost.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnContentWheelChanged), handledEventsToo: true);
        ContentHost.CharacterReceived += OnContentCharacterReceived;
        // The rectangles stay inside the list.
        MarqueeLayer.SizeChanged += (_, e) => MarqueeLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }

    // MARK: Drag selection

    private void OnViewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var view = ActiveView;
        if (!ReferenceEquals(sender, view) || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = e.GetCurrentPoint(view);
        if (point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed || view.ItemsPanelRoot is not { } panel
            || e.OriginalSource is not DependencyObject source || IsOnScrollBar(source, view)) return;
        EndMarquee();
        bool adds = (e.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) != 0;
        // As File Explorer: a click on empty space clears the selection.
        if (!adds && ContainerOf(source) is null && model.Selection.Count > 0) model.Selection = new HashSet<ulong>();
        var origin = view.TransformToVisual(panel).TransformPoint(point.Position);
        marquee = new Marquee(view, origin, adds ? model.Selection.ToHashSet() : []) { Last = point.Position };
    }

    private void OnViewPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (marquee is not { } m || !ReferenceEquals(sender, m.View)) return;
        var point = e.GetCurrentPoint(m.View);
        if (!point.Properties.IsLeftButtonPressed)
        {
            // The release went elsewhere.
            EndMarquee();
            return;
        }
        m.Last = point.Position;
        if (m.Captured is null)
        {
            if (m.View.ItemsPanelRoot is not { } panel) return;
            var at = m.View.TransformToVisual(panel).TransformPoint(m.Last);
            if (Math.Abs(at.X - m.Origin.X) < DragDistance && Math.Abs(at.Y - m.Origin.Y) < DragDistance) return;
            // From the item under the press too: the drag selects, the item does not.
            // The row or cell under the pointer holds the capture, and gets the release: with the
            // capture on the view, it keeps the look of the pointer over it after the drag.
            m.Holder = ContainerOf(e.OriginalSource as DependencyObject) ?? (UIElement)m.View;
            if (!m.Holder.CapturePointer(e.Pointer))
            {
                marquee = null;
                return;
            }
            m.Captured = e.Pointer;
            m.Scroller = ScrollerOf(m.View);
            if (m.Scroller is not null) m.Scroller.ViewChanged += OnMarqueeViewChanged;
            if (marqueeScroll is null)
            {
                marqueeScroll = DispatcherQueue.CreateTimer();
                marqueeScroll.Interval = TimeSpan.FromMilliseconds(30);
                marqueeScroll.Tick += (_, _) => ScrollMarquee();
            }
            marqueeScroll.Start();
        }
        e.Handled = true;
        UpdateMarquee();
    }

    private void OnViewPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (marquee is not { } m || !ReferenceEquals(sender, m.View)) return;
        EndMarquee();
        if (m.Selection is not { } selection || m.Hits is not [_, ..] hits) return;
        // A release on the row that holds the capture is a click for the list: the drag decides.
        if (!selection.SetEquals(model.Selection)) model.Selection = selection;
        // Shift + click and Shift + arrows go on from the item where the drag started, and the keys
        // from the item next to the pointer, which has the focus.
        bool down = m.View.ItemsPanelRoot is { } panel && m.View.TransformToVisual(panel).TransformPoint(m.Last).Y >= m.Origin.Y;
        ApplySelectionToView(anchor: down ? hits[0] : hits[^1]);
        (m.View.ContainerFromIndex(down ? hits[^1] : hits[0]) as Control)?.Focus(FocusState.Pointer);
    }

    private void OnViewPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (marquee is not { Captured: { } pointer } m || !ReferenceEquals(e.OriginalSource, m.Holder)) return;
        // When the row that holds it loses it while the button is down (the view can recycle the
        // row as it scrolls), the view takes it.
        if (!ReferenceEquals(m.Holder, m.View))
        {
            m.Holder = m.View;
            if (m.View.CapturePointer(pointer)) return;
        }
        EndMarquee();
    }

    private void OnMarqueeViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateMarquee();

    /// Draws the rectangle and selects the items that it touches, and the items kept.
    private void UpdateMarquee()
    {
        if (marquee is not { Captured: not null } m) return;
        if (!ReferenceEquals(m.View, ActiveView) || m.View.ItemsPanelRoot is not { } panel)
        {
            EndMarquee();
            return;
        }
        var current = m.View.TransformToVisual(panel).TransformPoint(m.Last);
        var toLayer = panel.TransformToVisual(MarqueeLayer);
        var box = new Rect(toLayer.TransformPoint(m.Origin), toLayer.TransformPoint(current));
        Canvas.SetLeft(MarqueeBox, box.X);
        Canvas.SetTop(MarqueeBox, box.Y);
        MarqueeBox.Width = box.Width;
        MarqueeBox.Height = box.Height;
        MarqueeBox.Visibility = Visibility.Visible;

        // Measured once: while the view scrolls, the rows of the new place are not realized yet.
        var hits = (m.Layout ??= MeasureItems(m.View, panel)) is { } layout ? layout.Hits(new Rect(m.Origin, current), items.Count).ToList() : [];
        if (m.Hits is not null && hits.SequenceEqual(m.Hits)) return;
        m.Hits = hits;
        var selection = new HashSet<ulong>(m.Kept);
        foreach (int index in hits) selection.Add(items[index].Id);
        m.Selection = selection;
        if (!selection.SetEquals(model.Selection)) model.Selection = selection;
    }

    /// Beyond the top or bottom edge of the view, the view scrolls: faster when the pointer is further away.
    private void ScrollMarquee()
    {
        if (marquee is not { Captured: not null, Scroller: { } scroller } m)
        {
            marqueeScroll?.Stop();
            return;
        }
        double y = m.Last.Y, height = m.View.ActualHeight;
        double distance = y < 0 ? y : y > height ? y - height : 0;
        if (distance != 0) scroller.ChangeView(null, scroller.VerticalOffset + Math.Clamp(distance / 2, -60, 60), null, disableAnimation: true);
    }

    private void EndMarquee()
    {
        if (marquee is not { } m) return;
        marquee = null;
        if (m.Captured is not { } pointer) return;
        marqueeScroll?.Stop();
        if (m.Scroller is not null) m.Scroller.ViewChanged -= OnMarqueeViewChanged;
        MarqueeBox.Visibility = Visibility.Collapsed;
        m.Holder?.ReleasePointerCapture(pointer);
    }

    private static bool IsOnScrollBar(DependencyObject element, DependencyObject view)
    {
        for (var current = element; current is not null && current != view; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollBar) return true;
        }
        return false;
    }

    private static ScrollViewer? ScrollerOf(DependencyObject element)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is ScrollViewer scroller) return scroller;
            if (ScrollerOf(child) is { } inner) return inner;
        }
        return null;
    }

    /// Where the items are in the panel, from one realized container: all rows, and all cells,
    /// have the same size.
    private static ItemsLayout? MeasureItems(ListViewBase view, Panel panel)
    {
        // The grid has an ItemsWrapGrid (BrowserPage.xaml), the list the ItemsStackPanel of ListView.
        var grid = view is GridView ? WinUI.As<ItemsWrapGrid>(panel) : null;
        int first = grid?.FirstCacheIndex ?? WinUI.As<ItemsStackPanel>(panel)?.FirstCacheIndex ?? -1;
        if (first < 0 || view.ContainerFromIndex(first) is not FrameworkElement container) return null;
        var at = container.TransformToVisual(panel).TransformPoint(default);
        double width = container.ActualWidth, height = container.ActualHeight;
        if (grid is not null)
        {
            double stepX = double.IsNaN(grid.ItemWidth) ? width : grid.ItemWidth;
            double stepY = double.IsNaN(grid.ItemHeight) ? height : grid.ItemHeight;
            if (stepX <= 0) return null;
            int columns = Math.Max(1, (int)((grid.ActualWidth + 0.5) / stepX));
            return new ItemsLayout(at.X - first % columns * stepX, at.Y - first / columns * stepY, width, height, stepX, stepY, columns);
        }
        double step = view.ContainerFromIndex(first + 1) is FrameworkElement next
            ? next.TransformToVisual(panel).TransformPoint(default).Y - at.Y
            : height;
        return new ItemsLayout(at.X, at.Y - first * step, width, height, width, step, 1);
    }

    // MARK: Ctrl + wheel

    /// As File Explorer: the list, then the grid from small to large icons.
    private void OnContentWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(ContentHost).Properties;
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) == 0 || properties.IsHorizontalMouseWheel) return;
        e.Handled = true;
        // A notch of the wheel is 120; touchpads send smaller steps.
        wheelDelta += properties.MouseWheelDelta;
        if (Math.Abs(wheelDelta) < 120) return;
        int direction = Math.Sign(wheelDelta);
        wheelDelta = 0;
        int size = settings.ViewModeOf(model) == BrowserViewMode.Grid ? NearestGridSize() + 1 : 0;
        int next = Math.Clamp(size + direction, 0, GridSizes.Length);
        if (next == size) return;
        if (next > 0) settings.GridSize = GridSizes[next - 1].Size;
        settings.SetViewMode(next > 0 ? BrowserViewMode.Grid : BrowserViewMode.List, model);
    }

    // MARK: Typing

    /// Typing selects the next item whose name starts with the letters typed.
    private void OnContentCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        var view = ActiveView;
        char character = e.Character;
        if (e.Handled || char.IsControl(character) || char.IsSurrogate(character) || XamlRoot is not { } root
            || e.OriginalSource is not DependencyObject source || !IsInside(source, view)) return;
        long now = Environment.TickCount64;
        if (now - typedAt > 1000) typed = "";
        typedAt = now;
        // Space alone selects the focused item, as in all lists.
        if (typed.Length == 0 && character == ' ') return;
        typed += character;
        var focused = ContainerOf(FocusManager.GetFocusedElement(root) as DependencyObject);
        int current = focused is null ? -1 : view.IndexFromContainer(focused);
        if (TypeAhead.Find(items, typed, current) is not { } index) return;
        e.Handled = true;
        var item = items[index];
        model.Selection = new HashSet<ulong> { item.Id };
        view.ScrollIntoView(item);
        view.UpdateLayout();
        (view.ContainerFromIndex(index) as Control)?.Focus(FocusState.Keyboard);
    }
}

/// Where the items of a list or a grid are in the items panel: all the same size, in rows of
/// `Columns`, `StepX` and `StepY` apart. (X, Y) is the corner of the first item.
internal readonly record struct ItemsLayout(double X, double Y, double Width, double Height, double StepX, double StepY, int Columns)
{
    /// The indices of the items, of `count`, that `area` touches, in order.
    public IEnumerable<int> Hits(Rect area, int count)
    {
        if (count <= 0 || Columns <= 0 || StepX <= 0 || StepY <= 0) yield break;
        int rows = (count + Columns - 1) / Columns;
        int top = Math.Max(0, (int)Math.Floor((area.Top - Y - Height) / StepY) + 1);
        int bottom = Math.Min(rows - 1, (int)Math.Ceiling((area.Bottom - Y) / StepY) - 1);
        int left = Math.Max(0, (int)Math.Floor((area.Left - X - Width) / StepX) + 1);
        int right = Math.Min(Columns - 1, (int)Math.Ceiling((area.Right - X) / StepX) - 1);
        for (int row = top; row <= bottom; row++)
        {
            for (int column = left; column <= right; column++)
            {
                int index = row * Columns + column;
                if (index < count) yield return index;
            }
        }
    }
}

/// Type to find, as in File Explorer.
internal static class TypeAhead
{
    /// The index of the item to select for the letters typed, or null. `current`: the index of
    /// the focused item, -1 for none. The same letter again goes to the next name with that letter.
    public static int? Find(IReadOnlyList<NodeItem> items, string typed, int current)
    {
        if (items.Count == 0 || typed.Length == 0) return null;
        if (typed.Length > 1 && Search(typed, Math.Max(current, 0)) is { } match) return match;
        bool sameLetter = typed.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(typed[0]));
        return sameLetter ? Search(typed[..1], current + 1) : null;

        int? Search(string prefix, int start)
        {
            for (int n = 0; n < items.Count; n++)
            {
                int index = (start + n) % items.Count;
                if (items[index].Name.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)) return index;
            }
            return null;
        }
    }
}
