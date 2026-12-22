package app.megaglass.android.core.transfers

import android.content.res.Resources
import androidx.compose.runtime.Immutable
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage
import app.megaglass.android.core.mega.Mega
import app.megaglass.android.core.mega.MegaException
import app.megaglass.android.core.mega.await
import app.megaglass.android.core.storage.VerifiedFiles
import app.megaglass.android.core.storage.ensureDirectory
import app.megaglass.android.core.storage.localFileName
import app.megaglass.android.core.storage.pathComponent
import app.megaglass.android.core.storage.availableName
import app.megaglass.android.core.storage.deleteUploadCopy
import app.megaglass.android.core.storage.isContentUri
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import app.megaglass.android.core.storage.LocalSource
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaCancelToken
import nz.mega.sdk.MegaDownloadItemList
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaEvent
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaTransfer
import nz.mega.sdk.MegaTransferListenerInterface
import nz.mega.sdk.MegaUploadOptions
import java.io.File
import java.io.IOException

enum class Direction { DOWNLOAD, UPLOAD }

enum class TransferStatus { QUEUED, ACTIVE, PAUSED, RETRYING, COMPLETING, COMPLETED, FAILED, CANCELLED }

/** Why a transfer was started. Stored in the SDK "appData" field, so it survives restarts. */
object Purpose {
    const val DOWNLOAD = "dl"
    /** Open with another app when done. */
    const val OPEN = "open"
    /** Share with another app when done. */
    const val SHARE = "share"
    /** Make available offline; the node handle follows after a colon. */
    const val OFFLINE = "offline"
    const val UPLOAD = "ul"
    const val CAMERA = "cu"
    /** Saved from the text editor. */
    const val EDIT = "edit"
    /** Copy in the cache for an in-app viewer (PDF, text, full-size image). */
    const val PREVIEW = "preview"
    const val TEMP_SUFFIX = ":tmp"

    fun of(appData: String?): String = appData?.substringBefore(':').orEmpty()
}

/** A download into the same file runs already, or a cancelled one has not ended in the SDK yet. */
class AlreadyPreparingException : IOException("This file is already being prepared")

@Immutable
data class TransferItem(
    val tag: Int,
    val direction: Direction,
    val name: String,
    /** Local path: the file for uploads, the target file for downloads. */
    val localPath: String,
    val nodeHandle: Long,
    val parentHandle: Long,
    val status: TransferStatus,
    val transferred: Long,
    val total: Long,
    val speed: Long,
    val isFolder: Boolean,
    val appData: String,
    val error: String? = null,
    val finishedAt: Long = 0,
    val fileCount: Long = 0,
    /** Part of a sync or a backup. The sync engine starts it, and starts it again after an error. */
    val isSync: Boolean = false,
) {
    val progress: Float get() = if (total > 0) (transferred.toFloat() / total).coerceIn(0f, 1f) else 0f
    val purpose: String get() = Purpose.of(appData)
    /** Not in the lists: a viewer copy is part of opening a file, and the sync screen shows the syncs. */
    val hidden: Boolean get() = isSync || purpose == Purpose.PREVIEW
    /** An old save of the text editor could replace newer text: the editor keeps it, and saves it again. */
    val canRetry: Boolean get() = status != TransferStatus.COMPLETED && purpose != Purpose.EDIT
}

@Immutable
data class TransfersState(
    val active: List<TransferItem> = emptyList(),
    val finished: List<TransferItem> = emptyList(),
    val downloadSpeed: Long = 0,
    val uploadSpeed: Long = 0,
    val downloadsPaused: Boolean = false,
    val uploadsPaused: Boolean = false,
    val overQuota: Boolean = false,
    /** Hidden viewer downloads still need the background job to stay alive. */
    val internalTransfers: Int = 0,
    val viewerProgress: Map<String, Float> = emptyMap(),
    /** Transfers of syncs. They are not listed, but they also need the background job. */
    val syncing: Int = 0,
    /** Uploads that are not in the queue yet (local copies), and transfers that the SDK has not started yet. */
    val preparing: Int = 0,
    /** There are transfers, and none can continue before the user resumes them. */
    val allPaused: Boolean = false,
) {
    val totalBytes: Long get() = active.sumOf { it.total }
    val transferredBytes: Long get() = active.sumOf { it.transferred }
    val progress: Float get() = totalBytes.let { if (it > 0) transferredBytes.toFloat() / it else 0f }
    val isIdle: Boolean get() = active.isEmpty() && internalTransfers == 0 && syncing == 0 && preparing == 0
    val downloads: Int get() = active.count { it.direction == Direction.DOWNLOAD }
    val uploads: Int get() = active.count { it.direction == Direction.UPLOAD }
}

/**
 * Tracks every transfer of the SDK and starts new ones. The SDK runs the transfers
 * (parallel connections, chunk encryption and MACs in native code); this class only keeps a
 * snapshot for the UI and the notification, rebuilt at most [TICK_MS] apart.
 */
class TransferManager(
    private val mega: Mega,
    /** For the error text of failed transfers. */
    private val res: Resources,
    private val scope: CoroutineScope,
    private val temporaryRoots: List<File> = emptyList(),
) {

    private val api get() = mega.api

    /** [folderTag] is the key of the folder transfer this file belongs to; 0 for top-level transfers. */
    private class Record(var item: TransferItem, val folderTag: Int) {
        /** The SDK waits for the transfer quota, and then tries again. */
        var overQuota = false
    }

    /**
     * Guards all the state below. The SDK callbacks wait for it on the SDK thread, so do not call
     * an SDK function that waits for the SDK while it is held.
     */
    private val lock = Any()
    private val records = LinkedHashMap<Int, Record>()
    private val finished = ArrayDeque<TransferItem>()
    /** A change since the last snapshot. Without changes the snapshot loop waits and does not poll (MEGAGLASS-PERF-009). */
    private val changed = Channel<Unit>(Channel.CONFLATED)
    private fun markDirty() { changed.trySend(Unit) }

    private val _state = MutableStateFlow(TransfersState())
    val state: StateFlow<TransfersState> = _state.asStateFlow()

    /** Same as `state.value.isIdle`, without the delay of the snapshot. */
    val isIdleNow: Boolean get() = synchronized(lock) { records.isEmpty() && batches.isEmpty() && pending.isEmpty() }

    /** Transfers run or can start: the background job must keep the process alive. */
    val needsJob: Boolean get() = !isIdleNow && !state.value.allPaused

    private val _resumed = MutableStateFlow(false)
    /**
     * The nodes of the session are current, so the SDK has resumed the queue of an earlier run.
     * Before that, the queue can look empty although transfers wait to resume.
     */
    val resumed: StateFlow<Boolean> = _resumed.asStateFlow()

    /**
     * Work that the queue does not show yet: an upload while its local copy is made, and a
     * transfer from its start request until the SDK reports it. The transfer job counts it.
     */
    private val pending = HashSet<Pending>()

    private val _completed = MutableSharedFlow<TransferItem>(extraBufferCapacity = 256)
    // SDK callbacks cannot suspend. A single drain preserves completion order without dropping
    // events when an observer is writing metadata or updating a foreground notification.
    private val completionQueue = Channel<Pair<Int, TransferItem>>(Channel.UNLIMITED)
    /** Changes when a session ends, so that its late completions do not go to the next one. */
    private var epoch = 0
    /** False between two sessions. Changes only with [lock] held. */
    @Volatile private var accepting = true
    /** Every top-level transfer that finished (any status). */
    val completed: SharedFlow<TransferItem> = _completed

    /** Called when transfers start, so the app can keep the process alive (see TransferJobService). */
    var onActive: (() -> Unit)? = null
    var onError: ((String) -> Unit)? = null
    var retryOffline: (suspend (Long) -> Unit)? = null
    /** Opens or shares the file again (Purpose.OPEN and Purpose.SHARE). */
    var retryOpen: (suspend (TransferItem) -> Unit)? = null
    /** Pause all or Resume all: the app keeps it, because the SDK forgets it when the process stops. */
    var onPaused: (suspend (Boolean) -> Unit)? = null

    /** One unit of [pending] work, until [done]. [cancel] also stops a transfer that the SDK has not started yet. */
    private inner class Pending(val appData: String, val cancel: () -> Unit) {
        init {
            synchronized(lock) { pending += this }
            markDirty()
        }

        fun done() {
            if (synchronized(lock) { pending.remove(this) }) markDirty()
        }
    }

    /**
     * Runs [block], which makes the local copies for uploads, as pending work: the transfer job
     * starts now, while the app is visible, and does not end before the uploads are queued.
     */
    suspend fun <T> preparing(block: suspend () -> T): T = coroutineScope {
        val job = coroutineContext.job
        val work = Pending("") { job.cancel() }
        onActive?.invoke()
        try {
            block()
        } finally {
            work.done()
        }
    }

    /** The downloads into an exact path that this process started, from their request to their end. */
    private val targets = HashMap<String, MegaCancelToken>()
    private val tokens = HashMap<Int, MegaCancelToken>()
    /** One upload at a time looks for a free name and reserves it. */
    private val uploadGate = Mutex()
    private val reservedNames = HashSet<Pair<Long, String>>()
    /** History items whose Retry already started (tag, finishedAt). Stops a double tap from starting two copies. */
    private val retrying = HashSet<Pair<Int, Long>>()

    /**
     * Transfers of the folder link instance get negative tags, so that the two SDK instances
     * cannot collide and actions go to the right instance.
     */
    private fun key(api: MegaApiJava, tag: Int) = if (api === mega.api) tag else -tag

    /** Keys of batch containers (startDownloadBatch): never listed; their files are top-level items. */
    private val batches = HashSet<Int>()

    /** A batch container has no name of its own; a real folder transfer has the folder name. */
    private fun isBatch(t: MegaTransfer) = t.isFolderTransfer && t.fileName.isNullOrEmpty()

    /** Key of the folder transfer that owns [t], or 0 when [t] is a top-level item. Call with [lock] held. */
    private fun parentOf(api: MegaApiJava, t: MegaTransfer): Int {
        if (t.folderTransferTag <= 0) return 0
        val parent = key(api, t.folderTransferTag)
        return if (parent !in batches && records[parent]?.item?.isFolder == true) parent else 0
    }

    private val sink = object : MegaTransferListenerInterface {
        override fun onTransferStart(api: MegaApiJava, transfer: MegaTransfer) {
            if (skip(transfer)) return
            val k = key(api, transfer.tag)
            val item = transfer.toItem(k)
            // Earlier versions uploaded camera media from the file path, with the location data.
            // The SDK resumes such uploads after the nodes are current; they stop here, and the
            // next camera uploads run queues the media again without it.
            var stop = item.direction == Direction.UPLOAD && item.purpose == Purpose.CAMERA && !isContentUri(item.localPath)
            val first = synchronized(lock) {
                if (!accepting) return
                if (isBatch(transfer)) {
                    batches += k
                    return@synchronized false
                }
                // A cache copy that an earlier process started: the screen or the app chooser that
                // waited for it is gone, and it would block a new open of the same file.
                if (item.direction == Direction.DOWNLOAD && item.purpose in CACHE_COPIES && item.localPath !in targets) stop = true
                val parent = parentOf(api, transfer)
                records[k] = Record(item, parent)
                // A file of a folder transfer stops with its folder. The files of a batch share
                // its token too, but each is its own item: Cancel stops only that file (by tag).
                if (parent != 0) tokens[parent]?.let { tokens[k] = it }
                records.size == 1
            }
            if (stop) api.cancelTransferByTag(transfer.tag)
            markDirty()
            // Once per busy period: a folder transfer starts thousands of files. The job also ends when
            // all transfers are paused.
            if (first || _state.value.allPaused) onActive?.invoke()
        }

        override fun onTransferUpdate(api: MegaApiJava, transfer: MegaTransfer) {
            if (skip(transfer)) return
            val k = key(api, transfer.tag)
            synchronized(lock) {
                if (!accepting || k in batches || isBatch(transfer)) return
                val r = records[k]
                if (r == null) records[k] = Record(transfer.toItem(k), parentOf(api, transfer))
                else {
                    r.item = transfer.toItem(k, r.item.fileCount)
                    if (r.item.status == TransferStatus.ACTIVE) r.overQuota = false
                }
            }
            markDirty()
        }

        override fun onTransferTemporaryError(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {
            onTransferUpdate(api, transfer)
            if (e.errorCode != MegaError.API_EOVERQUOTA) return
            synchronized(lock) { records[key(api, transfer.tag)]?.overQuota = true }
            markDirty()
        }

        override fun onTransferFinish(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {
            if (skip(transfer)) return
            val status = when {
                transfer.state == MegaTransfer.STATE_CANCELLED -> TransferStatus.CANCELLED
                e.errorCode != MegaError.API_OK -> TransferStatus.FAILED
                else -> TransferStatus.COMPLETED
            }
            val k = key(api, transfer.tag)
            synchronized(lock) {
                if (!accepting) return
                tokens.remove(k)
                if (batches.remove(k) || isBatch(transfer)) return@synchronized
                val r = records.remove(k)
                val item = transfer.toItem(k, r?.item?.fileCount ?: 0).copy(
                    status = status,
                    error = if (status != TransferStatus.FAILED) null
                    else res.userMessage(MegaException(e.errorCode, e.errorString.orEmpty(), fromSdk = true)),
                    finishedAt = System.currentTimeMillis(),
                    transferred = if (status == TransferStatus.COMPLETED) transfer.totalBytes else transfer.transferredBytes,
                )
                if ((r?.folderTag ?: parentOf(api, transfer)) == 0) {
                    if (!item.hidden) {
                        finished.addFirst(item)
                        while (finished.size > MAX_HISTORY) finished.removeLast()
                    }
                    completionQueue.trySend(epoch to item)
                }
            }
            markDirty()
        }

        override fun onTransferData(api: MegaApiJava, transfer: MegaTransfer, buffer: ByteArray) = false

        override fun onFolderTransferUpdate(
            api: MegaApiJava, transfer: MegaTransfer, stage: Int, folderCount: Long,
            createdFolderCount: Long, fileCount: Long, currentFolder: String?, currentFileLeafName: String?,
        ) {
            val k = key(api, transfer.tag)
            synchronized(lock) {
                val r = records[k] ?: return
                r.item = transfer.toItem(k, fileCount)
            }
            markDirty()
        }
    }

    init {
        mega.transferSink = sink
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            mega.events.collect { if (it.type == MegaEvent.EVENT_NODES_CURRENT) _resumed.value = true }
        }
        scope.launch(Dispatchers.IO) {
            for ((session, item) in completionQueue) {
                if (!isCurrent(session)) continue
                if (item.direction == Direction.UPLOAD && item.status == TransferStatus.COMPLETED && !item.isFolder &&
                    item.appData.endsWith(Purpose.TEMP_SUFFIX)) {
                    catching { deleteUploadCopy(File(item.localPath), temporaryRoots) }
                        .onFailure { onError?.invoke("Upload completed, but its local copy could not be removed") }
                }
                var result = item
                if (item.status == TransferStatus.COMPLETED && item.direction == Direction.DOWNLOAD && !item.isFolder &&
                    item.purpose in CACHE_COPIES) {
                    try {
                        val file = File(item.localPath)
                        if (!file.isFile || file.length() != item.total) throw IOException("Downloaded file is incomplete")
                        // The SDK sets the date of the cloud file. The cache trim needs the download time:
                        // it removes the oldest copies first and keeps the copies of the last minutes (MEGAGLASS-PERF-012).
                        file.setLastModified(System.currentTimeMillis())
                        VerifiedFiles.mark(file)
                    } catch (e: Exception) {
                        result = item.copy(status = TransferStatus.FAILED, error = res.userMessage(e))
                    }
                }
                if (!isCurrent(session)) continue
                if (result != item) synchronized(lock) {
                    // Not when the user removed it from the list in the meantime.
                    if (finished.removeAll { it.tag == item.tag && it.finishedAt == item.finishedAt }) finished.addFirst(result)
                    markDirty()
                }
                _completed.emit(result)
            }
        }
        markDirty()
        scope.launch(Dispatchers.Default) {
            // A change during a snapshot sends again, so the next snapshot comes after TICK_MS.
            for (signal in changed) {
                publish()
                delay(TICK_MS)
            }
        }
    }

    private fun isCurrent(session: Int) = synchronized(lock) { accepting && session == epoch }

    /** Streaming and local HTTP server transfers are not user transfers. */
    private fun skip(t: MegaTransfer) = t.isStreamingTransfer ||
        t.type == MegaTransfer.TYPE_LOCAL_HTTP_DOWNLOAD || t.type == MegaTransfer.TYPE_LOCAL_TCP_DOWNLOAD

    private fun MegaTransfer.toItem(key: Int, fileCount: Long = 0) = TransferItem(
        tag = key,
        direction = if (type == MegaTransfer.TYPE_UPLOAD) Direction.UPLOAD else Direction.DOWNLOAD,
        name = fileName ?: "",
        // A download that ends before it starts has only the two parts that the request gave.
        localPath = path ?: (parentPath.orEmpty() + fileName.orEmpty()),
        nodeHandle = nodeHandle,
        parentHandle = parentHandle,
        status = when (state) {
            MegaTransfer.STATE_QUEUED, MegaTransfer.STATE_NONE -> TransferStatus.QUEUED
            MegaTransfer.STATE_ACTIVE -> TransferStatus.ACTIVE
            MegaTransfer.STATE_PAUSED -> TransferStatus.PAUSED
            MegaTransfer.STATE_RETRYING -> TransferStatus.RETRYING
            MegaTransfer.STATE_COMPLETING -> TransferStatus.COMPLETING
            MegaTransfer.STATE_COMPLETED -> TransferStatus.COMPLETED
            MegaTransfer.STATE_CANCELLED -> TransferStatus.CANCELLED
            else -> TransferStatus.FAILED
        },
        transferred = transferredBytes,
        total = totalBytes,
        speed = speed,
        isFolder = isFolderTransfer,
        appData = appData ?: "",
        fileCount = fileCount,
        isSync = isSyncTransfer || isBackupTransfer,
    )

    /** Top-level items only: the files of a folder transfer add their bytes to the folder item. */
    private fun publish() {
        val downloadSpeed = api.currentDownloadSpeed.toLong()
        val uploadSpeed = api.currentUploadSpeed.toLong()
        val downloadsPaused = api.areTransfersPaused(MegaTransfer.TYPE_DOWNLOAD)
        val uploadsPaused = api.areTransfersPaused(MegaTransfer.TYPE_UPLOAD)
        synchronized(lock) {
            if (!accepting) return
            val folders = HashMap<Int, LongArray>()
            for (r in records.values) {
                if (r.folderTag != 0) {
                    val acc = folders.getOrPut(r.folderTag) { LongArray(3) }
                    acc[0] += r.item.transferred
                    acc[1] += r.item.total
                    acc[2] += r.item.speed
                }
            }
            val (hidden, listed) = records.values.filter { it.folderTag == 0 }.partition { it.item.hidden }
            val active = listed.map { r ->
                val acc = folders[r.item.tag]
                if (r.item.isFolder && acc != null && acc[1] > r.item.total) {
                    r.item.copy(transferred = acc[0], total = acc[1], speed = acc[2])
                } else r.item
            }
            val (syncs, viewerCopies) = hidden.map { it.item }.partition { it.isSync }
            fun paused(item: TransferItem) =
                item.status == TransferStatus.PAUSED || if (item.direction == Direction.UPLOAD) uploadsPaused else downloadsPaused
            _state.value = TransfersState(
                active = active,
                finished = finished.toList(),
                downloadSpeed = downloadSpeed,
                uploadSpeed = uploadSpeed,
                downloadsPaused = downloadsPaused,
                uploadsPaused = uploadsPaused,
                overQuota = records.values.any { it.overQuota },
                internalTransfers = viewerCopies.size,
                viewerProgress = viewerCopies.associate { it.localPath to it.progress },
                syncing = syncs.size,
                preparing = pending.size + batches.size,
                allPaused = records.isNotEmpty() && pending.isEmpty() && (batches.isEmpty() || downloadsPaused) &&
                    records.values.all { paused(it.item) },
            )
        }
    }

    /**
     * Downloads nodes into [dir]. Files that already exist with the same content are skipped;
     * different files with the same name get a " (1)" suffix.
     */
    suspend fun download(handles: Collection<Long>, dir: File, purpose: String = Purpose.DOWNLOAD, startFirst: Boolean = false) =
        withContext(Dispatchers.IO) {
            check(accepting) { "The session has ended" }
            dir.ensureDirectory()
            val path = dir.absolutePath + File.separator
            val nodes = handles.distinct().map { h -> api.getNodeByHandle(h) ?: throw MegaException(MegaError.API_ENOENT, "Item not found") }
            if (nodes.isEmpty()) return@withContext
            if (nodes.size > 1) {
                // Safe names for the selected items. An SDK patch does the same for the files inside folders.
                val items = MegaDownloadItemList.createInstance()
                for (node in nodes) items.add(node, path, localFileName(node.name ?: "file"), purpose, startFirst)
                downloadBatch(items)
                return@withContext
            }
            val node = nodes.single()
            val token = MegaCancelToken.createInstance()
            val work = Pending(purpose, token::cancel)
            try {
                // A batch folder's appData belongs to every file, and its unnamed container has
                // no appData. A single-node transfer reports completion for the whole folder.
                api.startDownload(node, path, localFileName(node.name ?: "file"), purpose, startFirst, token,
                    MegaTransfer.COLLISION_CHECK_FINGERPRINT, MegaTransfer.COLLISION_RESOLUTION_NEW_WITH_N,
                    cancellationListener(token, work))
            } catch (e: Exception) {
                work.done()
                throw e
            }
            onActive?.invoke()
        }

    /**
     * Downloads the files of a public link, each to the path in its item. [onEnd] runs one time,
     * on the SDK thread, when the last file has ended. It does not run when this function throws.
     */
    fun downloadPublic(items: MegaDownloadItemList, onEnd: (() -> Unit)? = null) = downloadBatch(items, onEnd)

    private fun downloadBatch(items: MegaDownloadItemList, onEnd: (() -> Unit)? = null) {
        check(accepting) { "The session has ended" }
        val token = MegaCancelToken.createInstance()
        val work = Pending(Purpose.DOWNLOAD, token::cancel)
        try {
            api.startDownloadBatch(items, token,
                MegaTransfer.COLLISION_CHECK_FINGERPRINT, MegaTransfer.COLLISION_RESOLUTION_NEW_WITH_N,
                cancellationListener(token, work, onEnd = onEnd))
        } catch (e: Exception) {
            work.done()
            throw e
        }
        onActive?.invoke()
    }

    /** Downloads one node to an exact private cache path. */
    suspend fun downloadTo(handle: Long, target: File, purpose: String, folderLink: Boolean = false) =
        withContext(Dispatchers.IO) {
            val source = if (folderLink) mega.folderApi else api
            val node = source.getNodeByHandle(handle) ?: throw MegaException(MegaError.API_ENOENT, "Item not found")
            downloadNodeTo(source, node, target, purpose)
        }

    /** Public nodes are copied by the SDK and need not be present in the account tree. */
    suspend fun downloadPublicNodeTo(node: MegaNode, target: File, purpose: String) = withContext(Dispatchers.IO) {
        downloadNodeTo(api, node, target, purpose)
    }

    private fun downloadNodeTo(source: MegaApiJava, node: MegaNode, target: File, purpose: String) {
        check(accepting) { "The session has ended" }
        val parent = target.parentFile ?: throw IOException("Invalid download destination")
        parent.ensureDirectory()
        val path = target.absolutePath
        val token = MegaCancelToken.createInstance()
        if (synchronized(lock) { targets.putIfAbsent(path, token) } != null) throw AlreadyPreparingException()
        val work = Pending(purpose, token::cancel)
        try {
            VerifiedFiles.forget(target)
            source.startDownload(node, parent.absolutePath + File.separator, target.name, purpose, true, token,
                MegaTransfer.COLLISION_CHECK_ASSUMEDIFFERENT, MegaTransfer.COLLISION_RESOLUTION_OVERWRITE,
                cancellationListener(token, work, target = path))
        } catch (e: Exception) {
            work.done()
            synchronized(lock) { targets.remove(path, token) }
            throw e
        }
        onActive?.invoke()
    }

    /**
     * Uploads local files or folders into [parent]. A folder uploads with all its contents. Other
     * uploads get a free name, so that they keep the existing items even if the account has file
     * versioning disabled. With [exactName], a file replaces the file of that name (a Save in the
     * text editor), and a folder continues in the folder of that name (a Retry).
     */
    suspend fun upload(
        sources: List<LocalSource>, parent: Long, purpose: String = Purpose.UPLOAD, startFirst: Boolean = false,
        exactName: Boolean = Purpose.of(purpose) == Purpose.EDIT,
    ) =
        withContext(Dispatchers.IO) {
            check(accepting) { "The session has ended" }
            val node = api.getNodeByHandle(parent) ?: throw MegaException(MegaError.API_ENOENT, "Folder not found")
            if (!node.isFolder) throw IOException("Upload destination is not a folder")
            if (api.isInRubbish(node)) throw MegaException(MegaError.API_ENOENT, "Folder not found")
            sources.forEach { s ->
                val file = File(s.path)
                if (!s.isContentUri && (!file.exists() || !file.canRead())) throw IOException("Cannot read upload source: ${s.name}")
            }
            for (s in sources) {
                ensureActive()
                val name = uploadGate.withLock {
                    val free = if (exactName) s.name else availableName(pathComponent(s.name), File(s.path).isDirectory) { isNameTaken(node, it) }
                    synchronized(lock) { reservedNames += parent to free }
                    free
                }
                val reservation = parent to name
                val options = MegaUploadOptions().apply {
                    setAppData(if (s.temporary && !purpose.endsWith(Purpose.TEMP_SUFFIX)) purpose + Purpose.TEMP_SUFFIX else purpose)
                    // The SDK deletes temporary sources on failure and cancellation too. Keep
                    // them for Retry, and remove private copies on confirmed completion above.
                    setIsSourceTemporary(false)
                    setStartFirst(startFirst)
                    setFileName(name)
                }
                val token = MegaCancelToken.createInstance()
                val work = Pending(purpose, token::cancel)
                try {
                    api.startUpload(s.path, node, token, options, cancellationListener(token, work, reservation))
                } catch (e: Exception) {
                    work.done()
                    synchronized(lock) { reservedNames.remove(reservation) }
                    throw e
                }
            }
            if (sources.isNotEmpty()) onActive?.invoke()
        }

    /** An upload in the queue has no cloud node yet, also one that the SDK resumed from an earlier process. */
    private fun isNameTaken(parent: MegaNode, name: String): Boolean = synchronized(lock) {
        parent.handle to name in reservedNames || records.values.any {
            it.item.direction == Direction.UPLOAD && it.item.parentHandle == parent.handle && it.item.name == name
        }
    } || api.getChildNode(parent, name) != null

    fun pauseAll(pause: Boolean) {
        scope.launch(Dispatchers.IO) {
            catching {
                api.await { pauseTransfers(pause, it) }
                onPaused?.invoke(pause)
            }.onFailure { onError?.invoke(res.userMessage(it)) }
            catching { mega.folderApiIfStarted?.await { pauseTransfers(pause, it) } }.onFailure { onError?.invoke(res.userMessage(it)) }
            markDirty()
            if (!pause && !isIdleNow) onActive?.invoke()
        }
    }

    private fun owner(tag: Int): Pair<MegaApiJava, Int> = if (tag >= 0) api to tag else mega.folderApi to -tag

    fun pause(tag: Int, pause: Boolean) {
        val (a, t) = owner(tag)
        scope.launch(Dispatchers.IO) {
            catching { a.await { pauseTransferByTag(t, pause, it) } }.onFailure { onError?.invoke(res.userMessage(it)) }
            markDirty()
            if (!pause) onActive?.invoke()
        }
    }

    fun cancel(tag: Int) {
        synchronized(lock) { tokens[tag] }?.let { it.cancel(); return }
        val (a, t) = owner(tag)
        a.cancelTransferByTag(t)
    }

    /** Cancels the download into [localPath] (see [downloadTo]), also when the SDK has not started it yet. */
    fun cancelDownloadTo(localPath: String) {
        synchronized(lock) { targets[localPath] }?.cancel()
    }

    /** Cancels the uploads started for [purpose]: camera uploads stop when their work stops (Wi-Fi lost, not charging). */
    fun cancelUploads(purpose: String) = cancelWhere { Purpose.of(it) == purpose }

    /** Cancels the uploads for [purpose] in the SDK queue whose local path matches, also those resumed from an earlier process. */
    fun cancelUploads(purpose: String, path: (String) -> Boolean) {
        api.getTransfers(MegaTransfer.TYPE_UPLOAD)?.filter { Purpose.of(it.appData) == purpose && path(it.path.orEmpty()) }
            ?.forEach { cancel(key(api, it.tag)) }
    }

    fun cancelPurposePrefix(prefix: String) = cancelWhere { it.startsWith(prefix) }

    /** Cancels the pending work and the transfers with an appData that [matches]. */
    private fun cancelWhere(matches: (String) -> Boolean) {
        // The pending work first: it can move into the queue, and a copy for an upload can start one.
        synchronized(lock) { pending.filter { matches(it.appData) } }.forEach { it.cancel() }
        synchronized(lock) { records.filterValues { matches(it.item.appData) }.keys.toList() }.forEach(::cancel)
    }

    /** Local paths of the uploads in the queue. */
    fun uploadingPaths(): Set<String> = api.getTransfers(MegaTransfer.TYPE_UPLOAD)?.mapNotNullTo(HashSet()) { it.path }.orEmpty()

    /** The file downloads in the SDK queue, also those resumed from an earlier process. */
    fun queuedDownloads(): List<TransferItem> =
        api.getTransfers(MegaTransfer.TYPE_DOWNLOAD)?.map { it.toItem(key(api, it.tag)) }.orEmpty()

    /** Counts the calls of [cancelAll]: work that queues uploads in steps ends then. */
    @Volatile var cancelAllCount = 0
        private set

    fun cancelAll() {
        synchronized(lock) { cancelAllCount++ }
        cancelWhere { true }
        synchronized(lock) { batches.toList() }.forEach(::cancel)
    }

    /**
     * Cancel tokens avoid the SDK's documented deadlock during folder enumeration. [work] ends
     * when the transfer is in the queue that the transfer job watches, or when it ends. The end of
     * the transfer also frees its [reservation] or its [target] path, and calls [onEnd].
     */
    private fun cancellationListener(
        token: MegaCancelToken, work: Pending, reservation: Pair<Long, String>? = null, target: String? = null, onEnd: (() -> Unit)? = null,
    ) = object : MegaTransferListenerInterface {
        // The sink gets each callback before this listener, and it removes the token.
        override fun onTransferStart(api: MegaApiJava, transfer: MegaTransfer) {
            synchronized(lock) { if (accepting) tokens[key(api, transfer.tag)] = token }
            work.done()
        }
        override fun onTransferFinish(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {
            synchronized(lock) {
                if (reservation != null) reservedNames.remove(reservation)
                if (target != null) targets.remove(target, token)
            }
            work.done()
            onEnd?.invoke()
        }
        override fun onTransferUpdate(api: MegaApiJava, transfer: MegaTransfer) {}
        override fun onTransferTemporaryError(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {}
        override fun onTransferData(api: MegaApiJava, transfer: MegaTransfer, buffer: ByteArray) = false
        /** The SDK reports the files that it finds in a folder only here, not to the global listeners. */
        override fun onFolderTransferUpdate(api: MegaApiJava, transfer: MegaTransfer, stage: Int, folderCount: Long,
            createdFolderCount: Long, fileCount: Long, currentFolder: String?, currentFileLeafName: String?) =
            sink.onFolderTransferUpdate(api, transfer, stage, folderCount, createdFolderCount, fileCount, currentFolder, currentFileLeafName)
    }

    fun moveToFirst(tag: Int) {
        val (a, t) = owner(tag)
        a.moveTransferToFirstByTag(t)
        synchronized(lock) { records.remove(tag)?.let { records.putFirst(tag, it) } }
        markDirty()
    }

    /**
     * Starts a failed or cancelled transfer again. Returns false, and keeps the item in the list,
     * when it cannot start: the node is not in the account (link downloads), the source file of
     * an upload is gone, or the target folder is gone or in the Rubbish bin.
     */
    suspend fun retry(item: TransferItem): Boolean {
        val key = item.tag to item.finishedAt
        if (!synchronized(lock) { retrying.add(key) }) return true
        var started = false
        try {
            started = startRetry(item)
            return started
        } finally {
            if (!started) synchronized(lock) { retrying.remove(key) }
        }
    }

    private suspend fun startRetry(item: TransferItem): Boolean {
        if (item.tag < 0 || !item.canRetry) return false
        val ready = withContext(Dispatchers.IO) {
            if (item.direction == Direction.DOWNLOAD) {
                File(item.localPath).parentFile != null && api.getNodeByHandle(item.nodeHandle) != null
            } else {
                (isContentUri(item.localPath) || File(item.localPath).exists()) &&
                    api.getNodeByHandle(item.parentHandle)?.let { !api.isInRubbish(it) } == true
            }
        }
        if (!ready) return false
        if (item.direction == Direction.DOWNLOAD && item.purpose == Purpose.OFFLINE) {
            val retry = retryOffline ?: return false
            val handle = item.appData.substringAfter(':', "").substringBefore(':').toLongOrNull() ?: item.nodeHandle
            retry(handle)
            removeFromHistory(item)
            return true
        }
        if (item.purpose == Purpose.OPEN || item.purpose == Purpose.SHARE) {
            val retry = retryOpen ?: return false
            retry(item)
        } else if (item.direction == Direction.DOWNLOAD) {
            download(listOf(item.nodeHandle), File(item.localPath).parentFile!!, item.purpose.ifEmpty { Purpose.DOWNLOAD })
        } else {
            // The first try can have made the folder and some of its files.
            upload(listOf(LocalSource(item.localPath, item.name, item.appData.endsWith(Purpose.TEMP_SUFFIX))), item.parentHandle, item.appData,
                exactName = item.isFolder)
        }
        removeFromHistory(item)
        return true
    }

    fun removeFromHistory(item: TransferItem) {
        synchronized(lock) { finished.removeAll { it.tag == item.tag && it.finishedAt == item.finishedAt } }
        markDirty()
    }

    fun clearHistory() {
        synchronized(lock) { finished.clear() }
        markDirty()
    }

    fun beginSession() {
        synchronized(lock) { accepting = true }
        // The state also shows a pause that the session starts with.
        markDirty()
    }

    fun endSession() {
        synchronized(lock) {
            accepting = false
            epoch++
        }
        _resumed.value = false
        cancelAll()
        synchronized(lock) {
            pending.clear(); records.clear(); finished.clear(); batches.clear(); targets.clear(); reservedNames.clear(); retrying.clear(); tokens.clear()
            _state.value = TransfersState()
        }
    }

    private companion object {
        /** Copies in the cache that a viewer or another app waits for. */
        val CACHE_COPIES = setOf(Purpose.PREVIEW, Purpose.OPEN, Purpose.SHARE)
        const val TICK_MS = 250L
        const val MAX_HISTORY = 300
    }
}
