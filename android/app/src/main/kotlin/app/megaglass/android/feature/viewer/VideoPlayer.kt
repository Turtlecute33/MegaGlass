package app.megaglass.android.feature.viewer

import android.content.pm.ActivityInfo
import android.content.res.Configuration
import android.net.Uri
import androidx.activity.compose.LocalActivity
import androidx.annotation.OptIn
import androidx.annotation.StringRes
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.FilledIconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalAccessibilityManager
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.common.util.Util
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.ui.compose.ContentFrame
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.util.Format
import app.megaglass.android.ui.components.Ic
import app.megaglass.android.ui.components.IconAction
import app.megaglass.android.ui.nav.LocalNavigator
import app.megaglass.android.ui.nav.VideoPlayer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.launch
import java.io.File

/** Player state for the UI, refreshed from player events and a short position timer. */
@Stable
class PlayerUi(val player: Player) {
    var isPlaying by mutableStateOf(false)
    var buffering by mutableStateOf(true)
    /** The button shows Play: paused, ended or failed. Not while the player loads data to go on. */
    var showPlay by mutableStateOf(false)
    var duration by mutableLongStateOf(0)
    var position by mutableLongStateOf(0)
    var buffered by mutableLongStateOf(0)
    var speed by mutableFloatStateOf(1f)
    var error by mutableStateOf<PlaybackException?>(null)
    var currentIndex by mutableIntStateOf(0)
    var itemCount by mutableIntStateOf(0)
    var shuffle by mutableStateOf(false)
    var repeatMode by mutableIntStateOf(Player.REPEAT_MODE_OFF)
    /** Changes when the queue or the current item changes. */
    var queueVersion by mutableIntStateOf(0)

    val listener = object : Player.Listener {
        override fun onEvents(player: Player, events: Player.Events) {
            if (events.containsAny(Player.EVENT_TIMELINE_CHANGED, Player.EVENT_MEDIA_ITEM_TRANSITION, Player.EVENT_MEDIA_METADATA_CHANGED)) {
                queueVersion++
            }
            update()
        }
    }

    @OptIn(UnstableApi::class)
    fun update() {
        isPlaying = player.isPlaying
        buffering = player.playbackState == Player.STATE_BUFFERING
        showPlay = Util.shouldShowPlayButton(player)
        duration = player.duration.coerceAtLeast(0)
        position = player.currentPosition.coerceAtLeast(0)
        buffered = player.bufferedPosition.coerceAtLeast(0)
        speed = player.playbackParameters.speed
        currentIndex = player.currentMediaItemIndex
        itemCount = player.mediaItemCount
        shuffle = player.shuffleModeEnabled
        repeatMode = player.repeatMode
        // The error goes away when playback recovers by any control, not only by Retry.
        error = player.playerError
    }
}

/** The text for the user; the text of [e] is for developers. A [local] file does not stream. */
@StringRes
internal fun playbackErrorText(e: PlaybackException, local: Boolean): Int {
    val io = e.errorCode in PlaybackException.ERROR_CODE_IO_UNSPECIFIED until PlaybackException.ERROR_CODE_PARSING_CONTAINER_MALFORMED
    return if (io && !local) R.string.viewer_stream_error else R.string.viewer_playback_error
}

/** Dark behind the white controls, also on a bright picture. The bars fade out only at their edge. */
private val CONTROL_SCRIM = Color.Black.copy(alpha = 0.55f)
internal val TOP_SCRIM = Brush.verticalGradient(0f to Color.Black.copy(alpha = 0.7f), 0.75f to Color.Black.copy(alpha = 0.5f), 1f to Color.Transparent)
private val BOTTOM_SCRIM = Brush.verticalGradient(0f to Color.Transparent, 0.25f to Color.Black.copy(alpha = 0.5f), 1f to Color.Black.copy(alpha = 0.7f))

private val SPEEDS = listOf(0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f)

@OptIn(UnstableApi::class)
@Composable
fun VideoPlayerScreen(route: VideoPlayer) {
    val context = LocalContext.current
    val nav = LocalNavigator.current
    val graph = MegaGlassApp.graph
    val api = if (route.folderLink) graph.mega.folderApi else graph.mega.api
    var uri by remember { mutableStateOf<Uri?>(null) }
    var title by remember { mutableStateOf("") }
    var loadError by remember { mutableStateOf<String?>(null) }
    var attempt by remember { mutableIntStateOf(0) }
    // Where the video goes on after Retry, and when the user comes back from a screen that covered
    // the player: that ends the player, and a new one starts.
    var resumeAt by rememberSaveable { mutableLongStateOf(0L) }
    var playing by rememberSaveable { mutableStateOf(true) }
    val notFound = stringResource(R.string.viewer_not_found)
    val serverError = stringResource(R.string.viewer_stream_error)

    // Local file, or a link to the SDK streaming server (held while this screen is open).
    DisposableEffect(route, attempt) {
        val hold = ServerHold(api)
        val job = graph.scope.launchIo {
            val path = route.localPath
            if (path != null) {
                title = displayName(File(path).name)
                uri = Uri.fromFile(File(path))
                return@launchIo
            }
            val node = api.getNodeByHandle(route.handle)
            if (node == null) {
                loadError = notFound
                return@launchIo
            }
            title = displayName(node.name ?: "")
            // An offline copy plays from the device, also without a network (MEGAGLASS-UX-003).
            val copy = if (route.folderLink) null else graph.offline.fileFor(route.handle)
            if (copy != null) {
                uri = Uri.fromFile(copy)
                return@launchIo
            }
            val link = if (hold.acquire()) api.httpServerGetLocalLink(node) else null
            if (link == null) {
                // No stream for this screen: the server can stop now.
                hold.release()
                loadError = serverError
            } else {
                uri = Uri.parse(link)
            }
        }
        onDispose {
            job.cancel()
            hold.release()
        }
    }

    val player = remember {
        // A second decoder can play a video that the first one cannot open.
        ExoPlayer.Builder(context, DefaultRenderersFactory(context).setEnableDecoderFallback(true))
            // Takes audio focus: background audio and other apps pause while the video plays.
            .setAudioAttributes(AudioAttributes.Builder().setUsage(C.USAGE_MEDIA).setContentType(C.AUDIO_CONTENT_TYPE_MOVIE).build(), true)
            // Pauses when headphones disconnect, so that the audio does not go to the speaker.
            .setHandleAudioBecomingNoisy(true)
            .setLoadControl(DefaultLoadControl.Builder().setBufferDurationsMs(20_000, 120_000, 1_500, 3_000).build())
            .setSeekBackIncrementMs(10_000)
            .setSeekForwardIncrementMs(10_000)
            .build()
    }
    val ui = remember(player) { PlayerUi(player) }
    DisposableEffect(player) {
        player.addListener(ui.listener)
        onDispose {
            player.removeListener(ui.listener)
            player.release()
        }
    }
    LaunchedEffect(uri) {
        val u = uri ?: return@LaunchedEffect
        player.setMediaItem(MediaItem.fromUri(u), resumeAt)
        player.prepare()
        player.playWhenReady = playing
    }
    LaunchedEffect(ui) {
        // Without a duration the player has not loaded the video yet, and its position means nothing.
        snapshotFlow { if (ui.duration > 0) ui.position to !ui.showPlay else null }.filterNotNull().collect { (position, plays) ->
            resumeAt = position
            playing = plays
        }
    }
    // The timer runs only while the video plays. At other times, player events update the state.
    LaunchedEffect(ui, ui.isPlaying) {
        while (ui.isPlaying) {
            ui.update()
            delay(250)
        }
    }
    LifecycleEventEffect(Lifecycle.Event.ON_STOP) { player.pause() }

    // A stream from the SDK server (http) fails when the transfer limit is used up. The
    // wait at the time of the failure tells the user more than the error of the player.
    val limitWait = remember(ui.error) { if (ui.error != null && uri?.scheme == "http") api.bandwidthOverquotaDelay else 0L }
    val error = loadError ?: ui.error?.let {
        if (limitWait > 0) stringResource(R.string.viewer_transfer_limit, waitMinutes(limitWait))
        else stringResource(playbackErrorText(it, local = uri?.scheme == "file"))
    }
    val loading = error == null && (uri == null || ui.buffering && !ui.showPlay)

    val view = LocalView.current
    // The screen stays on only while the video plays or loads.
    val keepOn = ui.isPlaying || loading
    DisposableEffect(view, keepOn) {
        view.keepScreenOn = keepOn
        onDispose { view.keepScreenOn = false }
    }
    val activity = LocalActivity.current
    val configuration = LocalConfiguration.current
    var orientation by remember { mutableIntStateOf(ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED) }
    DisposableEffect(orientation) {
        activity?.requestedOrientation = orientation
        onDispose { activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED }
    }

    var controls by remember { mutableStateOf(true) }
    var touched by remember { mutableIntStateOf(0) }
    var dragging by remember { mutableStateOf(false) }
    var speedOpen by remember { mutableStateOf(false) }
    // The controls must not go away under the finger, or together with the open menu.
    val busy = dragging || speedOpen
    // The system "Time to take action" setting can make the delay longer.
    val a11y = LocalAccessibilityManager.current
    val hideDelay = a11y?.calculateRecommendedTimeoutMillis(3500, containsIcons = true, containsControls = true) ?: 3500
    val toggleLabel = stringResource(R.string.viewer_toggle_controls)
    LaunchedEffect(controls, ui.isPlaying, touched, busy, hideDelay) {
        if (controls && ui.isPlaying && !busy) {
            delay(hideDelay)
            controls = false
        }
    }
    // The video ended, failed, or another app or the headphones paused it.
    LaunchedEffect(ui.showPlay) { if (ui.showPlay) controls = true }
    ImmersiveSystemBars(hidden = !controls)

    CompositionLocalProvider(androidx.compose.material3.LocalContentColor provides Color.White) {
        Box(
            Modifier.fillMaxSize().background(Color.Black)
                .pointerInput(Unit) {
                    detectTapGestures(
                        onTap = { controls = !controls },
                        onDoubleTap = { offset ->
                            if (offset.x < size.width / 2) player.seekBack() else player.seekForward()
                            controls = true
                            touched++
                        },
                    )
                }
                // The tap above has no semantics: TalkBack gets the same toggle as an action.
                .semantics {
                    contentDescription = title
                    onClick(label = toggleLabel) { controls = !controls; true }
                },
        ) {
            ContentFrame(player = player, modifier = Modifier.fillMaxSize(), contentScale = ContentScale.Fit)

            if (error != null) {
                Column(Modifier.align(Alignment.Center).padding(32.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                    Ic(R.drawable.ic_error, null, Modifier.size(48.dp))
                    Spacer(Modifier.height(12.dp))
                    Text(
                        error,
                        modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite },
                        style = MaterialTheme.typography.bodyLarge,
                    )
                    Spacer(Modifier.height(16.dp))
                    Button(onClick = {
                        playing = true
                        loadError = null
                        ui.error = null
                        uri = null
                        attempt++
                    }) { Text(stringResource(R.string.retry)) }
                }
            } else if (loading && !controls) {
                // With the controls, the play button shows it.
                LoadingIndicator(Modifier.align(Alignment.Center).size(72.dp), color = Color.White)
            }

            AnimatedVisibility(controls, enter = fadeIn(), exit = fadeOut(), modifier = Modifier.fillMaxSize()) {
                Box(Modifier.fillMaxSize()) {
                    Row(
                        Modifier.fillMaxWidth().align(Alignment.TopCenter)
                            .background(TOP_SCRIM)
                            .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Top + WindowInsetsSides.Horizontal))
                            .padding(4.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        IconAction(R.drawable.ic_arrow_back, stringResource(R.string.back), { nav.back() })
                        Text(
                            title,
                            style = MaterialTheme.typography.titleMedium,
                            maxLines = 1,
                            overflow = TextOverflow.MiddleEllipsis,
                            modifier = Modifier.weight(1f).padding(horizontal = 4.dp),
                        )
                        SpeedMenu(ui.speed, speedOpen, onOpen = { speedOpen = it }) {
                            player.setPlaybackSpeed(it)
                            touched++
                        }
                        // Android 16 and later ignore the request on larger screens.
                        if (configuration.smallestScreenWidthDp < 600) IconAction(R.drawable.ic_screen_rotation, stringResource(R.string.viewer_rotate), {
                            orientation = if (configuration.orientation == Configuration.ORIENTATION_LANDSCAPE) ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
                            else ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                            touched++
                        })
                    }

                    if (error == null) {
                        Row(
                            Modifier.align(Alignment.Center),
                            horizontalArrangement = Arrangement.spacedBy(32.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(Modifier.background(CONTROL_SCRIM, CircleShape)) {
                                IconAction(R.drawable.ic_replay_10, stringResource(R.string.viewer_back_10), {
                                    player.seekBack()
                                    touched++
                                })
                            }
                            val playLabel = stringResource(if (ui.showPlay) R.string.viewer_play else R.string.viewer_pause)
                            FilledIconButton(
                                onClick = {
                                    Util.handlePlayPauseButtonAction(player)
                                    touched++
                                },
                                modifier = Modifier.size(80.dp).semantics { contentDescription = playLabel },
                                enabled = uri != null,
                                colors = IconButtonDefaults.filledIconButtonColors(
                                    containerColor = CONTROL_SCRIM, contentColor = Color.White,
                                    disabledContainerColor = CONTROL_SCRIM, disabledContentColor = Color.White,
                                ),
                            ) {
                                if (loading) LoadingIndicator(Modifier.size(44.dp), color = Color.White)
                                else Ic(if (ui.showPlay) R.drawable.ic_play_arrow_fill else R.drawable.ic_pause, null, Modifier.size(44.dp))
                            }
                            Box(Modifier.background(CONTROL_SCRIM, CircleShape)) {
                                IconAction(R.drawable.ic_forward_10, stringResource(R.string.viewer_forward_10), {
                                    player.seekForward()
                                    touched++
                                })
                            }
                        }
                    }

                    SeekBar(
                        ui = ui,
                        onSeek = {
                            player.seekTo(it)
                            touched++
                        },
                        onDragging = { dragging = it },
                        modifier = Modifier.align(Alignment.BottomCenter)
                            .background(BOTTOM_SCRIM)
                            .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Bottom + WindowInsetsSides.Horizontal))
                            .padding(horizontal = 16.dp, vertical = 12.dp),
                    )
                }
            }
        }
    }
}

/** Seek slider with the buffered range behind it and the times on both sides. */
@Composable
fun SeekBar(ui: PlayerUi, onSeek: (Long) -> Unit, modifier: Modifier = Modifier, dark: Boolean = true, onDragging: (Boolean) -> Unit = {}) {
    var dragging by remember { mutableStateOf(false) }
    var dragValue by remember { mutableFloatStateOf(0f) }
    val duration = ui.duration
    val fraction = if (dragging) dragValue else if (duration > 0) ui.position.toFloat() / duration else 0f
    val positionText = Format.duration(((if (dragging) dragValue * duration else ui.position.toFloat()) / 1000).toLong())
    val durationText = if (duration > 0) Format.duration(duration / 1000) else ""
    val seekLabel = stringResource(R.string.viewer_seek)
    Column(modifier.fillMaxWidth()) {
        Box(contentAlignment = Alignment.Center) {
            LinearProgressIndicator(
                progress = { if (duration > 0) ui.buffered.toFloat() / duration else 0f },
                modifier = Modifier.fillMaxWidth().padding(horizontal = 10.dp).height(4.dp).clearAndSetSemantics {},
                color = (if (dark) Color.White else MaterialTheme.colorScheme.onSurface).copy(alpha = 0.35f),
                trackColor = Color.Transparent,
                drawStopIndicator = {},
            )
            Slider(
                value = fraction.coerceIn(0f, 1f),
                onValueChange = {
                    dragging = true
                    dragValue = it
                    onDragging(true)
                },
                onValueChangeFinished = {
                    onSeek((dragValue * duration).toLong())
                    dragging = false
                    onDragging(false)
                },
                // Without this, TalkBack reads a percentage.
                modifier = Modifier.semantics {
                    contentDescription = seekLabel
                    stateDescription = "$positionText / $durationText"
                },
                enabled = duration > 0,
                colors = if (dark) SliderDefaults.colors(
                    thumbColor = Color.White,
                    activeTrackColor = Color.White,
                    inactiveTrackColor = Color.White.copy(alpha = 0.2f),
                ) else SliderDefaults.colors(),
            )
        }
        Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp)) {
            Text(positionText, style = MaterialTheme.typography.labelMedium)
            Spacer(Modifier.weight(1f))
            Text(durationText, style = MaterialTheme.typography.labelMedium)
        }
    }
}

@Composable
private fun SpeedMenu(speed: Float, open: Boolean, onOpen: (Boolean) -> Unit, onSpeed: (Float) -> Unit) {
    Box {
        TextButton(onClick = { onOpen(true) }) {
            Ic(R.drawable.ic_speed, stringResource(R.string.viewer_speed), Modifier.size(18.dp), Color.White)
            Spacer(Modifier.width(4.dp))
            Text(speedLabel(speed), color = Color.White)
        }
        DropdownMenu(expanded = open, onDismissRequest = { onOpen(false) }) {
            SPEEDS.forEach { s ->
                DropdownMenuItem(
                    modifier = Modifier.semantics { selected = s == speed },
                    text = { Text(speedLabel(s)) },
                    onClick = {
                        onOpen(false)
                        onSpeed(s)
                    },
                    trailingIcon = if (s == speed) { { Ic(R.drawable.ic_check) } } else null,
                )
            }
        }
    }
}

private fun speedLabel(s: Float) = (if (s % 1f == 0f) s.toInt().toString() else s.toString()) + "×"

/** The wait of the transfer limit ([seconds] from the SDK) in full minutes, at least 1. */
internal fun waitMinutes(seconds: Long): Long = maxOf(1, (seconds + 59) / 60)

/**
 * One reference on the streaming server; safe when release comes before acquire finishes. The lock
 * is only for the two flags: an acquire can wait for a server that stops, and release runs on the
 * main thread.
 */
private class ServerHold(private val api: nz.mega.sdk.MegaApiJava) {
    private var held = false
    private var released = false

    fun acquire(): Boolean {
        if (!StreamServer.acquire(api)) return false
        synchronized(this) {
            if (!released) {
                held = true
                return true
            }
        }
        StreamServer.release(api)
        return false
    }

    fun release() {
        val wasHeld = synchronized(this) {
            released = true
            held.also { held = false }
        }
        if (wasHeld) StreamServer.release(api)
    }
}

/** Launches [block] on the IO dispatcher of [this] scope. */
private fun CoroutineScope.launchIo(block: suspend CoroutineScope.() -> Unit) = launch(Dispatchers.IO, block = block)
