// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MegaGlass.Features.Browser;

/// Picks a folder in the account Cloud Drive.
public sealed partial class FolderPickerDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly string verb;
    private readonly HashSet<ulong> excluded;
    private readonly List<NodeItem> path = [];
    private readonly ObservableCollection<NodeItem> folders = [];
    /// Read once, off the UI thread (the engine lock).
    private ulong? rootHandle;
    /// The folder that `folders` lists.
    private ulong? loadedParent;
    private ulong? chosen;
    private int loadRevision;
    /// The list showed a folder once.
    private bool listed;

    private FolderPickerDialog(AppModel app, string title, string action, IReadOnlyCollection<ulong>? excluded)
    {
        this.app = app;
        // "Move" or "Move here": the button says "Move here" for the shown folder, "Move" for
        // the selected subfolder.
        verb = action.EndsWith(" here", StringComparison.OrdinalIgnoreCase) ? action[..^5] : action;
        this.excluded = excluded?.ToHashSet() ?? [];
        InitializeComponent();
        Title = title;
        FolderList.ItemsSource = folders;
        FolderList.AddHandler(KeyDownEvent, new KeyEventHandler(OnListKeyDown), handledEventsToo: true);
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        UpdatePath();
        UpdateButton();
        PrimaryButtonClick += OnPrimaryClick;
        Opened += (_, _) =>
        {
            app.Engine.PropertyChanged += OnEngineChanged;
            Load().Forget();
        };
        Closed += (_, _) => app.Engine.PropertyChanged -= OnEngineChanged;
    }

    /// The account folder that you choose, or null. `action`: the verb of the button ("Move";
    /// "Move here" works too). `excluded`: handles that cannot be the destination (the moved
    /// items).
    public static async Task<ulong?> Pick(AppModel app, XamlRoot root, string title, string action,
                                          IReadOnlyCollection<ulong>? excluded = null)
    {
        var dialog = new FolderPickerDialog(app, title, action, excluded);
        var result = await Dialogs.Show(dialog, root);
        return result == ContentDialogResult.Primary ? dialog.chosen : null;
    }

    private ulong? Current => path.Count > 0 ? path[^1].Id : rootHandle;

    private NodeItem? Selected => FolderList.SelectedItem as NodeItem;

    private void OnEngineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MegaEngine.NodeChange)) Load().Forget();
    }

    private async Task Load()
    {
        int revision = ++loadRevision;
        var engine = app.Engine;
        if (rootHandle is null)
        {
            rootHandle = await engine.RootHandle();
            if (revision != loadRevision) return;
        }
        ulong? parent = Current;
        // A new folder clears the selection; a refresh of the same folder keeps it.
        if (parent != loadedParent) FolderList.SelectedItem = null;
        List<NodeItem> result;
        try
        {
            result = await EngineQueue.Run(() => parent is { } handle
                ? engine.ChildrenNow(handle, SortKeys.OrderDefaultAsc, folderSizes: false)?.Where(i => i.IsFolder).ToList() ?? []
                : []);
        }
        catch (Exception)
        {
            result = [];
        }
        if (revision != loadRevision || parent != Current) return;
        bool opened = parent != loadedParent || !listed;
        listed = true;
        // Every change in the account comes here (each upload, each sync step): the same folders
        // again keep the list, so it does not jump back to its top while you look for a folder.
        if (opened || !result.SequenceEqual(folders))
        {
            ulong? selected = Selected?.Id;
            folders.Clear();
            foreach (var folder in result) folders.Add(folder);
            if (selected is { } id) FolderList.SelectedItem = folders.FirstOrDefault(f => f.Id == id);
        }
        loadedParent = parent;
        EmptyText.Visibility = folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton();
        // The keys of the list (Right, Left, Backspace) work at once in each folder: the row with
        // the focus went with the last folder, and at first the focus is on the path.
        if (opened && folders.Count > 0 && !NewFolderFlyout.IsOpen)
        {
            // The rows of the new list exist after its layout.
            FolderList.UpdateLayout();
            (WinUI.As<Control>(FolderList.ContainerFromIndex(0)) ?? FolderList).Focus(FocusState.Programmatic);
        }
    }

    private void Open(NodeItem folder)
    {
        if (excluded.Contains(folder.Id)) return;
        path.Add(folder);
        UpdatePath();
        Load().Forget();
    }

    private void UpdatePath() => PathBar.ItemsSource = new List<string>(["Cloud Drive", .. path.Select(f => f.Name)]);

    private void UpdateButton()
    {
        PrimaryButtonText = Selected is null ? $"{verb} here" : verb;
        IsPrimaryButtonEnabled = (Selected?.Id ?? Current) is { } target && !excluded.Contains(target);
    }

    private void OnPathClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        int keep = args.Index;
        if (keep >= path.Count + 1) return;
        path.RemoveRange(keep, path.Count - keep);
        UpdatePath();
        Load().Forget();
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if ((Selected?.Id ?? Current) is { } target && !excluded.Contains(target)) chosen = target;
        else args.Cancel = true;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButton();

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid { Children: [NodeIcon icon, ..] }) return;
        if (args.InRecycleQueue)
        {
            icon.Clear();
            return;
        }
        if (args.Item is not NodeItem item) return;
        icon.Show(item, null);
        // The moved items cannot hold themselves.
        args.ItemContainer.IsEnabled = !excluded.Contains(item.Id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer, item.Name);
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is NodeItem folder) Open(folder);
    }

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            // Into the selected folder; Enter chooses it.
            case VirtualKey.Right when Selected is { } folder:
                e.Handled = true;
                Open(folder);
                break;
            case VirtualKey.Back or VirtualKey.Left when path.Count > 0:
                e.Handled = true;
                GoUp();
                break;
        }
    }

    /// The back button of the mouse goes up, as Backspace does.
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (path.Count == 0 || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed) return;
        e.Handled = true;
        GoUp();
    }

    private void GoUp()
    {
        path.RemoveAt(path.Count - 1);
        UpdatePath();
        Load().Forget();
    }

    // MARK: New folder

    private string NewName => NewFolderName.Text.Trim();
    private bool NewNameValid => NewName.Length > 0 && !NewName.Contains('/');

    private void OnNewFolderOpened(object? sender, object e)
    {
        NewFolderName.Text = "New folder";
        NewFolderName.Focus(FocusState.Programmatic);
        NewFolderName.SelectAll();
        CreateButton.IsEnabled = NewNameValid;
    }

    private void OnNewFolderTextChanged(object sender, TextChangedEventArgs e) => CreateButton.IsEnabled = NewNameValid;

    private void OnNewFolderKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        // Enter must not choose the folder of the dialog.
        e.Handled = true;
        CreateFolder();
    }

    private void OnCreateClick(object sender, RoutedEventArgs e) => CreateFolder();

    private void CreateFolder()
    {
        if (!NewNameValid || Current is not { } parent) return;
        string name = NewName;
        NewFolderFlyout.Hide();
        // The list reloads with the engine change.
        app.CreateFolder(name, parent, app.Engine).Forget();
    }
}
