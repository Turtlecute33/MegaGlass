// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using VirtualKey = Windows.System.VirtualKey;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using SessionModel = MegaGlass.Features.Session.Session;

namespace MegaGlass.Features.Preview;

/// Preview window and media viewer. Video and audio stream through the engine's local HTTP
/// server (127.0.0.1 only, and only for links it made), so playback starts at once. Pictures
/// show their 1000 px preview first, then the file. PDF and text files are decrypted to a
/// private cache folder and show here; other files open in their app from that folder.
/// Keys: pictures ← → go to the previous or next media file; video and audio ← → and J L skip
/// 10 s and show the bar for a moment; Ctrl or Alt + ← → go to the previous or next media file
/// everywhere, as do the back and forward buttons of the mouse. Space plays and pauses, F11 is
/// full screen, Esc closes, Ctrl+S downloads.
public sealed partial class PreviewWindow : Window
{
    private static readonly List<PreviewWindow> windows = [];

    private enum Phase { Loading, Picture, Media, Pdf, Text, Card, Failed }

    /// A button of the card and what it does.
    private readonly record struct CardAction(string Title, Action Run, bool Primary = false);

    /// A decoded picture and its size in pixels.
    private sealed record PictureData(ImageSource Source, int Width, int Height);

    /// Where the file comes from: an engine that knows its node (the account, a folder link),
    /// or a file link, whose one node the account engine reads, downloads and streams.
    private sealed record FileSource(MegaEngine Engine, ThumbnailStore Thumbnails, LinkSession? FileLink)
    {
        /// The node of a file link. The link owns it: the window never frees it.
        public NodeRef? FileNode => FileLink?.FileNode;
    }

    private readonly AppModel app;
    private readonly PreviewRequest request;
    private readonly nint hwnd;
    private readonly OverlappedPresenter? overlapped;
    private readonly DispatcherQueueTimer engineCheck;
    private readonly List<LinkSession> watchedLinks = [];
    private readonly FontFamily textFont;
    private readonly FontFamily monospacedFont = new("Cascadia Mono, Consolas, Courier New");

    private ulong? current;
    private Phase phase = Phase.Loading;
    private NodeItem? item;
    private FileSource? shownSource;
    private bool allowLargeDownload;
    private bool invalidated;
    private bool closed;
    private bool isActive;
    private bool focusedOnce;
    /// This window counts in AppModel.PreviewEngines for this engine ID.
    private string? usedEngine;
    private CancellationTokenSource? loadCancel;
    private LoadScope? scope;
    /// The download of the shown file, and its decrypted copy once it is ready.
    private PreviewDownload? download;
    private string? localFile;
    /// The local file has the Mark of the Web: only then another app opens it.
    private bool localFileMarked;
    /// A .ts or .mts file that is TypeScript.
    private bool isText;
    private CardAction[] cardActions = [];
    private int pictureWidth, pictureHeight;
    /// A new picture shows at zoom 1 when its view gets its size.
    private bool zoomResetPending;
    /// The zoom factor that shows one pixel of the picture on one pixel of the screen.
    private double actualSizeZoom = 1;

    /// Opens a window for the request, or brings its window to the front.
    public static void Open(AppModel app, PreviewRequest request)
    {
        // The window that shows the file now (it can have gone on to the next file of its folder).
        if (windows.FirstOrDefault(w => w.request.EngineId == request.EngineId && w.Shown == request.Handle) is { } open)
        {
            if (!open.invalidated)
            {
                open.BringToFront();
                return;
            }
            // The window of a closed session: a new one loads the file again.
            open.Close();
        }
        var window = new PreviewWindow(app, request);
        windows.Add(window);
        window.Activate();
    }

    /// At quit: the windows close before the engines stop, so each one stops its player and
    /// removes its decrypted files, and none stays on screen with a dead stream.
    public static void CloseAll()
    {
        foreach (var window in windows.ToList()) window.Close();
    }

    private PreviewWindow(AppModel app, PreviewRequest request)
    {
        this.app = app;
        this.request = request;
        InitializeComponent();
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        textFont = TextViewer.FontFamily;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "MegaGlass.ico"));
        WindowPlacement.Fit(AppWindow, hwnd, 960, 680);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            overlapped = presenter;
            presenter.PreferredMinimumWidth = Scale(480);
            presenter.PreferredMinimumHeight = Scale(360);
        }
        Activated += OnActivated;
        Closed += OnClosed;
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);

        app.PropertyChanged += OnAppChanged;
        app.Session.PropertyChanged += OnSessionChanged;
        app.Links.Sessions.CollectionChanged += OnLinksChanged;
        WatchLinks();
        PlayerElement.RegisterPropertyChangedCallback(MediaPlayerElement.IsFullWindowProperty, OnPlayerFullWindowChanged);
        // Events can be missed while a link closes: a light check every few seconds.
        engineCheck = DispatcherQueue.CreateTimer();
        engineCheck.Interval = TimeSpan.FromSeconds(2);
        engineCheck.Tick += (_, _) => CheckEngine();
        engineCheck.Start();
        InitializeMedia();

        UpdateChrome();
        StartLoad();
    }

    private ulong Shown => current ?? request.Handle;
    private IReadOnlyList<ulong> Siblings => request.Siblings;
    private int? Index => IndexOf(Shown) is var index and >= 0 ? index : null;
    private bool IsMedia => phase == Phase.Media;
    private bool CanDownload => item is not null && !invalidated && Source() is not null;

    /// The engine of the request, or the file link of the request; null when it has closed.
    private FileSource? Source()
    {
        if (app.EngineWithId(request.EngineId) is { IsStopped: false } engine) return new FileSource(engine, engine.Thumbnails, null);
        if (app.Links.FileLink(request.EngineId) is { FileNode: not null, FileThumbnails: { } thumbnails } link && !app.Engine.IsStopped)
        {
            return new FileSource(app.Engine, thumbnails, link);
        }
        return null;
    }

    private int IndexOf(ulong handle)
    {
        for (int i = 0; i < Siblings.Count; i++)
        {
            if (Siblings[i] == handle) return i;
        }
        return -1;
    }

    private bool Stale(CancellationToken token) => token.IsCancellationRequested || invalidated || closed;

    // MARK: Loading

    /// Goes to the previous (-1) or next (+1) media file of the folder.
    private void Navigate(int direction)
    {
        if (Index is not { } index || invalidated) return;
        int target = index + direction;
        if (target < 0 || target >= Siblings.Count) return;
        allowLargeDownload = false;
        current = Siblings[target];
        StartLoad();
    }

    private void StartLoad()
    {
        loadCancel?.Cancel();
        loadCancel = new CancellationTokenSource();
        UpdateChrome();
        if (!invalidated && !closed) Load(Shown, allowLargeDownload, loadCancel.Token).Forget();
    }

    private async Task Load(ulong handle, bool allowLarge, CancellationToken token)
    {
        ReleaseShown();
        // The picture of the last file must not stay under the name of this one.
        ShowLoading(null);
        if (Source() is not { } source)
        {
            this.item = null;
            shownSource = null;
            UpdateChrome();
            // The stream of the file shown before is not used any more.
            ReleaseStream();
            ShowFailed("The file is not available.");
            return;
        }
        var engine = source.Engine;
        if (usedEngine is null && !Stale(token))
        {
            usedEngine = request.EngineId;
            app.PreviewEngines[usedEngine] = app.PreviewEngines.GetValueOrDefault(usedEngine) + 1;
        }
        var scope = new LoadScope();
        this.scope = scope;
        NodeRef? node;
        NodeItem? item;
        if (source.FileNode is { } fileNode)
        {
            node = scope.Node = fileNode;
            item = source.FileLink?.FileItem ?? await EngineQueue.Run(fileNode.Snapshot);
        }
        else
        {
            // Node reads take the engine lock: not on the UI thread.
            (node, item) = await EngineQueue.Run(() =>
            {
                var found = engine.NodeNow(handle);
                return (found, found?.Snapshot());
            });
            if (node is not null) scope.Node = scope.Own(node);
        }
        if (Stale(token)) return;
        if (node is null || item is null)
        {
            // Not the name and the Download of the file shown before.
            this.item = null;
            shownSource = null;
            UpdateChrome();
            // The stream of the file shown before is not used any more.
            ReleaseStream();
            ShowFailed("The file is not available.");
            return;
        }
        this.item = item;
        shownSource = source;
        UpdateChrome();
        PrefetchNeighbors(handle, source);

        var routes = item.Kind.IsStreamable() ? await StreamRoutes(node, handle, source, scope) : [];
        if (Stale(token)) return;
        // A TypeScript file with a video extension shows as text.
        bool typeScript = await IsTypeScript(item, routes, token);
        if (Stale(token)) return;
        isText = typeScript;
        if (item.Kind.IsStreamable() && !isText)
        {
            await LoadMedia(item, source, routes, token);
            return;
        }
        // No media in this file: the local server can stop.
        ReleaseStream();

        var viewer = PreviewRules.ViewerFor(item, isText);
        bool decodable = viewer == PreviewRules.Viewer.Picture && CanDecode(item.FileExtension);
        bool showsPreview = false;
        if (viewer == PreviewRules.Viewer.Picture && item.HasPreview
            && await source.Thumbnails.Preview(item.Id, source.FileNode, token) is { } previewFile && !Stale(token))
        {
            var preview = await DecodePicture(source.Thumbnails, previewFile, PreviewRules.MaxPicturePixels);
            if (Stale(token)) return;
            if (preview is not null)
            {
                ShowPicture(preview);
                showsPreview = true;
                // For very large originals the 1000 px preview is enough; so it is for the
                // types that Windows cannot decode.
                if (item.Size >= PreviewRules.LargePicture || !decodable) return;
            }
        }
        if (Stale(token)) return;
        if (!showsPreview)
        {
            bool opensElsewhere = viewer == PreviewRules.Viewer.External || (viewer == PreviewRules.Viewer.Picture && !decodable);
            if (PreviewRules.NoAutomaticPreview(item, allowLarge) is { } reason)
            {
                ShowUnavailable(item, reason.Message, reason.CanForce, opensElsewhere);
                return;
            }
            if (opensElsewhere)
            {
                ShowOpenCard(item, viewer == PreviewRules.Viewer.Picture ? "Windows cannot show this kind of picture here."
                                                                         : "There is no preview for this kind of file here.");
                return;
            }
            ShowLoading(null);
        }

        string? target = await Fetch(engine, item, scope, isText, token,
                                     progress => { if (!showsPreview) ShowLoading(progress); },
                                     message => { if (!showsPreview) ShowFailed(message); });
        if (target is null || Stale(token)) return;
        switch (viewer)
        {
            case PreviewRules.Viewer.Picture:
                var picture = await DecodePicture(target, PreviewRules.MaxPicturePixels);
                if (Stale(token)) return;
                if (picture is not null) ShowPicture(picture);
                else if (!showsPreview) ShowOpenCard(item, "Windows cannot show this picture here.");
                break;
            case PreviewRules.Viewer.Pdf:
                await ShowPdf(item, target, token);
                break;
            case PreviewRules.Viewer.Text:
                await ShowText(item, target, token);
                break;
        }
    }

    /// Downloads the shown file to its own preview folder. The account engine downloads: a file
    /// of a folder link goes through its authorized node, as the macOS app does. Null when the
    /// download failed (`failed` gets why) or another file loads.
    private async Task<string?> Fetch(MegaEngine engine, NodeItem item, LoadScope scope, bool asText, CancellationToken token,
                                      Action<double> progress, Action<string> failed)
    {
        if (scope.Node is not { } node) return null;
        var download = new PreviewDownload();
        this.download = download;
        UpdateChrome();
        var source = node;
        if (engine != app.Engine && await engine.AuthorizedNode(item.Id) is { } authorized) source = scope.Own(authorized);
        if (Stale(token) || this.download != download) return null;
        try
        {
            string path = await download.Run(app.Engine, source, item.Name, asText, value =>
            {
                if (this.download == download && !Stale(token)) progress(value);
            });
            if (Stale(token) || this.download != download) return null;
            // As a browser marks its downloads: the app that opens the file checks it.
            localFileMarked = LocalFileSafety.MarkOfTheWeb(path);
            localFile = path;
            UpdateChrome();
            return path;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error)
        {
            if (this.download == download)
            {
                download.Release();
                this.download = null;
                UpdateChrome();
            }
            if (!Stale(token)) failed(error.Message);
            return null;
        }
    }

    /// Loads the previews of the previous and next media files, so that moving is instant.
    private void PrefetchNeighbors(ulong handle, FileSource source)
    {
        int index = IndexOf(handle);
        if (index < 0 || source.FileLink is not null) return;
        foreach (int neighbor in (int[])[index + 1, index - 1])
        {
            if (neighbor >= 0 && neighbor < Siblings.Count) source.Thumbnails.Preview(Siblings[neighbor]).Forget();
        }
    }

    /// The viewers let the last file go: its picture, player, PDF, text, download and nodes.
    private void ReleaseShown()
    {
        StopPlayer();
        HideSeek();
        playingElsewhere = false;
        SetPicture(null);
        PdfViewer.Close();
        TextViewer.Text = "";
        TextNote.IsOpen = false;
        CoverImage.Source = null;
        PlayerElement.PosterSource = null;
        Note.IsOpen = false;
        // After the PDF view: it holds the file open.
        download?.Release();
        download = null;
        localFile = null;
        scope?.Dispose();
        scope = null;
    }

    /// Stops everything that the window uses: the load, the player, the download, the stream.
    private void Stop()
    {
        loadCancel?.Cancel();
        ReleaseShown();
        ReleaseStream();
        if (usedEngine is { } id)
        {
            usedEngine = null;
            int count = app.PreviewEngines.GetValueOrDefault(id, 1) - 1;
            if (count > 0) app.PreviewEngines[id] = count;
            else app.PreviewEngines.Remove(id);
        }
    }

    private void Invalidate()
    {
        if (invalidated || closed) return;
        invalidated = true;
        Stop();
        item = null;
        // The closed session (its engine, its nodes) is not kept by this window.
        shownSource = null;
        ShowFailed("This session has closed. Open the file again to preview it.");
    }

    // MARK: Phases

    private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void SetPhase(Phase value)
    {
        phase = value;
        LoadingPanel.Visibility = VisibleIf(value == Phase.Loading);
        LoadingRing.IsActive = value == Phase.Loading && LoadingRing.Visibility == Visibility.Visible;
        PictureScroller.Visibility = VisibleIf(value == Phase.Picture);
        MediaHost.Visibility = VisibleIf(value == Phase.Media);
        PdfViewer.Visibility = VisibleIf(value == Phase.Pdf);
        TextHost.Visibility = VisibleIf(value == Phase.Text);
        Card.Visibility = VisibleIf(value == Phase.Card);
        FailedPanel.Visibility = VisibleIf(value == Phase.Failed);
        if (value is Phase.Loading or Phase.Card or Phase.Failed && isActive) StageHost.Focus(FocusState.Programmatic);
        UpdateChrome();
    }

    private void ShowLoading(double? progress)
    {
        LoadingRing.Visibility = VisibleIf(progress is null);
        LoadingBar.Visibility = VisibleIf(progress is not null);
        LoadingText.Visibility = VisibleIf(progress is not null);
        if (progress is { } value)
        {
            LoadingBar.Value = value;
            LoadingText.Text = Decrypting(value);
        }
        if (phase != Phase.Loading) SetPhase(Phase.Loading);
    }

    private static string Decrypting(double progress) => "Decrypting… " + progress.ToString("P0", CultureInfo.CurrentCulture);

    private void ShowFailed(string message)
    {
        FailedMessage.Text = message;
        SetPhase(Phase.Failed);
    }

    private void ShowNote(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        Note.Message = message;
        Note.Severity = severity;
        Note.IsOpen = true;
    }

    /// The title, the position in the folder, and the buttons that apply now.
    private void UpdateChrome()
    {
        string title = item?.Name ?? "Preview";
        Title = title;
        WindowTitleBar.Title = title;
        int? index = Index;
        bool navigable = index is not null && Siblings.Count > 1 && !invalidated;
        WindowTitleBar.Subtitle = navigable ? $"{index + 1} of {Siblings.Count}" : "";
        PreviousButton.Visibility = VisibleIf(navigable && index > 0);
        NextButton.Visibility = VisibleIf(navigable && index < Siblings.Count - 1);
        string keys = IsMedia ? "Ctrl+" : "";
        ToolTipService.SetToolTip(PreviousButton, $"Previous ({keys}Left)");
        ToolTipService.SetToolTip(NextButton, $"Next ({keys}Right)");
        DownloadButton.Visibility = VisibleIf(CanDownload);
        // A picture that shows only its preview opens too: it is decrypted first.
        bool canOpen = item is not null && !PreviewRules.IsRunnable(item.FileExtension)
                       && (localFile is not null ? phase is Phase.Picture or Phase.Pdf or Phase.Text
                                                 : phase == Phase.Picture && download is null);
        OpenButton.Visibility = VisibleIf(canOpen);
        if (canOpen && item is not null)
        {
            string ext = localFile is { } file ? Path.GetExtension(file).TrimStart('.').ToLowerInvariant() : item.FileExtension;
            string label = DefaultApps.Name(ext) is { } name ? $"Open in {name}" : "Open in the default app";
            ToolTipService.SetToolTip(OpenButton, label);
            AutomationProperties.SetName(OpenButton, label);
        }
    }

    // MARK: Cards

    private static string Details(NodeItem item)
        => string.Join(" · ", new[] { item.KindTitle, item.Duration > 0 ? Format.Playtime(item.Duration) : null, Format.Bytes(item.Size) }
                                    .OfType<string>());

    private static string GlyphFor(FileKind kind) => kind switch
    {
        FileKind.Image => "",
        FileKind.Video => "",
        FileKind.Audio => "",
        FileKind.Pdf => "",
        FileKind.Archive => "",
        FileKind.Code => "",
        FileKind.Document or FileKind.Text => Glyphs.Document,
        FileKind.Spreadsheet => "",
        FileKind.Presentation => "",
        _ => "",
    };

    /// A file that does not show here: what it is, why, and what you can do.
    private void ShowCard(NodeItem item, string message, IReadOnlyList<CardAction> actions)
    {
        CardGlyph.Glyph = GlyphFor(item.Kind);
        CardName.Text = item.Name;
        CardDetails.Text = Details(item);
        CardMessage.Text = message;
        CardProgress.Visibility = Visibility.Collapsed;
        cardActions = [.. actions.Take(3)];
        Button[] buttons = [CardButton0, CardButton1, CardButton2];
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            if (i < cardActions.Length)
            {
                button.Content = cardActions[i].Title;
                button.Style = (Style)Application.Current.Resources[cardActions[i].Primary ? "AccentButtonStyle" : "DefaultButtonStyle"];
                button.IsEnabled = true;
                button.Visibility = Visibility.Visible;
            }
            else
            {
                button.Visibility = Visibility.Collapsed;
            }
        }
        SetPhase(Phase.Card);
    }

    private void OnCardButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out int index) && index < cardActions.Length)
        {
            cardActions[index].Run();
        }
    }

    private void SetCardBusy(bool busy)
    {
        CardProgress.Visibility = VisibleIf(busy);
        CardProgress.Value = 0;
        foreach (var button in (Button[])[CardButton0, CardButton1, CardButton2]) button.IsEnabled = !busy;
    }

    /// No automatic download. `canForce` offers "Preview anyway", or opening in the app.
    private void ShowUnavailable(NodeItem item, string message, bool canForce, bool opensElsewhere)
    {
        if (canForce && opensElsewhere)
        {
            ShowOpenCard(item, "This file is large. Opening it downloads and decrypts all of it first.", explained: true);
            return;
        }
        var actions = new List<CardAction>();
        if (CanDownload) actions.Add(new("Download", DownloadShown, Primary: true));
        if (canForce)
        {
            actions.Add(new("Preview anyway", () =>
            {
                allowLargeDownload = true;
                StartLoad();
            }));
        }
        ShowCard(item, message, actions);
    }

    /// A file that its app opens: from a decrypted copy in the preview folder.
    private void ShowOpenCard(NodeItem item, string reason, bool explained = false)
    {
        string ext = item.FileExtension;
        bool runnable = PreviewRules.IsRunnable(ext);
        string? name = DefaultApps.Name(ext);
        var actions = new List<CardAction>();
        if (!runnable)
        {
            actions.Add(new(name is null ? "Open with…" : $"Open in {Shortened(name)}", () => OpenElsewhere(choose: name is null).Forget(), Primary: true));
            if (name is not null) actions.Add(new("Open with…", () => OpenElsewhere(choose: true).Forget()));
        }
        if (CanDownload) actions.Add(new("Download", DownloadShown, Primary: runnable));
        string message = explained || runnable ? reason + (runnable ? " Download it to open it." : "")
            : reason + " MegaGlass decrypts a temporary copy and opens it in its app.";
        ShowCard(item, message, actions);
    }

    private static string Shortened(string name) => name.Length <= 24 ? name : name[..22].TrimEnd() + "…";

    // MARK: Actions

    private void DownloadShown()
    {
        if (item is not { } shown || invalidated || Source() is not { } source) return;
        if (source.FileNode is { } node) app.Download(node).Forget();
        else app.Download([shown.Id], source.Engine).Forget();
    }

    /// Opens the shown file in its app (`choose`: the app that you choose). The file is
    /// decrypted first when it is not yet.
    private async Task OpenElsewhere(bool choose)
    {
        if (item is not { } shown || invalidated || closed || PreviewRules.IsRunnable(shown.FileExtension)) return;
        if (localFile is null)
        {
            // Already downloading.
            if (download is not null || shownSource is not { } source || scope is not { } owner || loadCancel is null) return;
            var token = loadCancel.Token;
            bool inCard = phase == Phase.Card;
            if (inCard) SetCardBusy(true);
            string? path = await Fetch(source.Engine, shown, owner, isText, token,
                                       progress =>
                                       {
                                           if (phase == Phase.Card) CardProgress.Value = progress;
                                           else ShowNote(Decrypting(progress));
                                       },
                                       message => ShowNote(message, InfoBarSeverity.Error));
            if (Stale(token)) return;
            if (inCard && phase == Phase.Card) SetCardBusy(false);
            if (path is null) return;
        }
        if (localFile is not { } file) return;
        string localType = NodeItem.ExtensionOf(file);
        // The name of the copy on this PC decides, not only the name in MEGA.
        if (PreviewRules.IsRunnable(localType))
        {
            ShowNote("Windows can run this kind of file. Download it to open it.", InfoBarSeverity.Warning);
            return;
        }
        if (!localFileMarked)
        {
            // Without the mark, the app that opens the file does not check it (SmartScreen,
            // the Protected View of Office).
            ShowNote("Windows could not mark the temporary copy as a file from the internet, so MegaGlass does not open it in another app. Download the file to open it.",
                     InfoBarSeverity.Warning);
            return;
        }
        string? name = choose ? null : DefaultApps.Name(localType);
        var result = await DefaultApps.OpenFile(file, hwnd, choose);
        // The window can show another file now, or be closed: the note is for this file.
        if (closed || invalidated || localFile != file) return;
        if (result == DefaultApps.OpenResult.Opened)
        {
            ShowNote($"Opened in {name ?? "another app"}. This is a temporary copy: it goes when you move to another file or close this window. Download the file to keep it.");
        }
        else if (result == DefaultApps.OpenResult.NotOpened && !choose)
        {
            ShowNote("No app opened the file. Download it to open it.", InfoBarSeverity.Warning);
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenElsewhere(choose: false).Forget();
    private void OnDownloadClick(object sender, RoutedEventArgs e) => DownloadShown();
    private void OnFullScreenClick(object sender, RoutedEventArgs e) => SetFullScreen(!IsFullScreen);
    private void OnPreviousClick(object sender, RoutedEventArgs e) => Navigate(-1);
    private void OnNextClick(object sender, RoutedEventArgs e) => Navigate(1);

    // MARK: Pictures

    private static HashSet<string>? decodable;

    /// Windows has a decoder (WIC) for the extension: built in, or from the Microsoft Store (HEIF, WebP, RAW).
    private static bool CanDecode(string ext)
    {
        decodable ??= BitmapDecoder.GetDecoderInformationEnumerator()
            .SelectMany(info => info.FileExtensions)
            .Select(e => e.TrimStart('.').ToLowerInvariant())
            .ToHashSet();
        return decodable.Contains(ext);
    }

    /// Decodes a picture with its orientation, in sRGB, with the longest side at most
    /// `maxPixelSize`. An animated GIF plays. Null when Windows cannot decode it.
    private static Task<PictureData?> DecodePicture(string path, uint maxPixelSize)
        => DecodePicture(() => FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read).AsTask(), maxPixelSize);

    /// A picture of the thumbnail cache: with the app lock on, the store opens it in memory.
    private static Task<PictureData?> DecodePicture(ThumbnailStore store, string file, uint maxPixelSize)
        => DecodePicture(() => store.OpenImage(file), maxPixelSize);

    private static async Task<PictureData?> DecodePicture(Func<Task<IRandomAccessStream>> open, uint maxPixelSize)
    {
        try
        {
            using var stream = await open();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint width = decoder.PixelWidth, height = decoder.PixelHeight;
            if (width == 0 || height == 0) return null;
            double scale = Math.Min(1, (double)maxPixelSize / Math.Max(width, height));
            // A very large animated GIF shows its first picture only: an animation is a copy
            // of the whole file in memory, whatever the size of its pictures.
            if (decoder.DecoderInformation.CodecId == BitmapDecoder.GifDecoderId && decoder.FrameCount > 1
                && stream.Size <= PreviewRules.MaxAnimatedBytes)
            {
                // XAML plays the frames; it reads them from memory, not from the file.
                var memory = new InMemoryRandomAccessStream();
                stream.Seek(0);
                await RandomAccessStream.CopyAsync(stream, memory);
                memory.Seek(0);
                var animated = new BitmapImage { DecodePixelType = DecodePixelType.Physical };
                if (scale < 1) animated.DecodePixelWidth = (int)Math.Round(width * scale);
                await animated.SetSourceAsync(memory);
                return new PictureData(animated, (int)Math.Round(width * scale), (int)Math.Round(height * scale));
            }
            var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
            if (scale < 1)
            {
                transform.ScaledWidth = (uint)Math.Max(1, Math.Round(width * scale));
                transform.ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale));
            }
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                                                                    ExifOrientationMode.RespectExifOrientation,
                                                                    ColorManagementMode.ColorManageToSRgb);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            return new PictureData(source, bitmap.PixelWidth, bitmap.PixelHeight);
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Picture: {error.Message}");
            return null;
        }
    }

    private void SetPicture(PictureData? picture)
    {
        var old = Picture.Source;
        Picture.Source = picture?.Source;
        if (!ReferenceEquals(old, picture?.Source)) (old as IDisposable)?.Dispose();
        pictureWidth = picture?.Width ?? 0;
        pictureHeight = picture?.Height ?? 0;
    }

    /// The full picture takes the place of the preview at the same size and zoom.
    private void ShowPicture(PictureData picture)
    {
        bool first = phase != Phase.Picture;
        SetPicture(picture);
        // Narrator reads the name of the file for the picture, not "image".
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Picture, item?.Name ?? "Picture");
        SetPhase(Phase.Picture);
        // The view has no size until its layout, when it was hidden: the reset waits for it.
        if (first) zoomResetPending = true;
        FitPicture(resetZoom: first);
        if (first && isActive) PictureScroller.Focus(FocusState.Programmatic);
    }

    /// At zoom 1 the picture fits the window, as in Photos; it can grow to fit.
    private void FitPicture(bool resetZoom)
    {
        double width = PictureScroller.ActualWidth, height = PictureScroller.ActualHeight;
        if (width <= 0 || height <= 0 || pictureWidth <= 0 || pictureHeight <= 0) return;
        const double margin = 16;
        double scale = Math.Min(Math.Max(1, width - 2 * margin) / pictureWidth, Math.Max(1, height - 2 * margin) / pictureHeight);
        Picture.Width = Math.Max(1, pictureWidth * scale);
        Picture.Height = Math.Max(1, pictureHeight * scale);
        double rasterization = Content.XamlRoot?.RasterizationScale ?? 1;
        actualSizeZoom = 1 / (scale * rasterization);
        PictureScroller.MinZoomFactor = (float)Math.Clamp(Math.Min(1, actualSizeZoom), 0.1, 1);
        PictureScroller.MaxZoomFactor = (float)Math.Max(8, actualSizeZoom * 4);
        if (resetZoom || zoomResetPending) PictureScroller.ChangeView(0, 0, 1, disableAnimation: true);
        zoomResetPending = false;
    }

    private void OnPictureViewportChanged(object sender, SizeChangedEventArgs e) => FitPicture(resetZoom: false);

    /// A double-click shows the picture at 100 % at that point, and fits it again.
    private void OnPictureDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (Math.Abs(PictureScroller.ZoomFactor - 1) > 0.01)
        {
            PictureScroller.ChangeView(0, 0, 1);
            return;
        }
        double target = Math.Abs(actualSizeZoom - 1) < 0.05 ? 2 : actualSizeZoom;
        target = Math.Clamp(target, PictureScroller.MinZoomFactor, PictureScroller.MaxZoomFactor);
        var point = e.GetPosition(Picture);
        PictureScroller.ChangeView(Math.Max(0, point.X * target - PictureScroller.ViewportWidth / 2),
                                   Math.Max(0, point.Y * target - PictureScroller.ViewportHeight / 2), (float)target);
    }

    private void ZoomPicture(double factor)
    {
        float zoom = PictureScroller.ZoomFactor;
        float target = factor == 1 ? 1 : (float)Math.Clamp(zoom * factor, PictureScroller.MinZoomFactor, PictureScroller.MaxZoomFactor);
        PictureScroller.ChangeView(PictureScroller.HorizontalOffset / zoom * target, PictureScroller.VerticalOffset / zoom * target, target);
    }

    // MARK: PDF and text

    private async Task ShowPdf(NodeItem item, string path, CancellationToken token)
    {
        try
        {
            await PdfViewer.Open(path, token);
            if (Stale(token))
            {
                PdfViewer.Close();
                return;
            }
            SetPhase(Phase.Pdf);
            if (isActive) PdfViewer.FocusView();
        }
        catch (Exception error)
        {
            PdfViewer.Close();
            if (Stale(token)) return;
            ShowOpenCard(item, PdfView.IsPasswordError(error) ? "This PDF is protected with a password."
                                                              : "Windows cannot show this PDF here.");
        }
    }

    private async Task ShowText(NodeItem item, string path, CancellationToken token)
    {
        (string Text, long Shown, long Total) text;
        try
        {
            text = await Task.Run(() => TextPreview.Read(path, item.FileExtension), token);
        }
        catch (Exception error)
        {
            if (!Stale(token)) ShowFailed(error.Message);
            return;
        }
        if (Stale(token)) return;
        bool monospaced = PreviewRules.IsMonospaced(item, isText);
        TextViewer.FontFamily = monospaced ? monospacedFont : textFont;
        TextViewer.TextWrapping = monospaced ? TextWrapping.NoWrap : TextWrapping.Wrap;
        TextViewer.Text = text.Text;
        TextNote.Message = $"This shows the first {Format.Bytes(text.Shown)} of {Format.Bytes(text.Total)}."
            + (PreviewRules.IsRunnable(item.FileExtension) ? "" : " Open the file in its app to see all of it.");
        TextNote.IsOpen = text.Shown < text.Total;
        SetPhase(Phase.Text);
        if (isActive) TextViewer.Focus(FocusState.Programmatic);
    }

    // MARK: Keys and window

    private static bool IsDown(VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool control = IsDown(VirtualKey.Control), alt = IsDown(VirtualKey.Menu);
        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (IsFullScreen) SetFullScreen(false);
                else Close();
                break;
            case VirtualKey.F11:
                SetFullScreen(!IsFullScreen);
                break;
            case VirtualKey.S when control:
                DownloadShown();
                break;
            case VirtualKey.Left or VirtualKey.Right:
                int direction = e.Key == VirtualKey.Left ? -1 : 1;
                if (IsMedia && !control && !alt) Skip(direction * MediaSkip.Seconds);
                else if (Index is not null && Siblings.Count > 1) Navigate(direction);
                // Without other files, the viewer scrolls or moves the caret.
                else return;
                break;
            case VirtualKey.J or VirtualKey.L when IsMedia && !control && !alt:
                Skip((e.Key == VirtualKey.J ? -1 : 1) * MediaSkip.Seconds);
                break;
            case VirtualKey.Space when IsMedia && !FocusIsOtherButton():
                TogglePlayback();
                break;
            case VirtualKey.M when IsMedia && !control && !alt && !FocusKeepsKeys(arrows: false):
                if (player is null) return;
                player.IsMuted = !player.IsMuted;
                break;
            case VirtualKey.Up or VirtualKey.Down when IsMedia && !control && !alt && !FocusKeepsKeys(arrows: true):
                if (player is null) return;
                player.Volume = Math.Clamp(player.Volume + (e.Key == VirtualKey.Up ? 0.1 : -0.1), 0.0, 1.0);
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when control && phase is Phase.Picture or Phase.Pdf:
                Zoom(1);
                break;
            case (VirtualKey)0xBB or VirtualKey.Add when control && phase is Phase.Picture or Phase.Pdf:
                Zoom(1.25);
                break;
            case (VirtualKey)0xBD or VirtualKey.Subtract when control && phase is Phase.Picture or Phase.Pdf:
                Zoom(1 / 1.25);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// The back and forward buttons of the mouse go to the previous or next media file.
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var kind = e.GetCurrentPoint(Root).Properties.PointerUpdateKind;
        if (kind is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)) return;
        e.Handled = true;
        Navigate(kind == PointerUpdateKind.XButton1Pressed ? -1 : 1);
    }

    private void Zoom(double factor)
    {
        if (phase == Phase.Pdf) PdfViewer.Zoom(factor);
        else ZoomPicture(factor);
    }

    /// Space presses a focused button of the window; it plays and pauses everywhere else.
    private bool FocusIsOtherButton()
    {
        if (Content.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not ButtonBase button) return false;
        for (DependencyObject? parent = button; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (ReferenceEquals(parent, PlayerElement)) return false;
        }
        return true;
    }

    /// A text field keeps its keys; a slider (seek or volume) keeps its arrow keys.
    private bool FocusKeepsKeys(bool arrows)
    {
        if (Content.XamlRoot is not { } root) return false;
        var focused = FocusManager.GetFocusedElement(root);
        return focused is TextBox or PasswordBox || (arrows && focused is RangeBase);
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    /// The full-window button of the player makes the whole window full screen, as F11 does.
    private void OnPlayerFullWindowChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!PlayerElement.IsFullWindow) return;
        PlayerElement.IsFullWindow = false;
        SetFullScreen(!IsFullScreen);
    }

    private void SetFullScreen(bool full)
    {
        if (full == IsFullScreen) return;
        if (full) AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        else if (overlapped is not null) AppWindow.SetPresenter(overlapped);
        else AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        WindowTitleBar.Visibility = VisibleIf(!full);
        FullScreenGlyph.Glyph = full ? "" : "";
        ToolTipService.SetToolTip(FullScreenButton, full ? "Exit full screen (F11)" : "Full screen (F11)");
    }

    private void BringToFront()
    {
        if (overlapped is { State: OverlappedPresenterState.Minimized }) overlapped.Restore();
        Activate();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        isActive = args.WindowActivationState != WindowActivationState.Deactivated;
        // A confirmation that is still there shows again when the window comes back.
        ShowToast();
        if (isActive && !focusedOnce)
        {
            focusedOnce = true;
            StageHost.Focus(FocusState.Programmatic);
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (closed) return;
        closed = true;
        Stop();
        engineCheck.Stop();
        app.PropertyChanged -= OnAppChanged;
        app.Session.PropertyChanged -= OnSessionChanged;
        app.Links.Sessions.CollectionChanged -= OnLinksChanged;
        UnwatchLinks();
        CloseMedia();
        windows.Remove(this);
    }

    /// The confirmations of the app show here while this window is in front.
    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppModel.Toast)) ShowToast();
    }

    private void ShowToast()
    {
        if (app.Toast is { } toast && isActive)
        {
            ToastGlyph.Glyph = toast.Glyph;
            ToastText.Text = toast.Text;
            ToastHost.Opacity = 1;
        }
        else
        {
            ToastHost.Opacity = 0;
        }
    }

    // MARK: Session

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Another login or a logout: the account's nodes are not valid any more.
        if (e.PropertyName == nameof(SessionModel.Generation) && request.EngineId == app.Engine.Id) Invalidate();
    }

    private void OnLinksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WatchLinks();
        CheckEngine();
    }

    private void WatchLinks()
    {
        UnwatchLinks();
        foreach (var session in app.Links.Sessions)
        {
            session.PropertyChanged += OnLinkChanged;
            watchedLinks.Add(session);
        }
    }

    private void UnwatchLinks()
    {
        foreach (var session in watchedLinks) session.PropertyChanged -= OnLinkChanged;
        watchedLinks.Clear();
    }

    private void OnLinkChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LinkSession.Engine)) CheckEngine();
    }

    /// The link of this file closed, or its engine stopped.
    private void CheckEngine()
    {
        if (invalidated || closed) return;
        if (Source() is null) Invalidate();
    }

    private int Scale(int value) => (int)Math.Round(value * GetDpiForWindow(hwnd) / 96.0);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    /// The nodes of one load. They go when another file loads or the window closes.
    private sealed class LoadScope : IDisposable
    {
        private readonly List<NodeRef> nodes = [];
        private bool disposed;

        /// The shown node, as its engine knows it.
        public NodeRef? Node { get; set; }

        public NodeRef Own(NodeRef node)
        {
            if (disposed) node.Dispose();
            else nodes.Add(node);
            return node;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (var node in nodes) node.Dispose();
            nodes.Clear();
        }
    }
}
