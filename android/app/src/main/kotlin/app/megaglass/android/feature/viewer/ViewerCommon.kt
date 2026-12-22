package app.megaglass.android.feature.viewer

import androidx.compose.runtime.Immutable
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.core.mega.toItem
import app.megaglass.android.core.storage.SortOrder
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.storage.localFileName
import app.megaglass.android.core.storage.VerifiedFiles
import app.megaglass.android.core.storage.trimImageCache
import app.megaglass.android.core.transfers.AlreadyPreparingException
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferStatus
import app.megaglass.android.core.util.FileType
import app.megaglass.android.feature.photos.PhotosRepository
import app.megaglass.android.ui.nav.MediaSource
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaTransfer
import java.io.File
import java.io.IOException
import java.util.UUID
import java.util.concurrent.Executors

/** One item a viewer can show: a cloud node (account or folder link) or a local file. */
@Immutable
data class MediaEntry(
    val key: String,
    val handle: Long,
    val name: String,
    val type: FileType,
    val size: Long,
    val hasThumbnail: Boolean,
    val hasPreview: Boolean,
    val folderLink: Boolean,
    /** Set for local files. */
    val file: File? = null,
    /** Set for nodes of the user's account, for the node actions. */
    val node: NodeItem? = null,
) {
    val isLocal get() = file != null
    val isVideo get() = type == FileType.VIDEO
}

/** The offline copy of an account node; folder-link entries have no [MediaEntry.node] (MEGAGLASS-UX-003). Reads the disk. */
fun MediaEntry.offlineCopy(): File? = if (node != null) MegaGlassApp.graph.offline.fileFor(handle) else null

private fun NodeItem.toEntry(folderLink: Boolean) = MediaEntry(
    key = "h:$handle",
    handle = handle,
    name = name,
    type = type,
    size = size,
    hasThumbnail = hasThumbnail,
    hasPreview = hasPreview,
    folderLink = folderLink,
    node = if (folderLink) null else this,
)

private fun File.toEntry() = MediaEntry(
    key = "f:$absolutePath",
    handle = MegaApiJava.INVALID_HANDLE,
    name = displayName(name),
    type = FileType.of(name),
    size = length(),
    hasThumbnail = false,
    hasPreview = false,
    folderLink = false,
    file = this,
)

/**
 * Items of [source] with a type in [types], and the index of the start item.
 * The start item is [handle] for cloud sources, or the file at MediaSource.Local.path.
 * A cloud item that is not in the list (for example a hidden one) shows alone, with the index -1.
 * Without [startAlone], for a reload, the list stays as it is. No items: the start item is gone.
 */
suspend fun loadEntries(source: MediaSource, handle: Long, types: Set<FileType>, startAlone: Boolean = true): Pair<List<MediaEntry>, Int> =
    withContext(Dispatchers.IO) {
        val graph = MegaGlassApp.graph
        val settings = graph.settings.current
        val list: List<MediaEntry> = when (source) {
            // The same order as the folder list, so that swiping follows it.
            is MediaSource.Folder ->
                children(graph.mega.api, source.parent, graph.folderSorts.order(source.parent), types, settings.showHidden, folderLink = false)
            is MediaSource.FolderLink -> children(graph.mega.folderApi, source.parent, settings.sortOrder, types, true, folderLink = true)
            is MediaSource.Timeline -> PhotosRepository.timeline(settings.showHidden)
                .filter { it.node.type in types && source.filter.matches(it) }.map { it.node.toEntry(false) }
            is MediaSource.Album -> {
                val media = if (source.system) {
                    PhotosRepository.systemAlbum(source.id, PhotosRepository.timeline(settings.showHidden))
                } else {
                    PhotosRepository.albumEntries(source.id, settings.showHidden).map { it.media }
                }
                media.filter { it.node.type in types }.map { it.node.toEntry(false) }
            }
            MediaSource.Single -> emptyList()
            is MediaSource.Local -> {
                val start = File(source.path)
                start.parentFile?.listFiles().orEmpty()
                    .filter { it.isFile && (it == start || !it.name.startsWith(".")) && FileType.of(it.name) in types }
                    .sortedBy { it.name.lowercase() }
                    .map { it.toEntry() }
            }
        }
        val startKey = if (source is MediaSource.Local) "f:" + File(source.path).absolutePath else "h:$handle"
        val index = list.indexOfFirst { it.key == startKey }
        when {
            index >= 0 -> list to index
            source is MediaSource.Local -> emptyList<MediaEntry>() to 0
            !startAlone -> list to 0
            else -> {
                val api = if (source is MediaSource.FolderLink) graph.mega.folderApi else graph.mega.api
                val node = api.getNodeByHandle(handle)?.takeUnless { api.isInRubbish(it) }
                listOfNotNull(node?.toItem(api, withCounts = false)?.toEntry(source is MediaSource.FolderLink)) to -1
            }
        }
    }

private fun children(api: MegaApiJava, parent: Long, order: SortOrder, types: Set<FileType>, showHidden: Boolean, folderLink: Boolean): List<MediaEntry> {
    val node = api.getNodeByHandle(parent) ?: return emptyList()
    // A file has the access of its folder: one SDK call, not one for each file (MEGAGLASS-PERF-007).
    val access = api.getAccess(node)
    return api.getChildren(node, order.sdkOrder)
        .asSequence()
        .filter { it.isFile && (showHidden || !it.isMarkedSensitive) && FileType.of(displayName(it.name ?: "")) in types }
        .map { it.toItem(api, withCounts = false, access = access).toEntry(folderLink) }
        .toList()
}

/**
 * Local copies of cloud files for the in-app viewers (originals of images, PDFs, texts), in
 * cache/preview. Account and folder-link nodes download through the transfer engine (parallel
 * connections), which checks the integrity of the file.
 */
object PreviewCache {

    /** Size limit of each cache of decrypted copies (preview, open, links); the oldest go first. */
    const val BUDGET = 512L * 1024 * 1024

    private val root get() = File(MegaGlassApp.graph.context.cacheDir, "preview")

    private val locks = Array(64) { Mutex() }

    fun file(handle: Long, name: String, folderLink: Boolean = false): File =
        File(File(File(root, if (folderLink) "links" else "account"), MegaApiJava.handleToBase64(handle)), localFileName(name))

    /** Returns the cached file when it is complete. */
    fun cached(entry: MediaEntry): File? = file(entry.handle, entry.name, entry.folderLink).takeIf { VerifiedFiles.reuse(it, entry.size) }

    /** Downloads the node unless it is cached. [onProgress] gets 0..1. */
    suspend fun fetch(handle: Long, name: String, size: Long, folderLink: Boolean, onProgress: (Float) -> Unit = {}): File {
        val graph = MegaGlassApp.graph
        val api = if (folderLink) graph.mega.folderApi else graph.mega.api
        return fetch(file(handle, name, folderLink), size, root, api, onProgress) { target, request ->
            graph.transfers.downloadTo(handle, target, request, folderLink)
        }
    }

    /**
     * As [fetch], for a node of a public link that the main SDK instance downloads. The copy is
     * [target], in the cache folder [root].
     */
    suspend fun fetchPublic(node: MegaNode, target: File, root: File, onProgress: (Float) -> Unit = {}): File {
        val graph = MegaGlassApp.graph
        return fetch(target, node.size, root, graph.mega.api, onProgress) { file, request ->
            graph.transfers.downloadPublicNodeTo(node, file, request)
        }
    }

    private suspend fun fetch(
        target: File, size: Long, root: File, api: MegaApiJava, onProgress: (Float) -> Unit,
        download: suspend (target: File, request: String) -> Unit,
    ): File = locks[(target.absolutePath.hashCode() and Int.MAX_VALUE) % locks.size].withLock {
        withContext(Dispatchers.IO) {
            if (VerifiedFiles.reuse(target, size)) return@withContext target
            var tries = 0
            while (true) {
                try {
                    transfer(target, api, onProgress, download)
                    break
                } catch (e: AlreadyPreparingException) {
                    // The download of a viewer that closed was cancelled, but the SDK has not ended it yet.
                    if (++tries > 20) throw e
                    delay(500)
                }
            }
            if (target.length() != size) throw IOException("Downloaded file is incomplete")
            trimImageCache(root, BUDGET)
            target
        }
    }

    private suspend fun transfer(
        target: File, api: MegaApiJava, onProgress: (Float) -> Unit, download: suspend (target: File, request: String) -> Unit,
    ) = coroutineScope {
        val transfers = MegaGlassApp.graph.transfers
        val path = target.absolutePath
        // An id for this download: the end of an earlier one into the same file can still be reported.
        val request = "${Purpose.PREVIEW}:${UUID.randomUUID()}"
        // Undispatched: the collectors subscribe before the download starts.
        val done = async(start = CoroutineStart.UNDISPATCHED) { transfers.completed.first { it.appData == request } }
        val progress = launch(start = CoroutineStart.UNDISPATCHED) {
            transfers.state.collect { s ->
                waitReason(api)?.let { throw IOException(it) }
                s.viewerProgress[path]?.let(onProgress)
            }
        }
        try {
            download(target, request)
            val item = done.await()
            if (item.status != TransferStatus.COMPLETED) throw IOException(item.error ?: "Download failed")
        } catch (e: CancellationException) {
            // The viewer closed, or the download cannot go on: it must not continue unseen.
            transfers.cancelDownloadTo(path)
            throw e
        } finally {
            progress.cancel()
            done.cancel()
        }
    }

    /** Why a download of [api] does not go on without the user, or only much later: a viewer must not wait for it. */
    private fun waitReason(api: MegaApiJava): String? {
        val resources = MegaGlassApp.graph.context.resources
        val limit = api.bandwidthOverquotaDelay
        return when {
            api.areTransfersPaused(MegaTransfer.TYPE_DOWNLOAD) -> resources.getString(R.string.viewer_downloads_paused)
            limit > 0 -> resources.getString(R.string.viewer_transfer_limit, waitMinutes(limit))
            else -> null
        }
    }
}

/**
 * Reference-counted SDK HTTP server for streaming (127.0.0.1 only, free port).
 * Only links created by this app are served (the SDK default restricted mode).
 */
object StreamServer {
    private val refs = HashMap<MegaApiJava, Int>()
    private val playbackHolds = HashSet<MegaApiJava>()
    /** Guards [playbackHolds] only, never during SDK calls: the player releases on the main thread. */
    private val holdsLock = Any()
    /** Releases run here: a stop waits for open connections and the server thread, which must not block the main thread. */
    private val releaser = Executors.newSingleThreadExecutor()

    @Synchronized
    fun acquire(api: MegaApiJava): Boolean {
        if (api.httpServerIsRunning() == 0) {
            if (!api.httpServerStart(true, 0)) return false
            // A large buffer keeps high bitrate video smooth; the output size limits socket writes.
            api.httpServerSetMaxBufferSize(16 * 1024 * 1024)
            api.httpServerSetMaxOutputSize(512 * 1024)
            api.httpServerEnableFolderServer(false)
            api.httpServerEnableSubtitlesSupport(false)
        }
        refs[api] = (refs[api] ?: 0) + 1
        return true
    }

    fun release(api: MegaApiJava) {
        releaser.execute { releaseNow(api) }
    }

    @Synchronized
    private fun releaseNow(api: MegaApiJava) {
        val n = (refs[api] ?: 1) - 1
        if (n <= 0) {
            refs.remove(api)
            api.httpServerStop()
        } else {
            refs[api] = n
        }
    }

    /** Keeps the server of [api] running while background playback uses it. */
    @Synchronized
    fun holdForPlayback(api: MegaApiJava): Boolean {
        if (synchronized(holdsLock) { api in playbackHolds }) return api.httpServerIsRunning() != 0
        if (!acquire(api)) return false
        synchronized(holdsLock) { playbackHolds += api }
        return true
    }

    /** A later hold takes a new reference at once, so that a pending stop cannot take its server. */
    fun releasePlayback() {
        val held = synchronized(holdsLock) { playbackHolds.toList().also { playbackHolds.clear() } }
        held.forEach(::release)
    }

    fun link(api: MegaApiJava, handle: Long): String? = api.getNodeByHandle(handle)?.let(api::httpServerGetLocalLink)
}
