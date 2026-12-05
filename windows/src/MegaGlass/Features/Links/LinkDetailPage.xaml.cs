// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using AccountSession = MegaGlass.Features.Session.Session;

namespace MegaGlass.Features.Links;

/// One open link in the main window: opening, the password, a failure with Try again, the file
/// of a file link, or the browser of a folder link.
public sealed partial class LinkDetailPage : UserControl
{
    private readonly AppModel app;
    private readonly LinkSession session;
    private BrowserModel? shownBrowser;
    /// The node whose picture shows (or loads) in the file view.
    private ulong? shownPicture;
    private CancellationTokenSource? pictureLoad;
    private bool unlocking;
    private bool loaded;

    public LinkDetailPage(AppModel app, LinkSession session)
    {
        this.app = app;
        this.session = session;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        loaded = true;
        session.PropertyChanged += OnSessionChanged;
        app.Session.PropertyChanged += OnAccountChanged;
        // The engines of the links selected least recently stop first.
        app.Links.Select(session);
        Update();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        loaded = false;
        session.PropertyChanged -= OnSessionChanged;
        app.Session.PropertyChanged -= OnAccountChanged;
        pictureLoad?.Cancel();
        pictureLoad = null;
        shownPicture = null;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => OnUiThread(Update);

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountSession.IsSignedIn)) OnUiThread(UpdateImport);
    }

    private void OnUiThread(Action action)
    {
        if (DispatcherQueue.HasThreadAccess) action();
        else DispatcherQueue.TryEnqueue(() => action());
    }

    private void Update()
    {
        if (!loaded) return;
        var state = session.State;
        bool folderReady = state == LinkState.Ready && session.Browser is not null;
        bool fileReady = state == LinkState.Ready && !folderReady && session is { FileItem: not null, FileNode: not null, FileThumbnails: not null };
        bool askedPassword = PasswordPanel.Visibility == Visibility.Visible;
        Show(OpeningPanel, state is LinkState.Idle or LinkState.Opening);
        Show(PasswordPanel, state == LinkState.NeedsPassword);
        // The password field gets the focus when the panel shows, after this update.
        if (!askedPassword && state == LinkState.NeedsPassword)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (loaded && session.State == LinkState.NeedsPassword) PasswordInput.Focus(FocusState.Programmatic);
            });
        }
        Show(FailedPanel, state == LinkState.Failed);
        Show(FilePanel, fileReady);
        Show(FolderHost, folderReady);

        if (state == LinkState.Idle && !session.IsClosed)
        {
            // A folder link starts its engine only when you select it, also after the engine
            // limit stopped it. After this update, not inside it.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (loaded && session.State == LinkState.Idle) session.BeginOpen(app.Engine, app.Settings.WorkerThreads);
            });
        }
        PasswordError.IsOpen = session.PasswordRejected;
        FailureBar.Message = session.FailureMessage ?? "";

        if (folderReady)
        {
            if (!ReferenceEquals(shownBrowser, session.Browser))
            {
                shownBrowser = session.Browser;
                FolderHost.Content = new BrowserPage(app, session.Browser!);
            }
        }
        else if (shownBrowser is not null)
        {
            shownBrowser = null;
            FolderHost.Content = null;
        }

        if (fileReady) ShowFile(session.FileItem!, session.FileNode!, session.FileThumbnails!);
    }

    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    // MARK: File link

    private void ShowFile(NodeItem item, NodeRef node, ThumbnailStore store)
    {
        FileName.Text = item.Name;
        FileDetails.Text = string.Join(" · ", new[]
        {
            item.KindTitle,
            item.Duration > 0 ? Format.Playtime(item.Duration) : null,
            Format.Bytes(item.Size),
        }.Where(part => !string.IsNullOrEmpty(part)));
        UpdateImport();
        if (shownPicture == item.Id) return;
        shownPicture = item.Id;
        pictureLoad?.Cancel();
        var cancel = pictureLoad = new CancellationTokenSource();
        FilePicture.Source = null;
        Show(FilePicture, false);
        Show(FileIcon, true);
        LoadPicture(item, node, store, cancel.Token).Forget();
    }

    /// The thumbnail at once, then the larger preview when the file has one.
    private async Task LoadPicture(NodeItem item, NodeRef node, ThumbnailStore store, CancellationToken cancellation)
    {
        if (item.HasThumbnail && await store.Thumbnail(item.Id, node, cancellation) is { } thumbnail)
        {
            await ShowPicture(thumbnail, cancellation);
        }
        if (item.HasPreview && await store.Preview(item.Id, node, cancellation) is { } preview)
        {
            await ShowPicture(preview, cancellation);
        }
    }

    private async Task ShowPicture(string path, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return;
        try
        {
            var bitmap = new BitmapImage();
            using (var stream = await FileRandomAccessStream.OpenAsync(path, Windows.Storage.FileAccessMode.Read))
            {
                await bitmap.SetSourceAsync(stream);
            }
            if (cancellation.IsCancellationRequested) return;
            FilePicture.Source = bitmap;
            Show(FilePicture, true);
            Show(FileIcon, false);
        }
        catch (Exception error)
        {
            // The icon stays.
            System.Diagnostics.Debug.WriteLine($"Link picture: {error.Message}");
        }
    }

    private void UpdateImport() => Show(ImportButton, app.Session.IsSignedIn);

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (session.FileNode is { } node) app.Download(node).Forget();
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (session.FileNode is not { } node || XamlRoot is null) return;
        if (await FolderPickerDialog.Pick(app, XamlRoot, "Import to Cloud Drive", "Import") is { } folder)
        {
            await app.ImportPublicNode(node, folder);
        }
    }

    /// The preview window finds the file through the link (LinkCenter.FileLink): no engine has
    /// the node of a file link.
    private void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (session.FileItem is { } item) app.OpenPreview?.Invoke(new PreviewRequest(session.EngineId, item.Id));
    }

    // MARK: Password

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => DecryptButton.IsEnabled = PasswordInput.Password.Length > 0 && !unlocking;

    private void OnPasswordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        Unlock().Forget();
    }

    private void OnDecryptClick(object sender, RoutedEventArgs e) => Unlock().Forget();

    private async Task Unlock()
    {
        string password = PasswordInput.Password;
        if (unlocking || password.Length == 0) return;
        unlocking = true;
        DecryptButton.IsEnabled = false;
        try
        {
            await session.Unlock(password, app.Engine, app.Settings.WorkerThreads);
        }
        finally
        {
            unlocking = false;
            DecryptButton.IsEnabled = PasswordInput.Password.Length > 0;
        }
        if (session.State == LinkState.NeedsPassword)
        {
            // Wrong: type it again.
            PasswordInput.Focus(FocusState.Programmatic);
            PasswordInput.SelectAll();
        }
    }

    // MARK: Failure

    private void OnRetryClick(object sender, RoutedEventArgs e)
        // A second click does nothing while the first attempt runs; Close link cancels it.
        => session.BeginOpen(app.Engine, app.Settings.WorkerThreads);

    private void OnCloseLinkClick(object sender, RoutedEventArgs e) => app.Links.Close(session);
}
