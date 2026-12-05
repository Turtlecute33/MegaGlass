// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Specialized;
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Account;
using MegaGlass.Features.Browser;
using MegaGlass.Features.Bypass;
using MegaGlass.Features.Contacts;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using MegaGlass.Features.Sync;
using MegaGlass.Features.Transfers;
using MegaGlass.Model;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace MegaGlass.UI;

/// A place in the sidebar.
public sealed record SidebarItem(string Key, Guid? Link = null)
{
    public static readonly SidebarItem CloudDrive = new("cloudDrive");
    public static readonly SidebarItem Recents = new("recents");
    public static readonly SidebarItem Favourites = new("favourites");
    public static readonly SidebarItem Backups = new("backups");
    public static readonly SidebarItem Rubbish = new("rubbish");
    public static readonly SidebarItem Incoming = new("incoming");
    public static readonly SidebarItem Outgoing = new("outgoing");
    public static readonly SidebarItem Links = new("links");
    public static readonly SidebarItem Bypass = new("bypass");
    public static readonly SidebarItem OpenLinksAction = new("openLinks");
    public static readonly SidebarItem Transfers = new("transfers");
    public static readonly SidebarItem Sync = new("sync");
    public static readonly SidebarItem Contacts = new("contacts");
    public static readonly SidebarItem Account = new("account");
    public static readonly SidebarItem Settings = new("settings");

    public static SidebarItem OpenLink(Guid id) => new("link", id);

    /// The places of the account browser.
    public bool IsBrowserPlace => Key is "cloudDrive" or "recents" or "favourites" or "backups" or "rubbish"
        or "incoming" or "outgoing" or "links";
}

/// The sidebar and the page of the selected place.
public sealed partial class MainShell : UserControl
{
    private readonly AppModel app;
    private BrowserModel? browser;
    private BrowserPage? browserPage;
    private bool preparingBrowser;
    private SidebarItem? selection;
    /// A "Show in MEGA" folder that the Cloud Drive opens instead of its root.
    private ulong? pendingReveal;
    private bool updatingSelection;
    private readonly Dictionary<SidebarItem, NavigationViewItem> items = [];
    /// The sidebar item of each open link, and what removes its handler from the link.
    private readonly Dictionary<LinkSession, (NavigationViewItem Item, Action Unsubscribe)> linkItems = [];
    private NavigationViewItemHeader? linksHeader;
    /// The page of each open link: a folder link keeps its place and selection when you come back.
    private readonly Dictionary<Guid, LinkDetailPage> linkPages = [];
    private InfoBadge? bypassBadge, transfersBadge;
    private NavigationViewItem? syncItem;

    public MainShell(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        AddAccelerators();
        // Also when a list or a button below has the press.
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        app.Session.PropertyChanged += OnSessionChanged;
        app.PropertyChanged += OnAppChanged;
        app.Links.Sessions.CollectionChanged += OnSessionsChanged;
        app.Transfers.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TransferCenter.ActiveCount)) UpdateBadges(); };
        app.Bypass.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BypassCenter.ActiveCount)) UpdateBadges(); };
        app.Syncs.PropertyChanged += (_, _) => UpdateSyncIcon();
        BuildMenu();
        UpdateFooter();
        Prepare();
        // Requests can come before this view exists (a link from another app while the account
        // loads): they apply now.
        if (app.LinkToShow is { } id) { Select(SidebarItem.OpenLink(id)); app.LinkToShow = null; }
        if (app.BypassRequested) { Select(SidebarItem.Bypass); app.BypassRequested = false; }
        if (app.TransfersRequested) { Select(SidebarItem.Transfers); app.TransfersRequested = false; }
    }

    /// The browser that the window commands act on: the account's or an open folder link's.
    public BrowserModel? ActiveBrowser => selection?.Link is { } id ? app.Links.Session(id)?.Browser
        : selection?.IsBrowserPlace == true ? browser : null;

    public void TogglePane() => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    // MARK: Menu

    private void BuildMenu()
    {
        updatingSelection = true;
        foreach (var entry in linkItems.Values) entry.Unsubscribe();
        linkItems.Clear();
        Nav.MenuItems.Clear();
        items.Clear();
        bool signedIn = app.Session.IsSignedIn;
        if (signedIn)
        {
            Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "MEGA" });
            Add(SidebarItem.CloudDrive, "Cloud Drive", Glyphs.Cloud);
            Add(SidebarItem.Recents, "Recents", Glyphs.Recent);
            Add(SidebarItem.Favourites, "Favourites", Glyphs.Heart);
            Add(SidebarItem.Backups, "Backups", Glyphs.Backup);
            Add(SidebarItem.Rubbish, "Rubbish Bin", Glyphs.Delete);
            Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "Shared" });
            Add(SidebarItem.Incoming, "Incoming shares", Glyphs.Shared);
            Add(SidebarItem.Outgoing, "Outgoing shares", Glyphs.SharedOut);
            Add(SidebarItem.Links, "Links", Glyphs.Link);
        }
        Nav.MenuItems.Add(linksHeader = new NavigationViewItemHeader { Content = "Open links" });
        var bypass = Add(SidebarItem.Bypass, "Bypass", Glyphs.Wand);
        bypass.InfoBadge = bypassBadge = new InfoBadge { Visibility = Visibility.Collapsed };
        var open = Add(SidebarItem.OpenLinksAction, "Open links…", Glyphs.Add);
        open.SelectsOnInvoked = false;
        Nav.MenuItems.Add(new NavigationViewItemHeader { Content = "Activity" });
        var transfers = Add(SidebarItem.Transfers, "Transfers", Glyphs.Transfers);
        transfers.InfoBadge = transfersBadge = new InfoBadge { Visibility = Visibility.Collapsed };
        syncItem = null;
        if (signedIn)
        {
            syncItem = Add(SidebarItem.Sync, "Sync and backup", Glyphs.Sync);
            Add(SidebarItem.Contacts, "Contacts", Glyphs.Contact);
            // The Account page has the card below the menu, not an item. With no selected item
            // the menu keeps the mark on the item selected before: a hidden item takes it.
            Add(SidebarItem.Account, "Account", Glyphs.Contact).Visibility = Visibility.Collapsed;
        }
        SyncLinkItems();
        UpdateBadges();
        UpdateSyncIcon();
        ApplySelection();
        updatingSelection = false;
    }

    /// The items of the open links, after their header: only the items of links that opened or
    /// closed change. A new menu for each change would scroll the sidebar back to its top.
    private void SyncLinkItems()
    {
        if (linksHeader is null) return;
        var sessions = app.Links.Sessions;
        foreach (var closed in linkItems.Keys.Where(s => !sessions.Contains(s)).ToList())
        {
            var (item, remove) = linkItems[closed];
            remove();
            Nav.MenuItems.Remove(item);
            items.Remove(SidebarItem.OpenLink(closed.Id));
            linkItems.Remove(closed);
        }
        int at = Nav.MenuItems.IndexOf(linksHeader) + 1;
        foreach (var session in sessions)
        {
            if (!linkItems.TryGetValue(session, out var entry)) linkItems[session] = entry = LinkItem(session);
            int now = Nav.MenuItems.IndexOf(entry.Item);
            if (now != at)
            {
                // A new link, or a link at another place in the list.
                if (now >= 0) Nav.MenuItems.RemoveAt(now);
                Nav.MenuItems.Insert(at, entry.Item);
            }
            at++;
        }
    }

    private NavigationViewItem Add(SidebarItem tag, string title, string glyph)
    {
        var item = new NavigationViewItem { Content = title, Tag = tag, Icon = new FontIcon { Glyph = glyph } };
        Nav.MenuItems.Add(item);
        items[tag] = item;
        return item;
    }

    private (NavigationViewItem Item, Action Unsubscribe) LinkItem(LinkSession session)
    {
        var tag = SidebarItem.OpenLink(session.Id);
        var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var size = new TextBlock { Style = (Style)Application.Current.Resources["SecondaryTextStyle"], VerticalAlignment = VerticalAlignment.Center };
        var content = new Grid { ColumnSpacing = 6 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(size, 1);
        content.Children.Add(title);
        content.Children.Add(size);
        var icon = new FontIcon();
        var item = new NavigationViewItem { Content = content, Tag = tag, Icon = icon };
        void Update()
        {
            title.Text = session.Title;
            // The content is a grid: without a name, Narrator reads "NavigationViewItem".
            AutomationProperties.SetName(item, session.Title);
            // The address without the key (the part after #): a key on the screen is a key in a
            // screenshot or a screen share. An old-form link has only its key after the host.
            string address = LinkPresentation.WithoutKeys([session.Link])[0];
            ToolTipService.SetToolTip(item, address.Length > 80 || address.EndsWith('/') ? session.Title : address);
            size.Text = session.TotalSize is { } bytes ? Format.Bytes(bytes) : "";
            icon.Glyph = session.State switch
            {
                LinkState.Failed => Glyphs.Warning,
                LinkState.NeedsPassword => Glyphs.Lock,
                LinkState.Opening => Glyphs.Refresh,
                _ => session.Kind == LinkKind.Folder ? Glyphs.FolderOpen : Glyphs.Document,
            };
        }
        Update();
        PropertyChangedEventHandler changed = (_, _) => DispatcherQueue.TryEnqueue(Update);
        session.PropertyChanged += changed;

        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "Copy link", Icon = new FontIcon { Glyph = Glyphs.Copy } };
        copy.Click += (_, _) => Pasteboard.Copy(session.Link);
        var close = new MenuFlyoutItem { Text = "Close link", Icon = new FontIcon { Glyph = Glyphs.Cancel } };
        close.Click += (_, _) => app.Links.Close(session);
        var closeAll = new MenuFlyoutItem { Text = "Close all links…" };
        closeAll.Click += async (_, _) => await ConfirmCloseAll();
        menu.Items.Add(copy);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(close);
        menu.Items.Add(closeAll);
        item.ContextFlyout = menu;
        items[tag] = item;
        return (item, () => session.PropertyChanged -= changed);
    }

    private async Task ConfirmCloseAll()
    {
        if (App.MainWindow is not { } window) return;
        if (await window.Confirm($"Close all {app.Links.Sessions.Count} open links?",
                "The links, and their cache and thumbnails on this PC, are removed. Copy the links that you want to keep first.",
                "Close all links", "Cancel", destructive: true))
        {
            app.Links.CloseAll();
        }
    }

    private void UpdateBadges()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            SetBadge(bypassBadge, app.Bypass.ActiveCount);
            SetBadge(transfersBadge, app.Transfers.ActiveCount);
        });
    }

    private static void SetBadge(InfoBadge? badge, int count)
    {
        if (badge is null) return;
        badge.Value = count;
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSyncIcon()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (syncItem?.Icon is FontIcon icon)
                icon.Glyph = app.Syncs.StoppedCount > 0 || app.Syncs.IsStalled ? Glyphs.SyncError : Glyphs.Sync;
        });
    }

    private void UpdateFooter()
    {
        var session = app.Session;
        bool signedIn = session.IsSignedIn;
        AccountCard.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        if (!signedIn) return;
        AccountName.Text = session.DisplayName ?? session.Email ?? "Account";
        AccountPlan.Text = session.Account?.Plan ?? "";
        // No empty badge while the account loads.
        AccountPlanBadge.Visibility = AccountPlan.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (session.Account is { } account)
        {
            StorageBar.Value = account.StorageFraction;
            StorageBar.Visibility = Visibility.Visible;
            StorageText.Text = $"{Format.Bytes(account.StorageUsed)} of {Format.Bytes(account.StorageMax)}";
            StorageText.Visibility = Visibility.Visible;
        }
        // The content of the button is a panel: Narrator needs a name.
        AutomationProperties.SetName(AccountCard, session.Account is null ? $"Account, {AccountName.Text}"
            : $"Account, {AccountName.Text}, {AccountPlan.Text}, {StorageText.Text} used");
    }

    // MARK: Model changes

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Features.Session.Session.Phase):
                BuildMenu();
                UpdateFooter();
                Prepare();
                break;
            case nameof(Features.Session.Session.DisplayName) or nameof(Features.Session.Session.Email)
                or nameof(Features.Session.Session.Account):
                UpdateFooter();
                break;
        }
    }

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppModel.RevealRequest) when app.RevealRequest is { } handle && browser is not null:
                app.RevealRequest = null;
                if (selection == SidebarItem.CloudDrive) browser.Go(new Location.Folder(handle));
                else { pendingReveal = handle; Select(SidebarItem.CloudDrive); }
                break;
            case nameof(AppModel.LinkToShow) when app.LinkToShow is { } id:
                app.LinkToShow = null;
                Select(SidebarItem.OpenLink(id));
                break;
            case nameof(AppModel.BypassRequested) when app.BypassRequested:
                app.BypassRequested = false;
                Select(SidebarItem.Bypass);
                break;
            case nameof(AppModel.TransfersRequested) when app.TransfersRequested:
                app.TransfersRequested = false;
                Select(SidebarItem.Transfers);
                break;
        }
    }

    private List<Guid> sessionIds = [];

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var before = sessionIds;
        var after = app.Links.Sessions.Select(s => s.Id).ToList();
        sessionIds = after;
        foreach (var closed in linkPages.Keys.Where(id => !after.Contains(id)).ToList()) linkPages.Remove(closed);
        if (selection?.Link is { } id && !after.Contains(id))
        {
            var next = LinkCenter.Successor(id, before, after);
            selection = next is { } successor ? SidebarItem.OpenLink(successor)
                : app.Session.IsSignedIn ? SidebarItem.CloudDrive : null;
            if (selection is { } shown) Route(shown);
        }
        updatingSelection = true;
        SyncLinkItems();
        ApplySelection();
        updatingSelection = false;
        ShowDetail();
    }

    // MARK: Selection

    public void Select(SidebarItem item)
    {
        selection = item;
        ApplySelection();
        Route(item);
        ShowDetail();
    }

    private void ApplySelection()
    {
        updatingSelection = true;
        var item = selection == SidebarItem.Settings ? WinUI.As<NavigationViewItem>(Nav.SettingsItem)
            : selection is not null && items.TryGetValue(selection, out var found) ? found : null;
        Nav.SelectedItem = item;
        updatingSelection = false;
        // The account card is the item of the Account page.
        AccountSelected.Visibility = selection == SidebarItem.Account ? Visibility.Visible : Visibility.Collapsed;
        // The sidebar scrolls in a small window: a place chosen from elsewhere (the transfer
        // status, a link from another app) comes into view. After the layout: the item can be new.
        if (item is { Visibility: Visibility.Visible }) DispatcherQueue.TryEnqueue(() => item.StartBringIntoView());
    }

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (updatingSelection) return;
        var item = args.IsSettingsSelected ? SidebarItem.Settings : args.SelectedItemContainer?.Tag as SidebarItem;
        if (item is null || item == selection) return;
        selection = item;
        AccountSelected.Visibility = Visibility.Collapsed;
        Route(item);
        ShowDetail();
    }

    /// The pointer, Enter, Space and Narrator all invoke an item. Tapped comes only from the pointer.
    private void OnItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is SidebarItem item && item == SidebarItem.OpenLinksAction) app.ShowOpenLinks = true;
    }

    private void OnAccountClick(object sender, RoutedEventArgs e) => Select(SidebarItem.Account);

    private void OnLoginClick(object sender, RoutedEventArgs e) => app.Session.IsGuest = false;

    private void Prepare()
    {
        if (!app.Session.IsSignedIn)
        {
            browser?.Stop();
            browser = null;
            browserPage = null;
            if (selection?.Link is null)
            {
                selection = app.Links.Sessions.LastOrDefault() is { } last ? SidebarItem.OpenLink(last.Id) : null;
                ApplySelection();
            }
            ShowDetail();
            return;
        }
        if (browser is not null || preparingBrowser) return;
        preparingBrowser = true;
        var generation = app.Session.Generation;
        PrepareBrowser(generation).Forget();
    }

    private async Task PrepareBrowser(Guid generation)
    {
        try
        {
            // The root node takes the engine lock: not on the UI thread.
            var root = await app.Engine.RootHandle();
            if (browser is not null || !app.Session.IsSignedIn || generation != app.Session.Generation || root is not { } handle) return;
            browser = new BrowserModel(app.Engine, new Location.Folder(handle), app.Settings);
            browserPage = null;
            if (selection is null)
            {
                selection = SidebarItem.CloudDrive;
                ApplySelection();
            }
            Route(selection);
            ShowDetail();
            // The first page of the account: the arrows and Enter work with no click on the list.
            if (ReferenceEquals(Detail.Content, browserPage)) browserPage?.RequestFocus();
        }
        finally
        {
            preparingBrowser = false;
        }
    }

    private void Route(SidebarItem item)
    {
        if (browser is null || !item.IsBrowserPlace) return;
        if (item == SidebarItem.CloudDrive && pendingReveal is { } reveal)
        {
            pendingReveal = null;
            browser.Reset(new Location.Folder(reveal));
            return;
        }
        Func<Task<ulong?>>? special = item.Key switch
        {
            "cloudDrive" => app.Engine.RootHandle,
            "backups" => app.Engine.VaultHandle,
            "rubbish" => app.Engine.RubbishHandle,
            _ => null,
        };
        if (special is not null)
        {
            RouteSpecial(item, special).Forget();
            return;
        }
        Location? target = item.Key switch
        {
            "recents" => Location.Recent,
            "favourites" => Location.Favourite,
            "incoming" => Location.Incoming,
            "outgoing" => Location.Outgoing,
            "links" => Location.Links,
            _ => null,
        };
        if (target is not null) browser.Reset(target);
    }

    private async Task RouteSpecial(SidebarItem item, Func<Task<ulong?>> special)
    {
        // These nodes take the engine lock: not on the UI thread.
        if (await special() is not { } handle || selection != item || browser is null) return;
        browser.Reset(new Location.Folder(handle));
    }

    /// Shows the page of the selection. The page that is shown stays when its place is selected
    /// again, or when the open links change: a new page would lose its scroll position, its
    /// filter and the text typed in it.
    private void ShowDetail()
    {
        object? shown = Detail.Content;
        UIElement content = selection switch
        {
            { Link: { } id } => app.Links.Session(id) is { } session ? LinkPage(session) : Unavailable("Link closed"),
            { Key: "bypass" } => shown as BypassPage ?? new BypassPage(app),
            { Key: "transfers" } => shown as TransfersPage ?? new TransfersPage(app),
            { Key: "sync" } => shown as SyncPage ?? new SyncPage(app),
            { Key: "contacts" } => shown as ContactsPage ?? new ContactsPage(app),
            { Key: "account" } => shown as AccountPage ?? new AccountPage(app),
            { Key: "settings" } => shown as SettingsPage ?? new SettingsPage(app),
            { IsBrowserPlace: true } when browser is not null && app.Session.IsSignedIn => browserPage ??= new BrowserPage(app, browser),
            _ => shown as GuestWelcome ?? new GuestWelcome(app),
        };
        if (!ReferenceEquals(shown, content)) Detail.Content = content;
    }

    private LinkDetailPage LinkPage(LinkSession session)
    {
        if (!linkPages.TryGetValue(session.Id, out var page)) linkPages[session.Id] = page = new LinkDetailPage(app, session);
        return page;
    }

    private static UIElement Unavailable(string title) => new TextBlock
    {
        Text = title,
        Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // MARK: Links dropped on the sidebar

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.WebLink) || e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Link;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var text = await DroppedText(e);
        if (!string.IsNullOrWhiteSpace(text)) app.HandleIncoming(text, LinkSource.Drop);
    }

    /// The link or text of a drop, or null if the source app does not give it.
    internal static async Task<string?> DroppedText(DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        string? text = null;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.WebLink)) text = (await e.DataView.GetWebLinkAsync())?.ToString();
            else if (e.DataView.Contains(StandardDataFormats.Text)) text = await e.DataView.GetTextAsync();
        }
        catch (Exception)
        {
            // The source app took the data back.
        }
        finally
        {
            deferral.Complete();
        }
        return text;
    }

    // MARK: Keyboard (the menu commands of the macOS app)

    private void AddAccelerators()
    {
        void Key(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => { args.Handled = true; action(); };
            KeyboardAccelerators.Add(accelerator);
        }
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control, shift = VirtualKeyModifiers.Shift, alt = VirtualKeyModifiers.Menu;
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Key(VirtualKey.N, ctrl | shift, () => { if (ActiveBrowser is { CanUpload: true } b) b.NewFolderRequested = true; });
        Key(VirtualKey.U, ctrl, () => Upload(folders: false));
        Key(VirtualKey.U, ctrl | shift, () => Upload(folders: true));
        Key(VirtualKey.L, ctrl, () => app.ShowOpenLinks = true);
        Key(VirtualKey.V, ctrl | shift, () => app.OpenLinksFromClipboard().Forget());
        Key(VirtualKey.Left, alt, () => ActiveBrowser?.GoBack());
        Key(VirtualKey.Right, alt, () => ActiveBrowser?.GoForward());
        Key(VirtualKey.Up, alt, () => ActiveBrowser?.GoUp());
        // The Back and Forward keys of some keyboards.
        Key(VirtualKey.GoBack, VirtualKeyModifiers.None, () => ActiveBrowser?.GoBack());
        Key(VirtualKey.GoForward, VirtualKeyModifiers.None, () => ActiveBrowser?.GoForward());
        Key(VirtualKey.F5, VirtualKeyModifiers.None, () => ActiveBrowser?.Reload());
        Key(VirtualKey.Number1, ctrl, () => app.Settings.SetViewMode(BrowserViewMode.List, ActiveBrowser));
        Key(VirtualKey.Number2, ctrl, () => app.Settings.SetViewMode(BrowserViewMode.Grid, ActiveBrowser));
        // As the details pane of File Explorer.
        Key(VirtualKey.P, alt | shift, () => app.Settings.ShowInspector = !app.Settings.ShowInspector);
    }

    private void Upload(bool folders)
    {
        if (ActiveBrowser is not { CanUpload: true, CurrentFolder: { } folder }) return;
        app.ChooseAndUpload(folder, folders).Forget();
    }

    /// The back and forward buttons of the mouse, as in File Explorer.
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.XButton1Pressed) ActiveBrowser?.GoBack();
        else if (kind == PointerUpdateKind.XButton2Pressed) ActiveBrowser?.GoForward();
        else return;
        e.Handled = true;
    }
}

/// Without an account: open links as a guest.
public sealed partial class GuestWelcome : UserControl
{
    public GuestWelcome(AppModel app)
    {
        var button = new Button { Content = "Open links…", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Center };
        button.Click += (_, _) => app.ShowOpenLinks = true;
        Content = new StackPanel
        {
            Spacing = 12,
            MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = Glyphs.Link, FontSize = 40, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] },
                new TextBlock { Text = "Open MEGA links", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock
                {
                    Text = "Paste file or folder links to browse, preview and download them. You can open many links at the same time.",
                    TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                },
                button,
            },
        };
    }
}
