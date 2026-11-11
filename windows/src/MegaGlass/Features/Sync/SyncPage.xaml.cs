// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Transfers;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace MegaGlass.Features.Sync;

/// The syncs and backups as cards, and the items that need you.
public sealed partial class SyncPage : UserControl
{
    private readonly AppModel app;
    private readonly SyncCenter center;
    private readonly ObservableCollection<SyncEntry> twoWay = [];
    private readonly ObservableCollection<SyncEntry> backups = [];
    private bool attached;

    public SyncPage(AppModel app)
    {
        this.app = app;
        center = app.Syncs;
        InitializeComponent();
        // The buttons and the menu of a card find their sync through DataContext.
        RepeaterRows.KeepDataContext(SyncsList);
        RepeaterRows.KeepDataContext(BackupsList);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (attached) return;
        attached = true;
        center.Syncs.CollectionChanged += OnSyncsChanged;
        center.PropertyChanged += OnCenterChanged;
        SyncsList.ItemsSource = twoWay;
        BackupsList.ItemsSource = backups;
        Rebuild();
        UpdateStatus();
        UpdateIssues();
        center.Reload();
    }

    /// The sidebar makes a new page each time: this one lets go of the center's entries.
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!attached) return;
        attached = false;
        center.Syncs.CollectionChanged -= OnSyncsChanged;
        center.PropertyChanged -= OnCenterChanged;
        SyncsList.ItemsSource = null;
        BackupsList.ItemsSource = null;
        IssuesList.ItemsSource = null;
    }

    private void OnSyncsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void OnCenterChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SyncCenter.Stalls):
                UpdateIssues();
                break;
            case nameof(SyncCenter.StoppedCount) or nameof(SyncCenter.IsStalled) or nameof(SyncCenter.IsSyncing):
                UpdateStatus();
                break;
        }
    }

    private void Rebuild()
    {
        ListSync.Apply(twoWay, center.Syncs.Where(s => !s.IsBackup).ToList());
        ListSync.Apply(backups, center.Syncs.Where(s => s.IsBackup).ToList());
        SyncsHeader.Visibility = twoWay.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupsHeader.Visibility = backups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = center.Syncs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStatus()
    {
        Subtitle.Text = center.StoppedCount > 0 ? "A sync or backup stopped"
            : center.IsStalled ? "Some items need your attention"
            : center.IsSyncing ? "Syncing"
            : "Up to date";
    }

    private void UpdateIssues()
    {
        IssuesList.ItemsSource = center.Stalls;
        IssuesHeader.Visibility = center.Stalls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: Template helpers (x:Bind functions)

    public static string TypeGlyph(bool isBackup) => isBackup ? "" : "";
    public static Visibility Running(bool isRunning, bool hasError) => isRunning && !hasError ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility Idle(bool isRunning, bool hasError) => !isRunning && !hasError ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    public static string Labeled(string label, string value) => $"{label}: {value}";

    // MARK: Actions

    private void OnAddSyncClick(object sender, RoutedEventArgs e) => AddSyncDialog.Run(app, MegaEngine.SyncTypeTwoWay, XamlRoot).Forget();

    private void OnAddBackupClick(object sender, RoutedEventArgs e) => AddSyncDialog.Run(app, MegaEngine.SyncTypeBackup, XamlRoot).Forget();

    private static SyncEntry? EntryOf(object sender) => (sender as FrameworkElement)?.DataContext as SyncEntry;

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is not { } sync) return;
        bool running = sync.IsRunning;
        string kind = sync.IsBackup ? "backup" : "sync";
        if (sender is Button button) button.IsEnabled = false;
        try
        {
            await center.SetRunning(sync, !running);
        }
        catch (Exception error)
        {
            app.Show(error, running ? $"The {kind} did not pause" : $"The {kind} did not resume");
        }
        finally
        {
            if (sender is Button done) done.IsEnabled = true;
        }
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button && EntryOf(sender) is { } sync) Menu(sync).ShowAt(button);
    }

    /// Right click, the menu key and Shift+F10 on a card.
    private void OnSyncContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (EntryOf(sender) is not { } sync) return;
        args.Handled = true;
        var menu = Menu(sync);
        if (args.TryGetPosition(sender, out var point)) menu.ShowAt(sender, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(sender as FrameworkElement);
    }

    private MenuFlyout Menu(SyncEntry sync)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action action)
        {
            var entry = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
        Add("Show in File Explorer", Glyphs.FolderOpen, () => ShowInExplorer(sync).Forget());
        if (sync.CanShowInMega) Add("Show in MEGA", Glyphs.Cloud, () => app.RevealRequest = sync.Info.RemoteHandle);
        Add("Rescan", Glyphs.Refresh, () => center.Rescan(sync));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Remove…", Glyphs.Delete, () => ConfirmRemove(sync).Forget());
        return menu;
    }

    private async Task ShowInExplorer(SyncEntry sync)
    {
        try
        {
            await ShellFolders.OpenFolder(sync.LocalPath);
        }
        catch (Exception error)
        {
            app.Show(error, "The folder did not open");
        }
    }

    private async Task ConfirmRemove(SyncEntry sync)
    {
        if (App.MainWindow is not { } window) return;
        string kind = sync.IsBackup ? "backup" : "sync";
        if (!await window.Confirm($"Stop this {kind}?", "The files stay on this PC and in MEGA. Only the connection is removed.",
                                  "Remove", "Cancel", destructive: true))
        {
            return;
        }
        try
        {
            await center.Remove(sync);
        }
        catch (Exception error)
        {
            app.Show(error, $"The {kind} was not removed");
        }
    }
}
