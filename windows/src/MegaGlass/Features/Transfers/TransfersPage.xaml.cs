// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Transfers;

/// The transfers: the active ones, then the finished ones (the newest first).
public sealed partial class TransfersPage : UserControl
{
    private enum Filter { All, Downloads, Uploads }

    private readonly AppModel app;
    private readonly TransferCenter center;
    /// Section headers and items, in one virtualized list.
    private readonly ObservableCollection<object> rows = [];
    private readonly TransferSection activeSection = new("Active");
    private readonly TransferSection finishedSection = new("Finished");
    private Filter filter = Filter.All;
    private bool attached;

    public TransfersPage(AppModel app)
    {
        this.app = app;
        center = app.Transfers;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (attached) return;
        attached = true;
        center.ListChanged += Rebuild;
        center.PropertyChanged += OnCenterChanged;
        List.ItemsSource = rows;
        Rebuild();
        UpdateHeader();
    }

    /// The sidebar makes a new page each time: this one lets go of the long-lived items.
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!attached) return;
        attached = false;
        center.ListChanged -= Rebuild;
        center.PropertyChanged -= OnCenterChanged;
        List.ItemsSource = null;
        rows.Clear();
    }

    private void OnCenterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TransferCenter.ActiveCount) or nameof(TransferCenter.DownloadSpeed) or nameof(TransferCenter.UploadSpeed)
                or nameof(TransferCenter.IsPaused) or nameof(TransferCenter.FinishedCount))
        {
            UpdateHeader();
        }
    }

    private void UpdateHeader()
    {
        var parts = new List<string> { $"{center.ActiveCount} active" };
        if (center.DownloadSpeed > 0) parts.Add("↓ " + Format.Speed(center.DownloadSpeed));
        if (center.UploadSpeed > 0) parts.Add("↑ " + Format.Speed(center.UploadSpeed));
        if (center.IsPaused) parts.Add("paused");
        Subtitle.Text = string.Join(" · ", parts);

        string pauseLabel = center.IsPaused ? "Resume all" : "Pause all";
        PauseAllButton.Label = pauseLabel;
        PauseAllIcon.Glyph = center.IsPaused ? TransferGlyphs.PlayGlyph : TransferGlyphs.PauseGlyph;
        ToolTipService.SetToolTip(PauseAllButton, center.IsPaused ? "Resume all transfers" : "Pause all transfers");
        AutomationProperties.SetName(PauseAllButton, pauseLabel);
        PauseAllButton.IsEnabled = center.HasActivity || center.IsPaused;
        CancelAllButton.IsEnabled = center.HasActivity;
        ClearButton.IsEnabled = center.FinishedCount > 0;
    }

    private void Rebuild()
    {
        var active = new List<TransferItem>();
        var finished = new List<TransferItem>();
        foreach (var item in center.Items)
        {
            if (filter == Filter.Downloads && !item.IsDownload || filter == Filter.Uploads && item.IsDownload) continue;
            (item.IsFinished ? finished : active).Add(item);
        }
        finished.Reverse();
        var desired = new List<object>(active.Count + finished.Count + 2);
        if (active.Count > 0)
        {
            activeSection.Count = active.Count;
            desired.Add(activeSection);
            desired.AddRange(active);
        }
        if (finished.Count > 0)
        {
            finishedSection.Count = finished.Count;
            desired.Add(finishedSection);
            desired.AddRange(finished);
        }
        ListSync.Apply(rows, desired);
        bool empty = rows.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyTitle.Text = filter switch
        {
            Filter.Downloads => "No downloads",
            Filter.Uploads => "No uploads",
            _ => "No transfers",
        };
    }

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        filter = (sender.SelectedItem?.Tag as string) switch
        {
            "downloads" => Filter.Downloads,
            "uploads" => Filter.Uploads,
            _ => Filter.All,
        };
        if (attached) Rebuild();
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // The section headers are text, not rows that you can focus or click.
        bool section = args.Item is TransferSection;
        args.ItemContainer.IsTabStop = !section;
        args.ItemContainer.IsHitTestVisible = !section;
        AutomationProperties.SetName(args.ItemContainer, args.Item switch
        {
            TransferItem item => item.Name,
            TransferSection header => header.Title,
            _ => "",
        });
    }

    // MARK: Commands

    private void OnPauseAllClick(object sender, RoutedEventArgs e) => center.TogglePauseAll();

    private void OnClearClick(object sender, RoutedEventArgs e) => center.ClearFinished();

    private async void OnCancelAllClick(object sender, RoutedEventArgs e)
    {
        var tags = center.ActiveTags();
        int count = tags.Count;
        // The filter hides the transfers of the other direction, but they also stop.
        int hidden = filter switch
        {
            Filter.Downloads => center.ActiveUploadCount,
            Filter.Uploads => center.ActiveDownloadCount,
            _ => 0,
        };
        // Ask for a bulk cancel or for hidden transfers. One visible transfer stops at once.
        if (count > 1 || hidden > 0)
        {
            if (App.MainWindow is not { } window) return;
            bool one = count == 1;
            string message = "You cannot resume a cancelled transfer.";
            if (hidden > 0)
            {
                string kind = filter == Filter.Uploads ? "download" : "upload";
                message = $"This includes {hidden} {kind}{(hidden == 1 ? "" : "s")} that the filter hides. {message}";
            }
            if (!await window.Confirm(one ? "Cancel 1 transfer?" : $"Cancel {count} transfers?", message,
                                      one ? "Cancel transfer" : "Cancel transfers", one ? "Keep transfer" : "Keep transfers",
                                      destructive: true)) return;
        }
        center.CancelAll(tags);
    }

    private static TransferItem? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as TransferItem;

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) center.Pause(item, !item.IsPaused);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) center.Cancel(item);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) center.Retry(item);
    }

    private void OnRevealClick(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) center.Reveal(item).Forget();
    }

    /// Right click, the menu key and Shift+F10 on a row.
    private void OnListContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        DependencyObject? node = args.OriginalSource as DependencyObject;
        while (node is not null and not ListViewItem) node = VisualTreeHelper.GetParent(node);
        if (node is not ListViewItem container || List.ItemFromContainer(container) is not TransferItem item) return;
        args.Handled = true;
        var menu = Menu(item);
        if (args.TryGetPosition(container, out var point)) menu.ShowAt(container, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(container);
    }

    private MenuFlyout Menu(TransferItem item)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action action)
        {
            var entry = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
        if (!item.IsFinished)
        {
            // The engine pauses and moves only file transfers: a folder has Cancel and Pause all.
            if (!item.IsFolder)
            {
                Add(item.IsPaused ? "Resume" : "Pause", TransferGlyphs.Pause(item.IsPaused), () => center.Pause(item, !item.IsPaused));
                Add("Move to top", Glyphs.Up, () => center.MoveToTop(item));
            }
            Add("Cancel", Glyphs.Cancel, () => center.Cancel(item));
            return menu;
        }
        if (item.CanReveal) Add("Show in folder", Glyphs.FolderOpen, () => center.Reveal(item).Forget());
        if (item.CanShowInMega) Add("Show in MEGA", Glyphs.Cloud, () => app.RevealRequest = item.ParentHandle);
        if (item.CanRetry) Add("Retry", Glyphs.Refresh, () => center.Retry(item));
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        Add("Remove from list", Glyphs.Delete, () => center.Remove(item));
        return menu;
    }
}

/// A section header in the transfer list.
public sealed partial class TransferSection(string title) : ObservableObject
{
    public string Title { get; } = title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int Count { get; set; }

    public string CountText => Count.ToString("N0", CultureInfo.CurrentCulture);
}

/// Picks the header or the transfer template for each row.
public sealed partial class TransferRowSelector : DataTemplateSelector
{
    public DataTemplate? Section { get; set; }
    public DataTemplate? Item { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is TransferSection ? Section : Item;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// Glyphs and brushes of the transfer rows (Segoe Fluent Icons).
public static class TransferGlyphs
{
    public const string PauseGlyph = "";
    public const string PlayGlyph = "";

    public static string Kind(FileKind kind) => kind switch
    {
        FileKind.Folder => "",
        FileKind.Image => "",
        FileKind.Video => "",
        FileKind.Audio => "",
        FileKind.Pdf => "",
        FileKind.Archive => "",
        FileKind.Code => "",
        _ => "",
    };

    public static string Direction(bool isDownload) => isDownload ? "" : "";

    public static string Pause(bool isPaused) => isPaused ? PlayGlyph : PauseGlyph;

    public static string PauseLabel(bool isPaused) => isPaused ? "Resume" : "Pause";

    private static SolidColorBrush? downloadBrush, uploadBrush;

    /// Downloads blue, uploads MEGA red, as the badges of the macOS app. Fixed colours: the
    /// badge has white arrows in both themes.
    public static Brush DirectionBrush(bool isDownload) => isDownload
        ? downloadBrush ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0x00, 0x67, 0xC0))
        : uploadBrush ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0xD2, 0x1F, 0x24));
}
