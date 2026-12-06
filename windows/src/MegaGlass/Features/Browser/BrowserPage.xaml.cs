// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.CleanUp;
using MegaGlass.Features.Settings;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace MegaGlass.Features.Browser;

public sealed partial class BrowserPage : UserControl
{
    /// The icon sizes of the grid (settings.GridSize).
    private static readonly (string Title, double Size)[] GridSizes = [("Small icons", 104), ("Medium icons", 132), ("Large icons", 176)];

    private readonly AppModel app;
    private readonly BrowserModel model;
    private readonly AppSettings settings;
    private readonly ListColumns columns = new();
    private readonly DetailsPane details;
    private ObservableCollection<NodeItem> items = [];
    private bool attached;
    private bool showingGrid;
    private bool syncingSelection;
    /// The folder that was shown before: after Up or Back it is selected, as in File Explorer.
    private ulong? cameFrom;
    private ulong? shownFolder;
    private Action? placeholderAction;
    /// The list takes the keyboard focus when it has items (RequestFocus).
    private bool focusRequested;
    /// All commands of the bar, in order, and those that the bar holds now (the ones that apply).
    private readonly ICommandBarElement[] commands;
    private readonly List<ICommandBarElement> shownCommands = [];

    public BrowserPage(AppModel app, BrowserModel model)
    {
        this.app = app;
        this.model = model;
        settings = app.Settings;
        InitializeComponent();
        commands =
        [
            NewFolderCommand, UploadCommand, CleanUpCommand, EmptyRubbishCommand, DownloadAllCommand, ImportAllCommand,
            SelectionSeparator, DownloadCommand, CopyLinkCommand, RenameCommand, RestoreCommand, DeleteCommand,
            ViewSeparator, SortCommand, ViewCommand, DetailsCommand,
        ];
        Commands.PrimaryCommands.Clear();
        details = new DetailsPane(app, model);
        DetailsHost.Child = details;
        SearchBox.PlaceholderText = IsAccount ? "Search MEGA" : "Search in link";
        ContentHost.AddHandler(KeyDownEvent, new KeyEventHandler(OnContentKeyDown), handledEventsToo: true);
        ContentHost.SizeChanged += (_, e) => FitColumns(e.NewSize.Width);
        // The grid makes its items panel at its first layout, when it shows for the first time:
        // later than Loaded, and later than the change to the grid view.
        ItemGrid.Loaded += (_, _) => ApplyGridSize();
        ItemGrid.SizeChanged += (_, _) => ApplyGridSize();
        AddAccelerators();
        AddInputHandlers();
        Loaded += (_, _) => Attach();
        // Not when the page came back already (Unloaded can arrive after the next Loaded).
        Unloaded += (_, _) => { if (!IsLoaded) Detach(); };
        ItemList.ItemsSource = items;
        shownFolder = model.CurrentFolder;
    }

    private bool IsAccount => !model.IsFolderLink;

    private ListViewBase ActiveView => showingGrid ? ItemGrid : ItemList;

    private ThumbnailStore Thumbnails => model.Engine.Thumbnails;

    // MARK: Model and settings

    /// The page listens only while it is shown: the models outlive it.
    private void Attach()
    {
        if (attached) return;
        attached = true;
        model.PropertyChanged += OnModelChanged;
        settings.PropertyChanged += OnSettingsChanged;
        app.Transfers.PropertyChanged += OnTransfersChanged;
        app.Session.PropertyChanged += OnSessionChanged;
        RefreshAll();
        if (model.NewFolderRequested) HandleNewFolderRequest();
    }

    private void Detach()
    {
        if (!attached) return;
        attached = false;
        EndMarquee();
        model.PropertyChanged -= OnModelChanged;
        settings.PropertyChanged -= OnSettingsChanged;
        app.Transfers.PropertyChanged -= OnTransfersChanged;
        app.Session.PropertyChanged -= OnSessionChanged;
    }

    private void RefreshAll()
    {
        UpdateViewMode(force: true);
        UpdateItems();
        UpdatePath();
        UpdateNavigation();
        UpdateSortIndicators();
        UpdateSelectionViews();
        UpdateState();
        UpdateDetailsVisibility();
        UpdateTransfers();
        if (SearchBox.Text != model.SearchText) SearchBox.Text = model.SearchText;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BrowserModel.Items):
                UpdateItems();
                UpdateState();
                UpdateSelectionViews();
                break;
            case nameof(BrowserModel.Selection):
                if (!syncingSelection) ApplySelectionToView();
                UpdateSelectionViews();
                break;
            case nameof(BrowserModel.Location):
                cameFrom = shownFolder;
                shownFolder = model.CurrentFolder;
                UpdateNavigation();
                break;
            case nameof(BrowserModel.Crumbs) or nameof(BrowserModel.IsSearching):
                UpdatePath();
                UpdateNavigation();
                UpdateSelectionViews();
                UpdateState();
                break;
            case nameof(BrowserModel.IsLoading) or nameof(BrowserModel.ErrorMessage) or nameof(BrowserModel.IsMissing):
                UpdateState();
                break;
            case nameof(BrowserModel.CanWrite) or nameof(BrowserModel.CanModify) or nameof(BrowserModel.IsRubbish)
                or nameof(BrowserModel.CanUpload) or nameof(BrowserModel.IsCloudDrive) or nameof(BrowserModel.IsOwner):
                UpdateSelectionViews();
                UpdateState();
                break;
            case nameof(BrowserModel.SortKey) or nameof(BrowserModel.Ascending):
                UpdateSortIndicators();
                break;
            case nameof(BrowserModel.ViewMode):
                UpdateViewMode();
                break;
            case nameof(BrowserModel.SearchText):
                if (SearchBox.Text != model.SearchText) SearchBox.Text = model.SearchText;
                break;
            case nameof(BrowserModel.NewFolderRequested):
                HandleNewFolderRequest();
                break;
            case nameof(BrowserModel.CanGoBack) or nameof(BrowserModel.CanGoForward) or nameof(BrowserModel.CanGoUp):
                UpdateNavigation();
                break;
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.ViewMode):
                UpdateViewMode();
                break;
            case nameof(AppSettings.ShowInspector):
                UpdateDetailsVisibility();
                break;
            case nameof(AppSettings.GridSize):
                ApplyGridSize();
                break;
        }
    }

    private void OnTransfersChanged(object? sender, PropertyChangedEventArgs e) => DispatcherQueue.TryEnqueue(UpdateTransfers);

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Features.Session.Session.Phase)) DispatcherQueue.TryEnqueue(UpdateSelectionViews);
    }

    private void HandleNewFolderRequest()
    {
        if (!model.NewFolderRequested) return;
        model.NewFolderRequested = false;
        if (model.CanUpload) NewFolder().Forget();
    }

    // MARK: Items and selection

    /// Shows the model's items: a reload of the same place changes only what changed, so the
    /// scroll position and the containers stay; another place replaces the list.
    private void UpdateItems()
    {
        var source = model.Items;
        bool replaced = false;
        // Before the list changes: the focused row goes away with the old list.
        bool focused = focusRequested || HasFocus();
        syncingSelection = true;
        try
        {
            if (!ItemsDiff.Apply(items, source))
            {
                items = new ObservableCollection<NodeItem>(source);
                ActiveView.ItemsSource = items;
                replaced = true;
            }
        }
        finally
        {
            syncingSelection = false;
        }
        if (replaced && items.Count > 0 && cameFrom is { } previous)
        {
            cameFrom = null;
            if (model.Selection.Count == 0 && items.FirstOrDefault(i => i.Id == previous) is { } item)
            {
                model.Selection = new HashSet<ulong> { previous };
                ActiveView.ScrollIntoView(item);
            }
        }
        ApplySelectionToView();
        if (replaced && focused) FocusItems();
    }

    /// The keyboard goes to the list when its items are shown, if nothing else needs it (the
    /// first page of the window: the arrows and Enter work with no click).
    public void RequestFocus()
    {
        focusRequested = true;
        if (IsLoaded && items.Count > 0) FocusItems();
    }

    /// Keyboard focus is in the list or the grid, or on the messages over them.
    private bool HasFocus()
        => XamlRoot is { } root && WinUI.As<DependencyObject>(FocusManager.GetFocusedElement(root)) is { } element && IsInside(element, ContentHost);

    /// Keyboard focus goes to the selected item, or to the first one; to the empty list itself
    /// while a folder loads or has no items. Without this, the focus leaves the list each time
    /// its items change (the focused row is gone), and the arrows, Enter and Backspace stop.
    private void FocusItems()
    {
        var view = ActiveView;
        if (XamlRoot is not { } root || view.Visibility != Visibility.Visible) return;
        if (focusRequested)
        {
            // Not from a dialog or a menu, or a field that you type in.
            object? holder = FocusManager.GetFocusedElement(root);
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0
                || WinUI.As<TextBox>(holder) is not null || WinUI.As<PasswordBox>(holder) is not null) return;
            if (items.Count > 0) focusRequested = false;
        }
        // An empty list takes the focus itself: Backspace still goes up from an empty folder.
        view.IsTabStop = items.Count == 0;
        if (items.Count == 0)
        {
            view.Focus(FocusState.Programmatic);
            return;
        }
        var selection = model.Selection;
        int index = 0;
        if (selection.Count > 0)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (!selection.Contains(items[i].Id)) continue;
                index = i;
                break;
            }
        }
        // The rows of a new list exist after its layout.
        if (index > 0) view.ScrollIntoView(items[index]);
        view.UpdateLayout();
        if (WinUI.As<Control>(view.ContainerFromIndex(index)) is { } container) container.Focus(FocusState.Programmatic);
        else view.Focus(FocusState.Programmatic);
    }

    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == ancestor) return true;
        }
        return false;
    }

    /// The model's selection in the list or grid. `anchor`: a selected index for Shift + click and
    /// Shift + arrows to go on from.
    private void ApplySelectionToView(int anchor = -1)
    {
        var view = ActiveView;
        if (view.ItemsSource is null) return;
        var selection = model.Selection;
        syncingSelection = true;
        try
        {
            var current = view.SelectedItems.OfType<NodeItem>().Select(i => i.Id).ToHashSet();
            if (current.SetEquals(selection) && anchor < 0) return;
            // The list sets its anchor only on a selection by the user: the Select of UI Automation
            // is one. It selects that item alone.
            if (anchor >= 0 && anchor < items.Count && SelectionItemPeer(view, items[anchor]) is { } item)
            {
                item.Select();
                current = [items[anchor].Id];
            }
            // Only the changes: when its selection goes from empty to not empty, the list focuses
            // the first selected item and scrolls to it, also while a drag selection scrolls away.
            ApplyRuns(i => current.Contains(items[i].Id) && !selection.Contains(items[i].Id), view.DeselectRange);
            ApplyRuns(i => !current.Contains(items[i].Id) && selection.Contains(items[i].Id), view.SelectRange);
        }
        finally
        {
            syncingSelection = false;
        }

        void ApplyRuns(Func<int, bool> inRun, Action<ItemIndexRange> apply)
        {
            int start = -1;
            for (int i = 0; i <= items.Count; i++)
            {
                bool inside = i < items.Count && inRun(i);
                if (inside && start < 0) start = i;
                else if (!inside && start >= 0)
                {
                    apply(new ItemIndexRange(start, (uint)(i - start)));
                    start = -1;
                }
            }
        }
    }

    /// The UI Automation peer of a shown item, which selects it as a click does.
    private static ISelectionItemProvider? SelectionItemPeer(ListViewBase view, NodeItem item)
    {
        foreach (var child in FrameworkElementAutomationPeer.CreatePeerForElement(view)?.GetChildren() ?? [])
        {
            if (WinUI.As<ItemAutomationPeer>(child) is { Item: NodeItem shown } && shown.Id == item.Id)
            {
                return WinUI.As<ISelectionItemProvider>(child.GetPattern(PatternInterface.SelectionItem));
            }
        }
        return null;
    }

    private void OnViewSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingSelection || !ReferenceEquals(sender, ActiveView)) return;
        var ids = ActiveView.SelectedItems.OfType<NodeItem>().Select(i => i.Id).ToHashSet();
        syncingSelection = true;
        try { model.Selection = ids; }
        finally { syncingSelection = false; }
    }

    private void OnListContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not NodeListRow row) return;
        args.Handled = true;
        if (args.InRecycleQueue)
        {
            row.Recycle();
            return;
        }
        if (args.Item is not NodeItem item) return;
        row.Show(item, Thumbnails, columns);
        AutomationProperties.SetName(args.ItemContainer, item.Name);
    }

    private void OnGridContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not NodeGridCell cell) return;
        args.Handled = true;
        if (args.InRecycleQueue)
        {
            cell.Recycle();
            return;
        }
        if (args.Item is not NodeItem item) return;
        cell.Show(item, Thumbnails, settings.GridSize);
        AutomationProperties.SetName(args.ItemContainer, item.Name);
    }

    /// The realized rows or cells of the active view.
    private IEnumerable<SelectorItem> RealizedContainers()
    {
        var view = ActiveView;
        (int first, int last) = showingGrid
            ? WinUI.As<ItemsWrapGrid>(view.ItemsPanelRoot) is { } grid ? (grid.FirstCacheIndex, grid.LastCacheIndex) : (0, -1)
            : WinUI.As<ItemsStackPanel>(view.ItemsPanelRoot) is { } stack ? (stack.FirstCacheIndex, stack.LastCacheIndex) : (0, -1);
        for (int i = Math.Max(0, first); i <= last && i < items.Count; i++)
        {
            if (view.ContainerFromIndex(i) is SelectorItem container) yield return container;
        }
    }

    private void FitColumns(double width)
    {
        // The header and the rows have 28 pixels of margin.
        if (!columns.Fit(width - 28)) return;
        columns.Apply(ListHeader);
        if (showingGrid) return;
        foreach (var container in RealizedContainers())
        {
            if (container.ContentTemplateRoot is NodeListRow row) row.ApplyColumns(columns);
        }
    }

    private void ApplyGridSize()
    {
        if (WinUI.As<ItemsWrapGrid>(ItemGrid.ItemsPanelRoot) is not { } panel) return;
        var size = NodeGridCell.CellSize(settings.GridSize);
        if (panel.ItemWidth == size.Width + 4 && panel.ItemHeight == size.Height + 4) return;
        // The containers have a margin of 4 on the right and at the bottom.
        panel.ItemWidth = size.Width + 4;
        panel.ItemHeight = size.Height + 4;
        if (!showingGrid) return;
        foreach (var container in RealizedContainers())
        {
            if (container.ContentTemplateRoot is NodeGridCell cell && ItemGrid.ItemFromContainer(container) is NodeItem item)
                cell.Show(item, Thumbnails, settings.GridSize);
        }
    }

    // MARK: Views

    private void UpdateViewMode(bool force = false)
    {
        bool grid = settings.ViewModeOf(model) == BrowserViewMode.Grid;
        if (grid == showingGrid && !force) return;
        EndMarquee();
        showingGrid = grid;
        syncingSelection = true;
        try
        {
            ItemList.ItemsSource = grid ? null : items;
            ItemGrid.ItemsSource = grid ? items : null;
        }
        finally
        {
            syncingSelection = false;
        }
        if (grid) ApplyGridSize();
        ApplySelectionToView();
        UpdateState();
    }

    private void UpdateDetailsVisibility()
    {
        bool shown = settings.ShowInspector;
        DetailsHost.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        DetailsCommand.IsChecked = shown;
        if (shown) details.Update();
    }

    /// The list or the grid, with a message over it: loading, error, empty. An empty list stays,
    /// so the keyboard keeps its place (Backspace goes up from an empty folder).
    private void UpdateState()
    {
        bool placeholder = true, ring = false;
        bool failed = model.ErrorMessage is not null;
        if (model.ErrorMessage is { } error)
        {
            ShowPlaceholder(Glyphs.Warning, "Could not load items", error, "Try again", model.Reload);
        }
        else if (model.IsLoading && model.Items.Count == 0)
        {
            placeholder = false;
            ring = true;
        }
        else if (model.Items.Count == 0)
        {
            ShowEmptyState();
        }
        else
        {
            placeholder = false;
        }
        Placeholder.Visibility = placeholder ? Visibility.Visible : Visibility.Collapsed;
        LoadingRing.Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
        LoadingRing.IsActive = ring;
        AnnounceState(placeholder ? PlaceholderTitle.Text : "", placeholder ? PlaceholderMessage.Text : "");
        // The header stays with an empty list, as File Explorer's does.
        ListHeader.Visibility = showingGrid || failed ? Visibility.Collapsed : Visibility.Visible;
        ItemList.Visibility = !showingGrid && !failed ? Visibility.Visible : Visibility.Collapsed;
        ItemGrid.Visibility = showingGrid && !failed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// The focus stays in the list when the message over it changes ("This folder is empty",
    /// an error): Narrator reads a changed text only when the app sends it.
    private void AnnounceState(string title, string message)
    {
        string text = title.Length == 0 || message.Length == 0 ? title : title + ". " + message;
        if (text == announcedState) return;
        announcedState = text;
        if (text.Length == 0) return;
        var peer = FrameworkElementAutomationPeer.FromElement(PlaceholderTitle) ?? FrameworkElementAutomationPeer.CreatePeerForElement(PlaceholderTitle);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, "MegaGlass.Browser.State");
    }

    private string announcedState = "";

    private void ShowEmptyState()
    {
        if (model.IsSearching)
        {
            ShowPlaceholder(Glyphs.Search, $"No results for “{model.SearchText.Trim()}”", "Check the spelling or try a new search.");
        }
        else if (model.IsMissing)
        {
            ShowPlaceholder(Glyphs.Folder, "Folder not found", "The folder was moved or deleted.");
        }
        else if (model.IsRubbish)
        {
            ShowPlaceholder(Glyphs.Delete, "Rubbish Bin is empty", null);
        }
        else if (model.CanUpload)
        {
            ShowPlaceholder(Glyphs.FolderOpen, "This folder is empty", "Drop files here to upload them.", "Upload files…",
                            () => Upload(folders: false));
        }
        else
        {
            ShowPlaceholder(Glyphs.Folder, "No items", null);
        }
    }

    private void ShowPlaceholder(string glyph, string title, string? message, string? action = null, Action? perform = null)
    {
        PlaceholderGlyph.Glyph = glyph;
        PlaceholderTitle.Text = title;
        PlaceholderMessage.Text = message ?? "";
        PlaceholderMessage.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        PlaceholderButton.Content = action;
        PlaceholderButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        placeholderAction = perform;
    }

    private void OnPlaceholderClick(object sender, RoutedEventArgs e) => placeholderAction?.Invoke();

    private void UpdatePath()
    {
        var titles = model.Crumbs.Select(c => c.Title).ToList();
        if (model.IsSearching) titles.Add("Search results");
        PathBar.ItemsSource = titles;
    }

    private void UpdateNavigation()
    {
        BackButton.IsEnabled = model.CanGoBack;
        ForwardButton.IsEnabled = model.CanGoForward;
        UpButton.IsEnabled = model.CanGoUp;
    }

    private void UpdateSortIndicators()
    {
        foreach (var (key, arrow, header) in new[] { (SortKey.Name, NameArrow, NameHeader), (SortKey.Modified, ModifiedArrow, ModifiedHeader),
                                                     (SortKey.Kind, KindArrow, KindHeader), (SortKey.Size, SizeArrow, SizeHeader) })
        {
            bool sorted = key == model.SortKey;
            arrow.Visibility = sorted ? Visibility.Visible : Visibility.Collapsed;
            arrow.Glyph = model.Ascending ? BrowserGlyphs.ChevronUp : BrowserGlyphs.ChevronDown;
            // The arrow is a picture only: Narrator reads the order after the name of the column.
            AutomationProperties.SetHelpText(header, !sorted ? "" : model.Ascending ? "Sorted, ascending" : "Sorted, descending");
        }
    }

    /// The commands, the status bar and the details pane follow the selection.
    private void UpdateSelectionViews()
    {
        var selected = model.SelectedItems;
        bool account = IsAccount;
        bool any = selected.Count > 0;

        DeleteCommand.Label = model.IsRubbish ? "Delete permanently" : "Delete";
        ToolTipService.SetToolTip(DeleteCommand, model.IsRubbish ? "Delete permanently (Delete)" : "Move to Rubbish Bin (Delete)");
        ShowCommands(command =>
            ReferenceEquals(command, NewFolderCommand) || ReferenceEquals(command, UploadCommand) ? model.CanUpload
            : ReferenceEquals(command, CleanUpCommand) ? model.CanCleanUp
            : ReferenceEquals(command, EmptyRubbishCommand) ? account && model.IsRubbish && !model.IsSearching
            : ReferenceEquals(command, DownloadAllCommand) ? !account
            : ReferenceEquals(command, ImportAllCommand) ? !account && app.Session.IsSignedIn
            : ReferenceEquals(command, DownloadCommand) ? any
            : ReferenceEquals(command, CopyLinkCommand) ? any && model.CanMakeLinks(selected)
            : ReferenceEquals(command, RenameCommand) ? selected.Count == 1 && CanRename
            : ReferenceEquals(command, RestoreCommand) ? any && account && model.IsRubbish
            : ReferenceEquals(command, DeleteCommand) ? any && account && model.CanModify
            : true);

        int count = model.Items.Count;
        if (any)
        {
            long size = selected.Sum(i => i.Size);
            StatusText.Text = $"{selected.Count} of {count} selected · {Format.Bytes(size)}";
        }
        else
        {
            StatusText.Text = count == 1 ? "1 item" : $"{count} items";
        }
        if (settings.ShowInspector) details.Update();
    }

    /// The bar holds the commands that apply, in order, with a separator between its groups.
    /// Commands that do not apply leave the bar: the bar moves commands to and from its "…" menu
    /// only when its commands or its width change, not when a command hides. With hidden commands,
    /// Sort, View and Details stayed in the menu after the selection went, with room in the bar.
    private void ShowCommands(Func<ICommandBarElement, bool> applies)
    {
        var wanted = new List<ICommandBarElement>(commands.Length);
        AppBarSeparator? separator = null;
        foreach (var command in commands)
        {
            if (command is AppBarSeparator next)
            {
                // Not before the first command, and one for groups with no commands between them.
                if (wanted.Count > 0) separator = next;
                continue;
            }
            if (!applies(command)) continue;
            if (separator is not null) wanted.Add(separator);
            separator = null;
            wanted.Add(command);
        }
        // Both lists are in the order of `commands`: remove, then insert what is missing. The
        // page's own list says what the bar holds, index for index.
        var shown = shownCommands;
        if (shown.SequenceEqual(wanted)) return;
        var bar = Commands.PrimaryCommands;
        for (int i = shown.Count - 1; i >= 0; i--)
        {
            if (wanted.Contains(shown[i])) continue;
            shown.RemoveAt(i);
            bar.RemoveAt(i);
        }
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && ReferenceEquals(shown[i], wanted[i])) continue;
            shown.Insert(i, wanted[i]);
            bar.Insert(i, wanted[i]);
        }
    }

    private void UpdateTransfers()
    {
        var transfers = app.Transfers;
        TransferButton.Visibility = transfers.ShowsActivity ? Visibility.Visible : Visibility.Collapsed;
        if (!transfers.ShowsActivity) return;
        TransferRing.Value = Math.Clamp(transfers.OverallProgress, 0, 1) * 100;
        DownloadSpeed.Text = Format.Speed(transfers.DownloadSpeed);
        DownloadSlot.Opacity = transfers.DownloadSpeed > 0 ? 1 : 0.4;
        UploadSpeed.Text = Format.Speed(transfers.UploadSpeed);
        UploadSlot.Opacity = transfers.UploadSpeed > 0 ? 1 : 0.4;
        TransferCount.Text = transfers.ActiveCount.ToString();
        // What the button shows, for Narrator (after its name, when it gets the focus).
        string help = (transfers.ActiveCount == 1 ? "1 transfer" : $"{transfers.ActiveCount} transfers")
                      + $", download {DownloadSpeed.Text}, upload {UploadSpeed.Text}";
        if (AutomationProperties.GetHelpText(TransferButton) != help) AutomationProperties.SetHelpText(TransferButton, help);
    }

    private void OnTransfersClick(object sender, RoutedEventArgs e) => app.TransfersRequested = true;

    // MARK: Navigation and search

    private void OnBackClick(object sender, RoutedEventArgs e) => model.GoBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => model.GoForward();
    private void OnUpClick(object sender, RoutedEventArgs e) => model.GoUp();

    private void OnPathClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        var crumbs = model.Crumbs;
        if (args.Index < 0 || args.Index >= crumbs.Count) return;
        model.Go(crumbs[args.Index].Location);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) model.SearchText = sender.Text;
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        model.SearchText = args.QueryText;
        if (items.Count > 0) FocusItems();
    }

    /// Escape ends the search. Before the box sees the key (PreviewKeyDown): the box handles
    /// Escape itself, and then KeyDown does not come.
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || SearchBox.Text.Length == 0) return;
        e.Handled = true;
        SearchBox.Text = "";
        model.SearchText = "";
        FocusItems();
    }

    private void AddAccelerators()
    {
        void Key(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => { args.Handled = true; action(); };
            KeyboardAccelerators.Add(accelerator);
        }
        // As File Explorer: Ctrl+F and Ctrl+E go to the search box.
        Key(VirtualKey.F, VirtualKeyModifiers.Control, FocusSearch);
        Key(VirtualKey.E, VirtualKeyModifiers.Control, FocusSearch);
        Key(VirtualKey.K, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, OpenCleanUpForFolder);
    }

    private void FocusSearch()
    {
        SearchBox.Focus(FocusState.Keyboard);
    }

    private static bool IsDown(VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// The keys of File Explorer in the list and the grid.
    private void OnContentKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Not the keys of the column headers or of the message buttons.
        if (e.OriginalSource is not DependencyObject source || !IsInside(source, ActiveView)) return;
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift), alt = IsDown(VirtualKey.Menu);
        switch (e.Key)
        {
            case VirtualKey.Enter when !ctrl && !alt && !shift:
                e.Handled = true;
                Open(model.SelectedItems);
                break;
            case VirtualKey.F2 when !e.Handled:
                e.Handled = true;
                if (model.SelectedItems is [var item] && CanRename) Rename(item).Forget();
                break;
            case VirtualKey.Delete when !e.Handled && !ctrl && !alt:
                e.Handled = true;
                DeleteSelection(permanently: shift);
                break;
            case VirtualKey.Back when !e.Handled && !ctrl && !alt:
                e.Handled = true;
                model.GoUp();
                break;
        }
    }

    private bool CanRename => IsAccount && !model.IsRubbish && model.CanModify;

    // MARK: Opening

    private void OnItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ContainerOf(e.OriginalSource as DependencyObject) is { } container && ActiveView.ItemFromContainer(container) is NodeItem item)
        {
            e.Handled = true;
            Open([item]);
        }
    }

    /// One folder opens; otherwise the first file shows in the preview.
    private void Open(IReadOnlyList<NodeItem> chosen)
    {
        if (chosen is [{ IsFolder: true } folder]) model.Go(new Location.Folder(folder.Id));
        else if (chosen.FirstOrDefault(i => !i.IsFolder) is { } file) Preview(file);
    }

    private void Preview(NodeItem item)
    {
        // The media files of the folder, for the previous and next of the viewer.
        var media = model.Items.Where(i => i.Kind == FileKind.Image || i.Kind.IsStreamable()).Select(i => i.Id).ToList();
        app.OpenPreview?.Invoke(new PreviewRequest(model.Engine.Id, item.Id) { Siblings = media.Contains(item.Id) ? media : [] });
    }

    private SelectorItem? ContainerOf(DependencyObject? element)
    {
        for (var current = element; current is not null && current != ContentHost; current = VisualTreeHelper.GetParent(current))
        {
            if (current is SelectorItem container) return container;
        }
        return null;
    }

    // MARK: Context menus

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        var container = ContainerOf(args.OriginalSource as DependencyObject);
        bool pointer = args.TryGetPosition(ContentHost, out var point);
        IReadOnlyList<NodeItem> targets;
        if (container is not null && ActiveView.ItemFromContainer(container) is NodeItem item)
        {
            // As File Explorer: a click on an item outside the selection selects it.
            if (model.Selection.Contains(item.Id))
            {
                targets = model.SelectedItems;
            }
            else
            {
                model.Selection = new HashSet<ulong> { item.Id };
                targets = [item];
            }
        }
        else
        {
            if (pointer && model.Selection.Count > 0) model.Selection = new HashSet<ulong>();
            targets = [];
        }
        var menu = BuildMenu(targets);
        if (menu.Items.Count == 0) return;
        if (pointer) menu.ShowAt(ContentHost, new FlyoutShowOptions { Position = point });
        else if (container is not null) menu.ShowAt(container);
        else menu.ShowAt(ContentHost);
    }

    private static MenuFlyoutItem Item(string text, string? glyph, Action action, string? keys = null)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
        if (keys is not null) item.KeyboardAcceleratorTextOverride = keys;
        item.Click += (_, _) => action();
        return item;
    }

    /// The actions for `chosen`, or for the folder when nothing is chosen.
    private MenuFlyout BuildMenu(IReadOnlyList<NodeItem> chosen)
    {
        var menu = new MenuFlyout();
        var list = menu.Items;
        var handles = chosen.Select(i => i.Id).ToList();
        if (chosen.Count > 0)
        {
            var first = chosen[0];
            bool single = chosen.Count == 1;
            bool folder = single && first.IsFolder;
            if (folder) list.Add(Item("Open", BrowserGlyphs.Open, () => Open(chosen), "Enter"));
            // Two or more folders and no file: there is nothing to preview.
            else if (chosen.Any(i => !i.IsFolder)) list.Add(Item("Preview", Glyphs.Preview, () => Open(chosen), "Enter"));
            list.Add(Item("Download", Glyphs.Download, () => app.Download(handles, model.Engine).Forget()));
            if (!IsAccount)
            {
                if (app.Session.IsSignedIn) list.Add(Item("Import to Cloud Drive…", BrowserGlyphs.Import, () => Import(handles).Forget()));
            }
            else if (model.IsRubbish)
            {
                list.Add(new MenuFlyoutSeparator());
                list.Add(Item("Restore", Glyphs.Restore, () => app.Restore(chosen).Forget()));
                if (model.CanModify) list.Add(Item("Delete permanently…", Glyphs.Delete, () => ConfirmDelete(handles).Forget(), "Delete"));
            }
            else
            {
                bool owned = model.CanModify;
                list.Add(new MenuFlyoutSeparator());
                if (model.CanMakeLinks(chosen))
                {
                    list.Add(Item("Copy link", Glyphs.Link, () => app.CopyLinks(handles).Forget()));
                    list.Add(Item("Manage link…", BrowserGlyphs.Edit, () => ShowDialog(new LinkDialog(app, chosen))));
                }
                if (chosen.Any(i => i.IsExported))
                {
                    var exported = chosen.Where(i => i.IsExported).Select(i => i.Id).ToList();
                    list.Add(Item(exported.Count == 1 ? "Remove link…" : "Remove links…", Glyphs.Cancel, () => ConfirmRemoveLinks(exported).Forget()));
                }
                if (folder && model.Location is not Location.IncomingShares)
                {
                    list.Add(Item("Share folder…", BrowserGlyphs.Share, () => ShowDialog(new ShareDialog(app, first))));
                }
                list.Add(new MenuFlyoutSeparator());
                if (single && owned) list.Add(Item("Rename…", Glyphs.Rename, () => Rename(first).Forget(), "F2"));
                if (owned) list.Add(Item("Move to…", Glyphs.Move, () => Move(handles).Forget()));
                list.Add(Item("Copy to…", Glyphs.Copy, () => CopyTo(handles).Forget()));
                list.Add(LabelMenu(chosen, handles));
                bool favourite = chosen.All(i => i.IsFavourite);
                list.Add(Item(favourite ? "Remove from Favourites" : "Add to Favourites", favourite ? Glyphs.Heart : Glyphs.HeartFill,
                              () => app.SetFavourite(handles, !favourite).Forget()));
                if (single && !first.IsFolder) list.Add(Item("Versions…", BrowserGlyphs.Versions, () => ShowDialog(new VersionsDialog(app, first))));
                list.Add(Item("Details", Glyphs.Info, () =>
                {
                    model.Selection = handles.ToHashSet();
                    settings.ShowInspector = true;
                }, "Alt+Shift+P"));
                if (folder && model.CanCleanUp) list.Add(Item("Clean Up…", Glyphs.Wand, () => OpenCleanUp(first.Id, first.Name)));
                if (owned)
                {
                    list.Add(new MenuFlyoutSeparator());
                    list.Add(Item("Move to Rubbish Bin", Glyphs.Delete, () => app.MoveToRubbish(handles).Forget(), "Delete"));
                }
            }
        }
        else
        {
            if (model.CanUpload)
            {
                list.Add(Item("New folder…", BrowserGlyphs.NewFolder, () => NewFolder().Forget(), "Ctrl+Shift+N"));
                list.Add(Item("Upload files…", Glyphs.Upload, () => Upload(folders: false), "Ctrl+U"));
                list.Add(Item("Upload folder…", Glyphs.Upload, () => Upload(folders: true), "Ctrl+Shift+U"));
                list.Add(new MenuFlyoutSeparator());
            }
            if (model.CanCleanUp)
            {
                list.Add(Item("Clean Up This Folder…", Glyphs.Wand, OpenCleanUpForFolder, "Ctrl+Shift+K"));
                list.Add(new MenuFlyoutSeparator());
            }
            // As the background menu of File Explorer.
            var view = new MenuFlyoutSubItem { Text = "View", Icon = new FontIcon { Glyph = BrowserGlyphs.View } };
            foreach (var entry in ViewEntries()) view.Items.Add(entry);
            var sort = new MenuFlyoutSubItem { Text = "Sort by", Icon = new FontIcon { Glyph = BrowserGlyphs.Sort } };
            foreach (var entry in SortEntries()) sort.Items.Add(entry);
            list.Add(view);
            list.Add(sort);
            list.Add(Item("Refresh", Glyphs.Refresh, model.Reload, "F5"));
        }
        return menu;
    }

    private MenuFlyoutSubItem LabelMenu(IReadOnlyList<NodeItem> chosen, List<ulong> handles)
    {
        var menu = new MenuFlyoutSubItem { Text = "Label", Icon = new FontIcon { Glyph = Glyphs.Tag } };
        int? shared = chosen.Select(i => i.Label).Distinct().Count() == 1 ? chosen[0].Label : null;
        foreach (var label in NodeLabels.All)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = label == NodeLabel.None ? "No label" : label.Title(),
                GroupName = "Label",
                IsChecked = shared == (int)label,
            };
            if (label != NodeLabel.None)
            {
                item.Icon = new PathIcon
                {
                    Data = new EllipseGeometry { Center = new Windows.Foundation.Point(8, 8), RadiusX = 6, RadiusY = 6 },
                    Foreground = new SolidColorBrush(label.Color()),
                };
            }
            item.Click += (_, _) => app.SetLabel(handles, label).Forget();
            menu.Items.Add(item);
        }
        return menu;
    }

    private IEnumerable<MenuFlyoutItemBase> ViewEntries()
    {
        var mode = settings.ViewModeOf(model);
        var list = new RadioMenuFlyoutItem { Text = "List", GroupName = "ViewMode", IsChecked = mode == BrowserViewMode.List, KeyboardAcceleratorTextOverride = "Ctrl+1", Icon = new FontIcon { Glyph = Glyphs.List } };
        list.Click += (_, _) => settings.SetViewMode(BrowserViewMode.List, model);
        var grid = new RadioMenuFlyoutItem { Text = "Grid", GroupName = "ViewMode", IsChecked = mode == BrowserViewMode.Grid, KeyboardAcceleratorTextOverride = "Ctrl+2", Icon = new FontIcon { Glyph = Glyphs.Grid } };
        grid.Click += (_, _) => settings.SetViewMode(BrowserViewMode.Grid, model);
        yield return list;
        yield return grid;
        if (mode == BrowserViewMode.Grid)
        {
            yield return new MenuFlyoutSeparator();
            double nearest = GridSizes[NearestGridSize()].Size;
            foreach (var (title, size) in GridSizes)
            {
                var item = new RadioMenuFlyoutItem { Text = title, GroupName = "IconSize", IsChecked = size == nearest };
                item.Click += (_, _) => settings.GridSize = size;
                yield return item;
            }
        }
        yield return new MenuFlyoutSeparator();
        var pane = new ToggleMenuFlyoutItem { Text = "Details pane", IsChecked = settings.ShowInspector, KeyboardAcceleratorTextOverride = "Alt+Shift+P" };
        pane.Click += (_, _) => settings.ShowInspector = !settings.ShowInspector;
        yield return pane;
    }

    /// The index in GridSizes of the size closest to settings.GridSize.
    private int NearestGridSize() => Array.IndexOf(GridSizes, GridSizes.MinBy(s => Math.Abs(s.Size - settings.GridSize)));

    private IEnumerable<MenuFlyoutItemBase> SortEntries()
    {
        foreach (var key in Enum.GetValues<SortKey>())
        {
            var item = new RadioMenuFlyoutItem { Text = key.Title(), GroupName = "SortKey", IsChecked = key == model.SortKey };
            item.Click += (_, _) => model.SetSort(key, model.Ascending);
            yield return item;
        }
        yield return new MenuFlyoutSeparator();
        var ascending = new RadioMenuFlyoutItem { Text = "Ascending", GroupName = "SortOrder", IsChecked = model.Ascending };
        ascending.Click += (_, _) => model.SetSort(model.SortKey, true);
        var descending = new RadioMenuFlyoutItem { Text = "Descending", GroupName = "SortOrder", IsChecked = !model.Ascending };
        descending.Click += (_, _) => model.SetSort(model.SortKey, false);
        yield return ascending;
        yield return descending;
    }

    private void OnSortMenuOpening(object? sender, object e)
    {
        SortMenu.Items.Clear();
        foreach (var entry in SortEntries()) SortMenu.Items.Add(entry);
    }

    private void OnViewMenuOpening(object? sender, object e)
    {
        ViewMenu.Items.Clear();
        foreach (var entry in ViewEntries()) ViewMenu.Items.Add(entry);
    }

    private void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        SortKey key = ReferenceEquals(sender, ModifiedHeader) ? SortKey.Modified : ReferenceEquals(sender, KindHeader) ? SortKey.Kind
            : ReferenceEquals(sender, SizeHeader) ? SortKey.Size : SortKey.Name;
        // A second click on the sorted column reverses the order.
        model.SetSort(key, key != model.SortKey || !model.Ascending);
    }

    private void OnDetailsClick(object sender, RoutedEventArgs e) => settings.ShowInspector = DetailsCommand.IsChecked == true;

    // MARK: Actions

    private void ShowDialog(ContentDialog dialog)
    {
        if (XamlRoot is { } root) Dialogs.Show(dialog, root).Forget();
    }

    /// Clean Up for the folder that is open.
    private void OpenCleanUpForFolder()
    {
        if (model.CurrentFolder is { } folder) OpenCleanUp(folder, model.Crumbs.LastOrDefault()?.Title ?? "this folder");
    }

    private void OpenCleanUp(ulong folder, string name)
    {
        if (!model.CanCleanUp) return;
        ShowDialog(new CleanUpDialog(app, folder, name));
    }

    private async Task NewFolder()
    {
        if (!model.CanUpload || XamlRoot is not { } root) return;
        var engine = model.Engine;
        if (await NameDialog.Ask(root, "New folder", "Create", "New folder") is not { } name) return;
        // The folder that is shown when you confirm.
        if (model.CurrentFolder is not { } folder || !model.CanUpload) return;
        await app.CreateFolder(name, folder, engine);
    }

    private async Task Rename(NodeItem item)
    {
        if (XamlRoot is not { } root) return;
        var engine = model.Engine;
        if (await NameDialog.Ask(root, "Rename", "Rename", item.Name, selectStem: !item.IsFolder) is not { } name || name == item.Name) return;
        await app.Rename(item.Id, name, engine);
    }

    private async Task Move(List<ulong> handles)
    {
        if (XamlRoot is not { } root) return;
        string title = handles.Count == 1 ? "Move item" : $"Move {handles.Count} items";
        if (await FolderPickerDialog.Pick(app, root, title, "Move", handles) is not { } folder) return;
        await app.Move(handles, folder);
    }

    private async Task CopyTo(List<ulong> handles)
    {
        if (XamlRoot is not { } root) return;
        var engine = model.Engine;
        string title = handles.Count == 1 ? "Copy item" : $"Copy {handles.Count} items";
        if (await FolderPickerDialog.Pick(app, root, title, "Copy") is not { } folder) return;
        await app.Copy(handles, engine, folder);
    }

    /// From an open folder link to the account.
    private async Task Import(IReadOnlyList<ulong> handles)
    {
        if (XamlRoot is not { } root) return;
        var engine = model.Engine;
        if (await FolderPickerDialog.Pick(app, root, "Import to Cloud Drive", "Import") is not { } folder) return;
        await app.Copy(handles, engine, folder);
    }

    private void DeleteSelection(bool permanently)
    {
        var handles = model.SelectedItems.Select(i => i.Id).ToList();
        if (handles.Count == 0 || !IsAccount || !model.CanModify) return;
        if (permanently || model.IsRubbish) ConfirmDelete(handles).Forget();
        else app.MoveToRubbish(handles).Forget();
    }

    private async Task ConfirmDelete(IReadOnlyList<ulong> handles)
    {
        if (App.MainWindow is not { } window) return;
        var engine = model.Engine;
        bool fromRubbish = model.IsRubbish;
        string title = handles.Count == 1 ? "Delete permanently?" : $"Delete {handles.Count} items permanently?";
        if (!await window.Confirm(title, "You cannot undo this.", "Delete", "Cancel", destructive: true)) return;
        await app.DeletePermanently(handles, engine, fromRubbish);
    }

    private async Task ConfirmRemoveLinks(IReadOnlyList<ulong> handles)
    {
        if (App.MainWindow is not { } window) return;
        bool one = handles.Count == 1;
        string message = one
            ? "People who have the link can no longer open the item. A new link has a different address."
            : "People who have the links can no longer open the items. New links have different addresses.";
        if (!await window.Confirm(one ? "Remove the link?" : $"Remove {handles.Count} links?", message,
                                  one ? "Remove link" : "Remove links", "Cancel", destructive: true)) return;
        await app.RemoveLinks(handles);
    }

    private void Upload(bool folders)
    {
        if (!model.CanUpload || model.CurrentFolder is not { } folder) return;
        app.ChooseAndUpload(folder, folders).Forget();
    }

    private async Task RootOfLink(Func<ulong, Task> action)
    {
        var engine = model.Engine;
        if (await engine.RootHandle() is not { } root) return;
        await action(root);
    }

    private void OnNewFolderClick(object sender, RoutedEventArgs e) => NewFolder().Forget();
    private void OnCleanUpClick(object sender, RoutedEventArgs e) => OpenCleanUpForFolder();
    private void OnUploadFilesClick(object sender, RoutedEventArgs e) => Upload(folders: false);
    private void OnUploadFolderClick(object sender, RoutedEventArgs e) => Upload(folders: true);

    private async void OnEmptyRubbishClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not { } window) return;
        if (!await window.Confirm("Empty the Rubbish Bin?", "All items in the Rubbish Bin will be deleted permanently.",
                                  "Empty Rubbish Bin", "Cancel", destructive: true)) return;
        await app.EmptyRubbishBin();
    }

    private void OnDownloadAllClick(object sender, RoutedEventArgs e)
        => RootOfLink(root => app.Download([root], model.Engine)).Forget();

    private void OnImportAllClick(object sender, RoutedEventArgs e) => RootOfLink(root => Import([root])).Forget();

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        var handles = model.SelectedItems.Select(i => i.Id).ToList();
        if (handles.Count > 0) app.Download(handles, model.Engine).Forget();
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        var handles = model.SelectedItems.Select(i => i.Id).ToList();
        if (handles.Count > 0 && model.CanMakeLinks(model.SelectedItems)) app.CopyLinks(handles).Forget();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (model.SelectedItems is [var item] && CanRename) Rename(item).Forget();
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        var chosen = model.SelectedItems;
        if (chosen.Count > 0) app.Restore(chosen).Forget();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e) => DeleteSelection(permanently: false);

    // MARK: Drag and drop

    /// `folder`: the row or cell of the folder under the pointer, which the drop goes into; null
    /// for the shown folder.
    private void SetDropTarget(bool targeted, SelectorItem? folder = null)
    {
        DropOverlay.Visibility = targeted && folder is null ? Visibility.Visible : Visibility.Collapsed;
        if (targeted && folder is null) DropTitle.Text = $"Upload to {model.Title}";
        DropFolderBox.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        if (folder is null) return;
        var at = folder.TransformToVisual(MarqueeLayer).TransformPoint(default);
        Canvas.SetLeft(DropFolderBox, at.X);
        Canvas.SetTop(DropFolderBox, at.Y);
        DropFolderBox.Width = folder.ActualWidth;
        DropFolderBox.Height = folder.ActualHeight;
    }

    /// The row or cell of the folder at `element`, as in File Explorer a drop on a folder goes into it.
    private (SelectorItem Container, NodeItem Item)? FolderAt(DependencyObject? element)
        => ContainerOf(element) is { } container && ActiveView.ItemFromContainer(container) is NodeItem { IsFolder: true } item
            ? (container, item) : null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // Other drags (links) go on to the sidebar, which opens them.
        if (!e.DataView.Contains(StandardDataFormats.StorageItems) || !model.CanUpload)
        {
            SetDropTarget(false);
            return;
        }
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.Copy;
        var folder = FolderAt(e.OriginalSource as DependencyObject);
        e.DragUIOverride.Caption = $"Upload to {folder?.Item.Name ?? model.Title}";
        SetDropTarget(true, folder?.Container);
    }

    private void OnDragLeave(object sender, DragEventArgs e) => SetDropTarget(false);

    private async void OnDrop(object sender, DragEventArgs e)
    {
        SetDropTarget(false);
        if (!e.DataView.Contains(StandardDataFormats.StorageItems) || !model.CanUpload
            || (FolderAt(e.OriginalSource as DependencyObject)?.Item.Id ?? model.CurrentFolder) is not { } folder) return;
        e.Handled = true;
        var deferral = e.GetDeferral();
        IReadOnlyList<IStorageItem> dropped;
        try
        {
            dropped = await e.DataView.GetStorageItemsAsync();
        }
        catch (Exception error)
        {
            // The drop was accepted: an upload that does not start must say so.
            app.Show(error, "The upload did not start");
            return;
        }
        finally
        {
            deferral.Complete();
        }
        var paths = dropped.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        try
        {
            await app.Upload(paths, folder);
        }
        catch (Exception error)
        {
            app.Show(error, "The upload did not start");
        }
    }
}

/// Applies a new listing to the shown collection with few changes.
internal static class ItemsDiff
{
    /// The most single changes of the shown collection for one reload.
    public const int MaxChanges = 512;

    /// False when the changes are many or reorder items: the caller replaces the collection,
    /// which is faster than many moves.
    public static bool Apply(ObservableCollection<NodeItem> target, IReadOnlyList<NodeItem> source)
    {
        if (target.Count == 0 || source.Count == 0) return target.Count == 0 && source.Count == 0;
        var positions = new Dictionary<ulong, int>(source.Count);
        for (int i = 0; i < source.Count; i++) positions.TryAdd(source[i].Id, i);
        if (positions.Count != source.Count) return false;
        // The items that stay must keep their order.
        int last = -1, kept = 0;
        foreach (var item in target)
        {
            if (!positions.TryGetValue(item.Id, out int position)) continue;
            if (position < last) return false;
            last = position;
            kept++;
        }
        int changes = (target.Count - kept) + (source.Count - kept);
        // Each change is one event of the collection, and moves the items after it: above a
        // fixed number, also in a very large folder, one replacement is faster.
        if (changes > Math.Min(Math.Max(64, source.Count / 4), MaxChanges)) return false;
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!positions.ContainsKey(target[i].Id)) target.RemoveAt(i);
        }
        for (int i = 0; i < source.Count; i++)
        {
            if (i < target.Count && target[i].Id == source[i].Id)
            {
                if (!Equals(target[i], source[i])) target[i] = source[i];
            }
            else
            {
                target.Insert(i, source[i]);
            }
        }
        return true;
    }
}
