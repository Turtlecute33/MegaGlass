// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using MegaGlass.Features.Links;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace MegaGlass.Features.Bypass;

/// The queue of links to bypass, and the panel where a page waits for you.
public sealed partial class BypassPage : UserControl
{
    private readonly AppModel app;
    private readonly BypassCenter center;
    /// The jobs, newest first.
    private readonly ObservableCollection<BypassJob> shown = [];
    private BypassJob? panelJob;
    private BypassBrowser? panelBrowser;

    public BypassPage(AppModel app)
    {
        this.app = app;
        center = app.Bypass;
        InitializeComponent();
        JobList.ItemsSource = shown;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        center.PropertyChanged += OnCenterChanged;
        center.Jobs.CollectionChanged += OnJobsChanged;
        app.Settings.PropertyChanged += OnSettingsChanged;
        Rebuild();
        UpdateServices();
        UpdatePanel();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        center.PropertyChanged -= OnCenterChanged;
        center.Jobs.CollectionChanged -= OnJobsChanged;
        app.Settings.PropertyChanged -= OnSettingsChanged;
        Watch(null, null);
        // The page of the panel goes on in the hidden host while another page is shown.
        center.Browser?.Hide(center.WebViewHost(), from: WebPanel);
    }

    // MARK: List

    private void Rebuild()
    {
        shown.Clear();
        foreach (var job in center.Jobs.Reverse()) shown.Add(job);
        UpdateQueue();
    }

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: 1 } && e.NewStartingIndex == center.Jobs.Count - 1:
                shown.Insert(0, (BypassJob)e.NewItems[0]!);
                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: 1 }:
                shown.Remove((BypassJob)e.OldItems[0]!);
                break;
            case NotifyCollectionChangedAction.Replace when e.OldItems is { Count: 1 } && e.NewItems is { Count: 1 }
                                                          && shown.IndexOf((BypassJob)e.OldItems[0]!) is >= 0 and var index:
                shown[index] = (BypassJob)e.NewItems[0]!;
                break;
            default:
                Rebuild();
                return;
        }
        UpdateQueue();
    }

    private void UpdateQueue()
    {
        int waiting = center.Jobs.Count(j => !j.IsFinished);
        Subtitle.Text = waiting == 0 ? "Idle" : $"{waiting} in queue";
        EmptyState.Visibility = center.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearFinishedButton.IsEnabled = center.Jobs.Count > waiting;
    }

    private void UpdateServices()
    {
        var names = center.Providers.Where(p => center.IsEnabled(p) && p.Kind != BypassProviderKind.Direct).Select(p => p.Name);
        ServicesText.Text = $"Links are sent to the enabled services ({string.Join(", ", names)}). You are asked only if they all fail.";
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(app.Settings.BypassBlockAds)) UpdateAdToggle();
    }

    // MARK: Input

    private void OnLinksChanged(object sender, TextChangedEventArgs e)
        => ResolveButton.IsEnabled = !string.IsNullOrWhiteSpace(LinksBox.Text);

    private async void OnPaste(object sender, RoutedEventArgs e)
    {
        if (await Pasteboard.ReadText() is not { Length: > 0 } text) return;
        string lines = text.ReplaceLineEndings("\r");
        LinksBox.Text += (LinksBox.Text.Length == 0 ? "" : "\r") + lines;
        LinksBox.SelectionStart = LinksBox.Text.Length;
    }

    private void OnResolve(object sender, RoutedEventArgs e)
    {
        app.HandleIncoming(LinksBox.Text, LinkSource.Paste, forceBypass: true);
        LinksBox.Text = "";
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.WebLink) || e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Link;
            e.Handled = true;
        }
    }

    /// Dropped links all go to Bypass (not only those of the protector domains).
    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var text = await MainShell.DroppedText(e);
        if (!string.IsNullOrWhiteSpace(text)) app.HandleIncoming(text, LinkSource.Drop, forceBypass: true);
    }

    private void OnClearFinished(object sender, RoutedEventArgs e) => center.ClearFinished();

    /// Settings, where the services are chosen and ordered.
    private void OnServices(object sender, RoutedEventArgs e)
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is MainShell shell)
            {
                shell.Select(SidebarItem.Settings);
                return;
            }
        }
    }

    // MARK: Job actions

    private void OnJobMenu(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BypassJob job } button) Menu(job).ShowAt(button);
    }

    private void OnJobContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BypassJob job } element) return;
        e.Handled = true;
        var menu = Menu(job);
        if (e.TryGetPosition(element, out var point)) menu.ShowAt(element, point);
        else menu.ShowAt(element);
    }

    private MenuFlyout Menu(BypassJob job)
    {
        var menu = new MenuFlyout();
        void Add(string text, string? glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            if (glyph is not null) item.Icon = new FontIcon { Glyph = glyph };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (job.MegaLinks.Count > 0)
        {
            int keep = app.Settings.BypassKeepLargest;
            if (keep > 0 && job.MegaLinks.Count > keep)
            {
                Add(keep == 1 ? "Open the largest MEGA link" : $"Open the {keep} largest MEGA links", Glyphs.Link, () => center.OpenLinks(job));
                Add($"Open all {job.MegaLinks.Count} MEGA links", null, () => center.OpenLinks(job, all: true));
            }
            else
            {
                Add("Open MEGA links", Glyphs.Link, () => center.OpenLinks(job));
            }
            Add("Copy MEGA links", Glyphs.Copy, () => Pasteboard.Copy(string.Join("\r\n", job.MegaLinks)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (job.IsFinished) Add("Try again", Glyphs.Refresh, () => center.Retry(job));
        Add("Copy original link", Glyphs.Copy, () => Pasteboard.Copy(job.Link));
        var remove = new MenuFlyoutItem { Text = "Remove", Icon = new FontIcon { Glyph = Glyphs.Delete } };
        remove.Click += (_, _) => center.Remove(job);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(remove);
        return menu;
    }

    // MARK: Panel

    private void OnCenterChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BypassCenter.Current) or nameof(BypassCenter.Provider) or nameof(BypassCenter.Browser)
                or nameof(BypassCenter.WaitingForYou):
                UpdatePanel();
                break;
            case nameof(BypassCenter.Providers):
                UpdateServices();
                break;
            case nameof(BypassCenter.ActiveCount):
                UpdateQueue();
                break;
        }
    }

    /// Follows the job and the web view of the panel.
    private void Watch(BypassJob? job, BypassBrowser? browser)
    {
        if (!ReferenceEquals(panelJob, job))
        {
            if (panelJob is not null) panelJob.PropertyChanged -= OnPanelJobChanged;
            panelJob = job;
            if (job is not null) job.PropertyChanged += OnPanelJobChanged;
        }
        if (!ReferenceEquals(panelBrowser, browser))
        {
            if (panelBrowser is not null) panelBrowser.PropertyChanged -= OnPanelBrowserChanged;
            panelBrowser = browser;
            if (browser is not null) browser.PropertyChanged += OnPanelBrowserChanged;
        }
    }

    private void OnPanelJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BypassJob.Status)) UpdatePanel();
    }

    private void OnPanelBrowserChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BypassBrowser.Host)) UpdatePanel();
    }

    private void UpdatePanel()
    {
        var job = center.Current;
        var browser = center.Browser;
        Watch(job, browser);
        browser?.ShowIn(WebPanel);
        bool active = job is not null;
        if (job is not null)
        {
            PanelGlyph.Glyph = Glyph(job.Status);
            PanelGlyph.Foreground = Tint(job.Status);
            PanelTitle.Text = center.Provider?.Name ?? "Bypass";
            PanelStatus.Text = job.Status.Text;
        }
        else
        {
            PanelGlyph.Glyph = "";
            PanelGlyph.Foreground = ThemeBrush("TextFillColorSecondaryBrush");
            PanelTitle.Text = "Bypass";
            PanelStatus.Text = "Services run by themselves. This panel needs you only if they all fail.";
        }
        // The warning first: the site of each page that is not MEGA.
        string? host = active ? browser?.Host : null;
        SiteWarning.IsOpen = host is not null;
        SiteWarning.Title = host is null ? "" : $"Web page of {host}";
        PanelButtons.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        UpdateAdToggle();
    }

    /// The buttons of the panel with their text, or as icons with a tooltip in a narrow panel
    /// (a small window with the sidebar open), where the three texts do not fit.
    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e) => ShowPanelButtons(compact: e.NewSize.Width < 330);

    private bool? compactButtons;

    private void ShowPanelButtons(bool compact)
    {
        if (compactButtons == compact) return;
        compactButtons = compact;
        void Set(Button button, string text, string glyph)
        {
            button.Content = compact ? new FontIcon { Glyph = glyph, FontSize = 14 } : text;
            button.Padding = compact ? new Thickness(10, 6, 10, 6) : new Thickness(11, 5, 11, 6);
        }
        Set(CollectButton, "Collect now", Glyphs.Download);
        Set(NextButton, "Next service", "\uE893");
        Set(StopButton, "Stop", "\uE71A");
    }

    /// Ads on or off in the web pages; the page of the panel loads again.
    private void UpdateAdToggle()
    {
        bool on = app.Settings.BypassBlockAds;
        AdToggle.IsChecked = on;
        ToolTipService.SetToolTip(AdToggle, on
            ? "Ads are blocked. Click to allow them (for a locker that needs them)."
            : "Ads are allowed. Click to block them.");
    }

    private void OnAdToggle(object sender, RoutedEventArgs e)
    {
        app.Settings.BypassBlockAds = AdToggle.IsChecked == true;
        center.ApplyAdBlocking(reloadPanel: true);
        UpdateAdToggle();
    }

    private void OnCollectNow(object sender, RoutedEventArgs e) => center.CollectNow();

    private void OnNextService(object sender, RoutedEventArgs e) => center.SkipService();

    private void OnStop(object sender, RoutedEventArgs e) => center.CancelCurrent();

    // MARK: Bindings

    public static string Glyph(BypassStatus status) => status switch
    {
        BypassStatus.Waiting => "",
        BypassStatus.Running => Glyphs.Sync,
        BypassStatus.NeedsYou => "",
        BypassStatus.Done => "",
        _ => "",
    };

    public static Brush Tint(BypassStatus status) => ThemeBrush(status switch
    {
        BypassStatus.NeedsYou => "SystemFillColorCautionBrush",
        BypassStatus.Done => "SystemFillColorSuccessBrush",
        BypassStatus.Failed => "SystemFillColorCriticalBrush",
        _ => "TextFillColorSecondaryBrush",
    });

    public static Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility Any(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// Shows or hides the steps of a job (the list under the button).
    private void OnStepsToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Parent: Panel parent } toggle) return;
        bool expanded = toggle.IsChecked == true;
        int index = parent.Children.IndexOf(toggle);
        if (index + 1 < parent.Children.Count) parent.Children[index + 1].Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (toggle.Content is StackPanel content && content.Children.Count > 0 && content.Children[0] is FontIcon chevron)
        {
            chevron.Glyph = expanded ? "" : "";
        }
    }

    public static string StepsTitle(int count) => count == 1 ? "1 step" : $"{count} steps";

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];
}
