package app.megaglass.android.feature.viewer

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Process
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaMetadata
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DataSpec
import androidx.media3.datasource.DefaultDataSource
import androidx.media3.datasource.ResolvingDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.session.MediaSession
import androidx.media3.session.MediaSessionService
import app.megaglass.android.MainActivity
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.media.NodeImage
import app.megaglass.android.core.mega.SessionState
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.MainScope
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.IOException
import java.util.UUID

/**
 * Background audio playback with the system media controls and notification.
 * Cloud tracks stream through the SDK HTTP server, which stays up while the queue plays.
 */
class PlaybackService : MediaSessionService() {

    private var session: MediaSession? = null
    private val scope = MainScope()

    @OptIn(UnstableApi::class)
    override fun onCreate() {
        super.onCreate()
        val sources = DefaultMediaSourceFactory(ResolvingDataSource.Factory(DefaultDataSource.Factory(this), ::resolve))
        val player = ExoPlayer.Builder(this)
            .setMediaSourceFactory(sources)
            .setAudioAttributes(
                AudioAttributes.Builder().setUsage(C.USAGE_MEDIA).setContentType(C.AUDIO_CONTENT_TYPE_MUSIC).build(),
                /* handleAudioFocus = */ true,
            )
            .setHandleAudioBecomingNoisy(true)
            .setWakeMode(C.WAKE_MODE_NETWORK)
            .build()
        // The server stops when the queue ends or fails; a new start creates new links.
        player.addListener(object : Player.Listener {
            override fun onPlaybackStateChanged(state: Int) {
                if (state == Player.STATE_ENDED || state == Player.STATE_IDLE) StreamServer.releasePlayback()
            }
        })
        val open = PendingIntent.getActivity(
            this, 3, Intent(this, MainActivity::class.java).setAction(MainActivity.ACTION_PLAYER), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        session = MediaSession.Builder(this, player)
            .setSessionActivity(open)
            .setCallback(object : MediaSession.Callback {
                // Other apps must not read the queue or control playback. Only this app (also its media
                // notification) and trusted controllers (system UI, Bluetooth) connect.
                override fun onConnect(session: MediaSession, controller: MediaSession.ControllerInfo): MediaSession.ConnectionResult {
                    val own = controller.uid == Process.myUid()
                    if (!own && !controller.isTrusted) return MediaSession.ConnectionResult.reject()
                    val result = MediaSession.ConnectionResult.AcceptedResultBuilder(session, controller)
                    // Only this app chooses what plays: the player opens files with the access of the app.
                    if (!own) result.setAvailablePlayerCommands(
                        MediaSession.ConnectionResult.DEFAULT_PLAYER_COMMANDS.buildUpon()
                            .removeAll(Player.COMMAND_SET_MEDIA_ITEM, Player.COMMAND_CHANGE_MEDIA_ITEMS).build(),
                    )
                    return result.build()
                }
            })
            .build()
        // A logout in the background: the player screen can keep the service bound, and then
        // stopService does not end it.
        scope.launch {
            MegaGlassApp.graph.session.state.first { it == SessionState.Closing || it == SessionState.LoggedOut }
            player.stop()
            player.clearMediaItems()
            stopSelf()
        }
        // The app lock can change while the queue plays: the system controls follow it.
        scope.launch {
            MegaGlassApp.graph.settings.state.map { it.passcodeHash != null }.distinctUntilChanged().collect { hidden ->
                val ids = (0 until player.mediaItemCount).map { player.getMediaItemAt(it).mediaId }
                val art = if (hidden) emptyMap() else withContext(Dispatchers.IO) { ids.associateWith { PlaybackQueue[it]?.let(::cachedArt) } }
                val appName = getString(R.string.app_name)
                // One change for the whole queue: each change makes the session send the full queue.
                val updated = (0 until player.mediaItemCount).map { i ->
                    val item = player.getMediaItemAt(i)
                    val entry = PlaybackQueue[item.mediaId] ?: return@map item
                    val metadata = if (hidden) hiddenMetadata(appName) else trackMetadata(entry, art[item.mediaId])
                    item.buildUpon().setMediaMetadata(metadata).build()
                }
                if (updated.isNotEmpty()) player.replaceMediaItems(0, updated.size, updated)
            }
        }
    }

    /**
     * A cloud track gets its link on the SDK server only when the player loads it. An offline
     * copy plays from the device (MEGAGLASS-UX-003).
     */
    @OptIn(UnstableApi::class)
    private fun resolve(spec: DataSpec): DataSpec {
        val id = PlaybackQueue.idOf(spec.uri) ?: return spec
        val entry = PlaybackQueue[id] ?: throw IOException("Track not found")
        entry.offlineCopy()?.let { return spec.withUri(Uri.fromFile(it)) }
        val mega = MegaGlassApp.graph.mega
        val api = if (entry.folderLink) mega.folderApi else mega.api
        if (!StreamServer.holdForPlayback(api)) throw IOException("Streaming is not available")
        val link = StreamServer.link(api, entry.handle) ?: throw IOException("Track not found")
        return spec.withUri(Uri.parse(link))
    }

    /**
     * No session for a media button without a queue, for example from the notification of a process
     * that has stopped: Media3 then ends the service in the way that Android needs.
     */
    @OptIn(UnstableApi::class)
    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo): MediaSession? = session?.takeUnless {
        it.player.mediaItemCount == 0 &&
            controllerInfo.connectionHints.getString(CONNECTION_HINT_KEY_CONTROLLER_INFO_TYPE) == Intent.ACTION_MEDIA_BUTTON
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        val player = session?.player
        // After the end and after an error the player still "wants" to play. An empty queue is in one of these states too.
        if (player == null || !player.playWhenReady ||
            player.playbackState == Player.STATE_IDLE || player.playbackState == Player.STATE_ENDED) stopSelf()
    }

    override fun onDestroy() {
        scope.cancel()
        session?.run {
            player.release()
            release()
        }
        session = null
        PlaybackQueue.clear()
        StreamServer.releasePlayback()
        super.onDestroy()
    }

    companion object {
        /** Ends the playback and forgets its tracks. */
        fun stop(context: Context) {
            context.stopService(Intent(context, PlaybackService::class.java))
            StreamServer.releasePlayback()
            PlaybackQueue.clear()
        }
    }
}

/** The name of a track without its extension. */
internal val MediaEntry.title get() = name.substringBeforeLast('.')

/** What the system controls show for [entry]: its name and [art] (the thumbnail file). */
internal fun trackMetadata(entry: MediaEntry, art: Uri?): MediaMetadata = MediaMetadata.Builder()
    .setTitle(entry.title)
    .setDisplayTitle(entry.title)
    .setArtworkUri(art)
    .setIsPlayable(true)
    .build()

/**
 * A neutral title for the system controls (app lock). Empty values also replace the tags of the
 * file (artist, album, embedded cover), which the player adds to the metadata.
 */
internal fun hiddenMetadata(title: String): MediaMetadata = MediaMetadata.Builder()
    .setTitle(title)
    .setDisplayTitle(title)
    .setArtist("")
    .setAlbumTitle("")
    .setAlbumArtist("")
    .setSubtitle("")
    .setDescription("")
    .setArtworkData(ByteArray(0), MediaMetadata.PICTURE_TYPE_FRONT_COVER)
    .setIsPlayable(true)
    .build()

/** The thumbnail of [entry] when it is in the cache. Reads the disk. */
internal fun cachedArt(entry: MediaEntry): Uri? =
    if (!entry.hasThumbnail) null
    else MegaGlassApp.graph.images.file(NodeImage(entry.handle, folderLink = entry.folderLink)).takeIf { it.length() > 0 }?.let(Uri::fromFile)

/**
 * The tracks of the audio queue, in memory. Media items carry only random ids: the session
 * shares items with its controllers, which must not see node handles or local paths.
 */
object PlaybackQueue {
    private const val SCHEME = "megaglass-track"
    private val entries = MutableStateFlow<Map<String, MediaEntry>>(emptyMap())

    /** Makes [list] the queue, in place of the last one. Returns a new media id for each entry. */
    fun replace(list: List<MediaEntry>): List<String> {
        val ids = list.map { UUID.randomUUID().toString() }
        entries.value = ids.zip(list).toMap()
        return ids
    }

    operator fun get(mediaId: String?): MediaEntry? = mediaId?.let(entries.value::get)

    val isEmpty: Boolean get() = entries.value.isEmpty()

    /** True when a track of the queue matches [uses]. */
    fun any(uses: (MediaEntry) -> Boolean): Boolean = entries.value.values.any(uses)

    /** Waits until no track of the queue matches [uses], so that the files or the link of these tracks can go. */
    suspend fun awaitGone(uses: (MediaEntry) -> Boolean) {
        entries.first { it.values.none(uses) }
    }

    /** Player URI of a cloud track; PlaybackService replaces it with a server link. */
    fun uri(mediaId: String): Uri = Uri.Builder().scheme(SCHEME).authority(mediaId).build()

    fun idOf(uri: Uri): String? = uri.authority?.takeIf { uri.scheme == SCHEME }

    fun clear() {
        entries.value = emptyMap()
    }
}
