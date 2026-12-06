// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;

namespace MegaGlass.Features.Preview;

/// Video and audio: the routes of a stream, the player, and what it does when a stream fails.
public sealed partial class PreviewWindow
{
    /// One way to stream a file: an engine, and the node as that engine knows it.
    private sealed class StreamRoute(MegaEngine engine, NodeRef node, string name, bool keyInAddress)
    {
        public MegaEngine Engine { get; } = engine;
        public NodeRef Node { get; } = node;
        /// "your account" or "the link".
        public string Name { get; } = name;
        /// The address holds the key of the file: a file of a folder link that streams through
        /// the account, or the file of a file link.
        public bool KeyInAddress { get; } = keyInAddress;

        /// The same route: the same engine.
        public bool Is(StreamRoute? other) => other is not null && ReferenceEquals(Engine, other.Engine);
    }

    private enum PlaybackStatus { Unknown, Ready, Failed }

    /// One stream in the player. A new route or a new file is a new playback.
    private sealed class Playback(Uri url, StreamRoute route, MediaSource source)
    {
        private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Uri Url { get; } = url;
        public StreamRoute Route { get; } = route;
        public MediaSource Source { get; } = source;
        public PlaybackStatus Status { get; private set; }
        /// Why it failed, for people.
        public string? Failure { get; private set; }
        /// Where the player was when it failed while it played.
        public TimeSpan? FailedAt { get; private set; }
        /// Ready or failed.
        public Task Settled => settled.Task;
        public Task Failed => failed.Task;

        public void Ready()
        {
            if (Status != PlaybackStatus.Unknown) return;
            Status = PlaybackStatus.Ready;
            settled.TrySetResult();
        }

        public void Fail(string message, TimeSpan? at = null)
        {
            if (Status == PlaybackStatus.Failed) return;
            Status = PlaybackStatus.Failed;
            Failure = message;
            FailedAt = at;
            settled.TrySetResult();
            failed.TrySetResult();
        }
    }

    /// Seconds until the transfer limit of an engine allows downloads again; 0 when it is not
    /// used up. Blocking. The engine does not tell this yet (see the port notes): until then
    /// the message names the routes that gave no data.
    internal static Func<MegaEngine, long> OverquotaDelayNow { get; set; } = static e => e.BandwidthOverquotaDelayNow;

    /// Media Foundation errors of a type, format or codec that it does not support.
    private static readonly HashSet<uint> FormatErrors = [0xC00D36B4, 0xC00D36B7, 0xC00D36BE, 0xC00D36C4, 0xC00D5212, 0xC00D3E8C];

    private MediaPlayer? player;
    private Playback? playback;
    /// The engines whose local server this window uses: it counts for each in AppModel.StreamingEngines.
    private readonly HashSet<MegaEngine> streamedEngines = [];
    private bool playingElsewhere;
    /// Playing, or waiting to play (not paused).
    private volatile bool wantsToPlay;
    private SeekState? seek;
    private DispatcherQueueTimer seekHide = null!;

    private void InitializeMedia()
    {
        seekHide = DispatcherQueue.CreateTimer();
        seekHide.Interval = TimeSpan.FromSeconds(1.6);
        seekHide.IsRepeating = false;
        seekHide.Tick += (_, _) => HideSeek();
    }

    private async Task LoadMedia(NodeItem item, FileSource source, List<StreamRoute> routes, CancellationToken token)
    {
        LoadCover(item, source, token).Forget();
        if (PreviewRules.UnplayableMedia.Contains(item.FileExtension))
        {
            // The other player does not tell when the stream fails: check the stream here first.
            var external = await ExternalStream(routes, token);
            if (Stale(token)) return;
            ShowCannotPlay(external.Stream is not { } stream ? external.Reason
                               : $"Windows cannot play {item.FileExtension.ToUpperInvariant()} files." + KeyNote(stream.Route),
                           external.Stream?.Url);
            return;
        }
        if (routes.Count == 0 || await Address(routes[0], token) is not { } url)
        {
            if (Stale(token)) return;
            // Nothing plays: this window does not keep the server.
            ReleaseStream();
            ShowFailed("The local stream did not start.");
            return;
        }
        // The window went on to another file while the server made the address.
        if (Stale(token)) return;
        await Play(url, routes[0], routes, TimeSpan.Zero, token);
    }

    /// The routes in order. A file of a folder link goes first through the account when you
    /// are logged in (its transfer limit), then through the link session (the network's limit).
    /// A file link has one route: the account engine streams its node.
    private async Task<List<StreamRoute>> StreamRoutes(NodeRef node, ulong handle, FileSource source, LoadScope scope)
    {
        var engine = source.Engine;
        if (source.FileLink is not null) return [new StreamRoute(engine, node, "the link", keyInAddress: true)];
        var routes = new List<StreamRoute>();
        if (engine != app.Engine && app.Session.IsSignedIn && await engine.AuthorizedNode(handle) is { } authorized)
        {
            routes.Add(new StreamRoute(app.Engine, scope.Own(authorized), "your account", keyInAddress: true));
        }
        routes.Add(new StreamRoute(engine, node, engine == app.Engine ? "your account" : "the link", keyInAddress: false));
        return routes;
    }

    /// The address of a route on its engine's local server. The server starts only when a route needs it.
    private async Task<Uri?> Address(StreamRoute route, CancellationToken token)
    {
        // A closed window released the server: a late step of its load must not start it again.
        if (Stale(token)) return null;
        if (streamedEngines.Add(route.Engine))
        {
            app.StreamingEngines[route.Engine] = app.StreamingEngines.GetValueOrDefault(route.Engine) + 1;
        }
        return await StreamServer.Link(route.Engine, route.Node);
    }

    /// The local server of an engine runs only while a window plays media from it: it serves
    /// decrypted data. This window lets go of the servers that it used (of the account, of a
    /// link, or both); each one stops when no other window uses it.
    private void ReleaseStream()
    {
        if (streamedEngines.Count == 0) return;
        var unused = new List<MegaEngine>();
        foreach (var engine in streamedEngines)
        {
            int left = app.StreamingEngines.GetValueOrDefault(engine) - 1;
            if (left > 0)
            {
                app.StreamingEngines[engine] = left;
                continue;
            }
            app.StreamingEngines.Remove(engine);
            unused.Add(engine);
        }
        streamedEngines.Clear();
        // No window streams: every server stops, also one that no count knows.
        if (app.StreamingEngines.Count == 0)
        {
            unused = [app.Engine, .. app.Links.Sessions.Select(s => s.Engine).OfType<MegaEngine>(), .. unused];
        }
        if (unused.Count > 0) StreamServer.Stop(unused);
    }

    /// Plays a stream. When the player fails, or does not open the stream in 12 s, the window
    /// checks the routes of the stream: it goes on with one that gives data, or shows why none
    /// does. `start`: where a stream that changes route goes on.
    private async Task Play(Uri url, StreamRoute route, IReadOnlyList<StreamRoute> routes, TimeSpan start, CancellationToken token)
    {
        if (Stale(token)) return;
        var playback = new Playback(url, route, MediaSource.CreateFromUri(url));
        this.playback = playback;
        MediaRing.IsActive = true;
        AudioCover.Visibility = VisibleIf(item?.Kind == FileKind.Audio);
        SetPhase(Phase.Media);
        if (isActive) StageHost.Focus(FocusState.Programmatic);
        Open(playback, start, token).Forget();
        PlayWhenLoadingKeepsUp(playback, token).Forget();
        // A stream that gives data while the player still opens it gets more time, but not
        // without end: a player that never answers must not leave the ring turning.
        int patience = 0;
        while (!Stale(token) && this.playback == playback)
        {
            if (playback.Status == PlaybackStatus.Unknown)
            {
                await Task.WhenAny(playback.Settled, Task.Delay(TimeSpan.FromSeconds(patience > 0 ? 60 : 12), token));
            }
            // Also later: the transfer limit can end in the middle of a video.
            if (playback.Status == PlaybackStatus.Ready) await Task.WhenAny(playback.Failed, Task.Delay(Timeout.InfiniteTimeSpan, token));
            if (Stale(token) || this.playback != playback) return;
            var check = await WorkingRoute(routes, token);
            if (Stale(token) || this.playback != playback) return;
            if (check.Route is { } working && !working.Is(route) && await Address(working, token) is { } other)
            {
                if (Stale(token) || this.playback != playback) return;
                // A stream that failed while it played goes on at the time of the failure, not at 0:00.
                var position = playback.FailedAt is { } at && at > TimeSpan.Zero ? at : start;
                StopPlayer();
                await Play(other, working, [.. routes.Where(r => !r.Is(route))], position, token);
                return;
            }
            if (check.Route is not null && playback.Status == PlaybackStatus.Unknown && patience < 2)
            {
                // The stream gives data and the player still opens it: a slow start.
                patience++;
                continue;
            }
            // With data but no picture, Windows cannot play the file; another player can.
            // Probe again only when the other player prefers a route that this check did not reach.
            (StreamRoute Route, Uri Url)? stream = null;
            if (check.Route is { } giving)
            {
                stream = (route, url);
                if (!giving.Is(route) || !giving.Is(ExternalOrder(routes)[0])) stream = (await ExternalStream(routes, token)).Stream ?? stream;
            }
            if (Stale(token) || this.playback != playback) return;
            string failure = playback.Failure
                ?? (playback.Status == PlaybackStatus.Unknown ? "The player did not open the stream in time." : FormatFailure(0, null, null));
            StopPlayer();
            ShowCannotPlay(check.Route is null ? check.Reason : failure + KeyNote(stream?.Route), stream?.Url);
            return;
        }
    }

    /// Opens the stream (Media Foundation reads its format), checks that Windows has decoders
    /// for its tracks, then gives it to the player.
    private async Task Open(Playback playback, TimeSpan start, CancellationToken token)
    {
        try
        {
            await playback.Source.OpenAsync().AsTask(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            if (this.playback == playback) playback.Fail(FormatFailure(error.HResult, null, null));
            return;
        }
        if (Stale(token) || this.playback != playback) return;
        try
        {
            var media = start > TimeSpan.Zero ? new MediaPlaybackItem(playback.Source, start) : new MediaPlaybackItem(playback.Source);
            Describe(media);
            if (UnsupportedTracks(media) is { } problem)
            {
                playback.Fail(problem);
                return;
            }
            NoteSilentVideo(media);
            // Tracks can also arrive when the player loads the stream.
            void Recheck()
            {
                if (this.playback == playback && playback.Status == PlaybackStatus.Ready && UnsupportedTracks(media) is { } late)
                {
                    playback.Fail(late);
                }
            }
            media.VideoTracksChanged += (_, _) => MainThread.Post(Recheck);
            media.AudioTracksChanged += (_, _) => MainThread.Post(Recheck);
            var player = EnsurePlayer();
            wantsToPlay = true;
            player.Source = media;
            player.Play();
            MediaRing.IsActive = false;
            playback.Ready();
        }
        catch (Exception error)
        {
            // The stream opened, but the player did not take it: the wait in Play must end.
            if (this.playback == playback) playback.Fail(FormatFailure(error.HResult, null, null));
        }
    }

    /// The name in the media overlay of Windows (the volume keys, the taskbar).
    private void Describe(MediaPlaybackItem media)
    {
        if (item is not { } shown) return;
        var display = media.GetDisplayProperties();
        if (shown.Kind == FileKind.Audio)
        {
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = shown.Name;
        }
        else
        {
            display.Type = MediaPlaybackType.Video;
            display.VideoProperties.Title = shown.Name;
        }
        media.ApplyDisplayProperties(display);
    }

    private static bool Unsupported(MediaDecoderStatus status)
        => status is MediaDecoderStatus.UnsupportedSubtype or MediaDecoderStatus.UnsupportedEncoderProperties;

    /// A video whose picture, or an audio file whose sound, has no decoder in Windows (HEVC
    /// without its extension, for example). Media Foundation opens these and plays nothing.
    private static string? UnsupportedTracks(MediaPlaybackItem media)
    {
        var video = media.VideoTracks;
        if (video.Count > 0 && video.All(t => Unsupported(t.SupportInfo.DecoderStatus)))
        {
            return $"Windows cannot play this video: it has no decoder for its {Codec(video[0].GetEncodingProperties().Subtype)}video. "
                + "A codec from the Microsoft Store, or another player, can play it.";
        }
        var audio = media.AudioTracks;
        if (video.Count == 0 && audio.Count > 0 && audio.All(t => Unsupported(t.SupportInfo.DecoderStatus)))
        {
            return $"Windows cannot play this file: it has no decoder for its {Codec(audio[0].GetEncodingProperties().Subtype)}sound. "
                + "Another player can play it.";
        }
        return null;
    }

    /// A video that plays without its sound says so.
    private void NoteSilentVideo(MediaPlaybackItem media)
    {
        var audio = media.AudioTracks;
        if (media.VideoTracks.Count > 0 && audio.Count > 0 && audio.All(t => Unsupported(t.SupportInfo.DecoderStatus)))
        {
            ShowNote($"Windows has no decoder for the {Codec(audio[0].GetEncodingProperties().Subtype)}sound of this video: "
                     + "it plays without sound. Another player can play the sound.", InfoBarSeverity.Warning);
        }
    }

    /// The name of a codec, with a space after it; empty when it has no known name.
    private static string Codec(string? subtype) => subtype?.ToUpperInvariant() switch
    {
        "HEVC" or "H265" or "HEV1" or "HVC1" => "HEVC (H.265) ",
        "H264" or "AVC1" => "H.264 ",
        "VP90" or "VP9" => "VP9 ",
        "VP80" or "VP8" => "VP8 ",
        "AV01" or "AV1" => "AV1 ",
        "MPEG2" or "MPG2" or "MP2V" => "MPEG-2 ",
        "WVC1" => "VC-1 ",
        "AC3" => "Dolby Digital (AC-3) ",
        "EAC3" => "Dolby Digital Plus ",
        "DTS" => "DTS ",
        "OPUS" => "Opus ",
        "VORBIS" => "Vorbis ",
        "FLAC" => "FLAC ",
        null or "" => "",
        { } other when other.StartsWith('{') => "",
        { } other => other + " ",
    };

    private string FormatFailure(int hresult, MediaPlayerError? error, string? message)
    {
        if (error is MediaPlayerError.DecodingError or MediaPlayerError.SourceNotSupported || FormatErrors.Contains(unchecked((uint)hresult)))
        {
            return item?.Kind == FileKind.Audio ? "Windows cannot play this file: its format or codec is not supported."
                                                : "Windows cannot play this video: its format or codec is not supported.";
        }
        string? reason = !string.IsNullOrWhiteSpace(message) ? message.Trim()
            : hresult != 0 ? $"error 0x{unchecked((uint)hresult):X8}." : null;
        return "The player stopped: " + (reason ?? "no reason given.");
    }

    /// Media Foundation waits for a reserve when it estimates a slow network, also after a
    /// jump. When the loaded part grows faster than the video plays, this wait is not
    /// necessary: the video plays at once, as after pause and play. On a network that is too
    /// slow for the video, the player waits as before.
    private async Task PlayWhenLoadingKeepsUp(Playback playback, CancellationToken token)
    {
        var samples = new List<(DateTime At, double Ahead)>();
        while (!Stale(token) && this.playback == playback)
        {
            try
            {
                await Task.Delay(500, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (this.playback != playback) return;
            // Still opening.
            if (playback.Status != PlaybackStatus.Ready || player is not { } current)
            {
                samples.Clear();
                continue;
            }
            var session = current.PlaybackSession;
            if (session.PlaybackState != MediaPlaybackState.Buffering || !wantsToPlay || LoadedAhead(session) is not { } ahead)
            {
                samples.Clear();
                continue;
            }
            var now = DateTime.UtcNow;
            samples.Add((now, ahead));
            samples.RemoveAll(s => (now - s.At).TotalSeconds > 2.5);
            var first = samples[0];
            double span = (now - first.At).TotalSeconds;
            double rate = session.PlaybackRate > 0 ? session.PlaybackRate : 1;
            // At least 2 s loaded, and in the last 2 s the loaded part grew faster than playback.
            if (span >= 2 && ahead >= 2 && ahead - first.Ahead >= span * rate)
            {
                current.Pause();
                current.Play();
                samples.Clear();
            }
        }
    }

    /// Seconds of media loaded after the current time.
    private static double? LoadedAhead(MediaPlaybackSession session)
    {
        try
        {
            var time = session.Position;
            foreach (var range in session.GetBufferedRanges())
            {
                if (range.Start <= time && time <= range.End) return (range.End - time).TotalSeconds;
            }
            return 0;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// The first route that gives data, or why none does.
    private async Task<(StreamRoute? Route, string Reason)> WorkingRoute(IReadOnlyList<StreamRoute> routes, CancellationToken token)
    {
        var failures = new List<string>();
        foreach (var route in routes)
        {
            // A route over its transfer limit still gives the bytes that the engine has on disk,
            // and the probe asks for the first byte: the probe cannot tell.
            var engine = route.Engine;
            if (await EngineQueue.Run<long>(() => OverquotaDelayNow(engine)) > 0)
            {
                failures.Add($"{route.Name}: transfer limit used up");
                continue;
            }
            if (await Address(route, token) is not { } url)
            {
                failures.Add($"{route.Name}: no local server");
                continue;
            }
            if (await StreamProbe.Probe(url, token) is not { } failure) return (route, "");
            failures.Add($"{route.Name}: {failure}");
        }
        var engines = routes.Select(r => r.Engine).ToList();
        long wait = await EngineQueue.Run(() => engines.Select(e => OverquotaDelayNow(e)).Where(d => d > 0).DefaultIfEmpty(0).Min());
        if (wait > 0)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(wait / 60.0));
            return (null, $"The MEGA transfer limit is used up. Playback works again in about {minutes} min."
                          + (app.Session.IsSignedIn ? "" : " Log in to use the limit of your account."));
        }
        return (null, "The stream gives no data (" + string.Join("; ", failures) + ").");
    }

    /// The routes for another player app. That app keeps the address in its history, and only
    /// the link's own route has no file key in its address: it goes first, unless the account is
    /// paid. The link route uses the network's free limit, and the other player cannot change routes.
    private IReadOnlyList<StreamRoute> ExternalOrder(IReadOnlyList<StreamRoute> routes)
        => app.Session.Account?.IsPaid == true ? routes : [.. Enumerable.Reverse(routes)];

    /// A stream for another player app, or why none works.
    private async Task<((StreamRoute Route, Uri Url)? Stream, string Reason)> ExternalStream(IReadOnlyList<StreamRoute> routes, CancellationToken token)
    {
        var check = await WorkingRoute(ExternalOrder(routes), token);
        if (check.Route is not { } route || await Address(route, token) is not { } url)
        {
            return (null, check.Route is null ? check.Reason : "The local stream did not start.");
        }
        return ((route, url), "");
    }

    /// A stream whose address holds the file key: the other player keeps it.
    private static string KeyNote(StreamRoute? route)
        => route is { KeyInAddress: true } ? " The player keeps the stream address, with the key of this file, in its history." : "";

    /// .ts and .mts are also TypeScript. A video starts with the MPEG-TS sync byte 0x47, or
    /// has it after a 4-byte time code (AVCHD).
    private async Task<bool> IsTypeScript(NodeItem item, IReadOnlyList<StreamRoute> routes, CancellationToken token)
    {
        if (item.FileExtension is not ("ts" or "mts") || routes.Count == 0 || await Address(routes[0], token) is not { } url) return false;
        if ((await StreamProbe.Read(url, 5, token)).Data is not { } head) return false;
        return head[0] != 0x47 && (head.Length < 5 || head[4] != 0x47);
    }

    /// The cover of an audio file, or the first picture of a video until it plays.
    private async Task LoadCover(NodeItem item, FileSource source, CancellationToken token)
    {
        CoverTitle.Text = item.Name;
        CoverDetails.Text = Details(item);
        string? file = item.HasPreview ? await source.Thumbnails.Preview(item.Id, source.FileNode, token) : null;
        if (file is null && item.HasThumbnail && !Stale(token)) file = await source.Thumbnails.Thumbnail(item.Id, source.FileNode, token);
        if (file is null || Stale(token)) return;
        var picture = await DecodePicture(source.Thumbnails, file, 1024);
        if (picture is null || Stale(token)) return;
        if (item.Kind == FileKind.Audio) CoverImage.Source = picture.Source;
        else PlayerElement.PosterSource = picture.Source;
    }

    // MARK: Player

    private MediaPlayer EnsurePlayer()
    {
        if (player is not null) return player;
        player = new MediaPlayer { AutoPlay = true, AudioCategory = MediaPlayerAudioCategory.Media };
        player.MediaFailed += OnMediaFailed;
        player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        PlayerElement.SetMediaPlayer(player);
        return player;
    }

    /// Stops the stream: the player closes its connection to the local server.
    private void StopPlayer()
    {
        var old = playback;
        playback = null;
        MediaRing.IsActive = false;
        if (player is not null)
        {
            player.Pause();
            player.Source = null;
        }
        try { old?.Source.Dispose(); } catch (Exception) { }
    }

    private void CloseMedia()
    {
        StopPlayer();
        seekHide.Stop();
        if (player is null) return;
        player.MediaFailed -= OnMediaFailed;
        player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        // The element lets the player go first: a player disposed while the element of a closing
        // window still shows it ends the whole process (WinUI fail-fast, 0xC000027B).
        try { PlayerElement.SetMediaPlayer(null); } catch (Exception) { }
        player.Dispose();
        player = null;
    }

    /// A failure while it plays (the transfer limit, a broken file): the window checks the routes.
    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        int hresult = args.ExtendedErrorCode?.HResult ?? 0;
        var error = args.Error;
        string? message = args.ErrorMessage;
        // The playback of now: when the call below runs, the window can show another file, and
        // this failure is not the failure of that one.
        var failed = playback;
        // Where it stopped: a route that takes over goes on from there.
        TimeSpan? at = null;
        try { at = sender.PlaybackSession.Position; }
        catch (Exception) { }
        MainThread.Post(() =>
        {
            if (failed is { Status: PlaybackStatus.Ready } && ReferenceEquals(playback, failed)) failed.Fail(FormatFailure(hresult, error, message), at);
        });
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        var state = sender.PlaybackState;
        if (state == MediaPlaybackState.Playing) wantsToPlay = true;
        else if (state == MediaPlaybackState.Paused) wantsToPlay = false;
    }

    private void TogglePlayback()
    {
        if (player is null || playback is not { Status: PlaybackStatus.Ready }) return;
        var state = player.PlaybackSession.PlaybackState;
        if (state == MediaPlaybackState.Playing || (wantsToPlay && state is MediaPlaybackState.Buffering or MediaPlaybackState.Opening))
        {
            player.Pause();
        }
        else
        {
            player.Play();
        }
    }

    /// A double-click on the video is full screen, as in Media Player; not on its controls.
    private void OnPlayerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, PlayerElement);
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase or RangeBase or CommandBar) return;
        }
        e.Handled = true;
        SetFullScreen(!IsFullScreen);
    }

    // MARK: Skip

    /// Skips in the media and shows the bar for a moment, so you see where you are.
    private void Skip(double seconds)
    {
        if (player is null || playback is not { Status: PlaybackStatus.Ready }) return;
        var session = player.PlaybackSession;
        double rate = session.PlaybackState == MediaPlaybackState.Playing ? session.PlaybackRate : 0;
        // Quick presses add up from the last target: the player can still be on its way there.
        double? from = seek is { } last ? last.Time + (DateTimeOffset.Now - last.At).TotalSeconds * rate : null;
        double now = session.Position.TotalSeconds;
        double duration = session.NaturalDuration.TotalSeconds;
        if (duration <= 0) duration = double.NaN;
        double time = MediaSkip.Target(from ?? now, seconds, duration);
        session.Position = TimeSpan.FromSeconds(time);
        var state = new SeekState(time, seek?.Start ?? from ?? now, duration, DateTimeOffset.Now);
        seek = state;
        SeekGlyph.Glyph = state.Time < state.Start ? "" : "";
        SeekMoved.Text = state.Moved;
        SeekTime.Text = Format.Playtime(state.Time);
        SeekProgress.Visibility = VisibleIf(state.Fraction is not null);
        SeekDuration.Visibility = VisibleIf(state.Fraction is not null);
        SeekProgress.Value = state.Fraction ?? 0;
        SeekDuration.Text = Format.Playtime(state.Duration);
        SeekBar.Opacity = 1;
        seekHide.Stop();
        seekHide.Start();
    }

    private void HideSeek()
    {
        seekHide?.Stop();
        seek = null;
        SeekBar.Opacity = 0;
    }

    // MARK: Another player

    /// The player cannot play the file; another player app can use `stream`.
    private void ShowCannotPlay(string message, Uri? stream)
    {
        if (item is not { } shown) return;
        var actions = new List<CardAction>();
        if (stream is not null)
        {
            string? name = DefaultApps.Name(shown.FileExtension);
            actions.Add(new(name is null ? "Open in another player" : $"Play in {Shortened(name)}",
                            () => PlayElsewhere(stream, choose: false).Forget(), Primary: true));
            actions.Add(new("Choose a player…", () => PlayElsewhere(stream, choose: true).Forget()));
        }
        if (CanDownload) actions.Add(new("Download", DownloadShown, Primary: stream is null));
        // No stream for another player: this window does not keep the local server.
        if (stream is null) ReleaseStream();
        ShowCard(shown, playingElsewhere ? CardMessage.Text : message, actions);
    }

    /// The other player plays the same local stream, so it works only while this window is open.
    private async Task PlayElsewhere(Uri stream, bool choose)
    {
        if (item is not { } shown || invalidated || closed) return;
        string? name = choose ? null : DefaultApps.Name(shown.FileExtension);
        if (!await DefaultApps.OpenStream(stream, shown.FileExtension, hwnd, choose))
        {
            if (!choose) ShowNote("No app opened the stream. Choose a player, or download the file.", InfoBarSeverity.Warning);
            return;
        }
        if (closed || item != shown) return;
        playingElsewhere = true;
        CardMessage.Text = $"Playing in {name ?? "the other player"}. Keep this window open while it plays.";
    }
}
