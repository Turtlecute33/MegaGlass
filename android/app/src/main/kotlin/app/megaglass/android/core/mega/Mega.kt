package app.megaglass.android.core.mega

import android.content.Context
import android.os.Environment
import androidx.compose.runtime.Immutable
import app.megaglass.android.BuildConfig
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.invalidationEmitter
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import mega.privacy.android.data.filewrapper.FileWrapper
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaContactRequest
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaEvent
import nz.mega.sdk.MegaFileServiceReclaimOptions
import nz.mega.sdk.MegaGlassApi
import nz.mega.sdk.MegaListenerInterface
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaRequest
import nz.mega.sdk.MegaRequestListenerInterface
import nz.mega.sdk.MegaSet
import nz.mega.sdk.MegaSetElement
import nz.mega.sdk.MegaSync
import nz.mega.sdk.MegaSyncStats
import nz.mega.sdk.MegaTransfer
import nz.mega.sdk.MegaTransferListenerInterface
import nz.mega.sdk.MegaUser
import nz.mega.sdk.MegaUserAlert
import java.io.File
import java.lang.ref.Reference
import java.util.UUID
import java.util.concurrent.Executors
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/**
 * A failed SDK request. [code] is a MegaError.API_* value. [syncError] is a MegaSync error
 * (0 for none) that tells why a sync request failed. [fromSdk] is true when the message is the
 * SDK error text, which is not for users (see userMessage).
 */
class MegaException(
    val code: Int,
    message: String,
    val syncError: Int = 0,
    val fromSdk: Boolean = false,
) : Exception(message)

/** Nodes changed. [all] means that the whole tree may have changed (for example after a reload). */
class NodeChange(
    val handles: Set<Long>,
    val parents: Set<Long>,
    val all: Boolean,
    /** Nodes with a new name or in a new folder: the path of the nodes below them changed too. */
    val relocated: Set<Long> = emptySet(),
    /** Nodes whose thumbnail or preview changed. */
    val imagesChanged: Set<Long> = emptySet(),
) {
    fun touches(handle: Long) = all || handle in handles || handle in parents
}

/** What a sync does now. */
@Immutable
data class SyncActivity(val scanning: Boolean, val syncing: Boolean, val uploads: Int, val downloads: Int)

/**
 * Owns the MEGA SDK instance and turns its listener callbacks into flows and suspend calls.
 * SDK callbacks arrive on the SDK thread (see MegaGlassApi), so listeners only emit and return.
 */
class Mega(context: Context) {
    private val callbackScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    /** Public folder login/logout must be serialized across retained navigation entries. */
    val folderSessionLock = Mutex()
    val folderOwner = MutableStateFlow(0L)
    val publicSetLock = Mutex()
    var publicSetOwner = 0L

    // The SDK adds " (Android) MegaClient/<SDK version>/64" (patches/mega-sdk-user-agent.patch). No
    // device model, OS version, kernel release or CPU architecture: the same on every device.
    private val userAgent = "MegaGlass/${BuildConfig.VERSION_NAME} (Android)"
    private val baseDir = File(context.filesDir, "mega").apply { mkdirs() }
    private val folderDir = File(context.cacheDir, "mega-folder")
    /** Decrypted copies of folder-link files: the images of MegaImages and the viewer copies of PreviewCache. */
    private val folderCopies = listOf(File(context.cacheDir, "images/links"), File(context.cacheDir, "preview/links"))
    private val packageName = context.packageName

    val api: MegaGlassApi = MegaGlassApi(APP_KEY, userAgent, baseDir.absolutePath + File.separator).also(::reclaimPlayedMedia)

    private val folderApiInstance = lazy {
        folderDir.mkdirs()
        MegaGlassApi(APP_KEY, userAgent, folderDir.absolutePath + File.separator).also {
            reclaimPlayedMedia(it)
            it.addTransferListener(transferForwarder)
        }
    }

    /**
     * A second instance for public folder links, so that browsing one does not touch the account.
     * Its transfers go to the same [transferSink]; TransferManager tells them apart by the api.
     */
    val folderApi: MegaGlassApi by folderApiInstance

    /** [folderApi] when a folder link was open in this process. Does not start it. */
    val folderApiIfStarted: MegaGlassApi? get() = if (folderApiInstance.isInitialized()) folderApi else null

    private val transferForwarder = object : MegaTransferListenerInterface {
        override fun onTransferStart(api: MegaApiJava, transfer: MegaTransfer) {
            transferSink?.onTransferStart(api, transfer)
        }
        override fun onTransferFinish(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {
            transferSink?.onTransferFinish(api, transfer, e)
        }
        override fun onTransferUpdate(api: MegaApiJava, transfer: MegaTransfer) {
            transferSink?.onTransferUpdate(api, transfer)
        }
        override fun onTransferTemporaryError(api: MegaApiJava, transfer: MegaTransfer, e: MegaError) {
            transferSink?.onTransferTemporaryError(api, transfer, e)
        }
        override fun onTransferData(api: MegaApiJava, transfer: MegaTransfer, buffer: ByteArray) = false
        override fun onFolderTransferUpdate(
            api: MegaApiJava, transfer: MegaTransfer, stage: Int, folderCount: Long,
            createdFolderCount: Long, fileCount: Long, currentFolder: String?, currentFileLeafName: String?,
        ) {
            transferSink?.onFolderTransferUpdate(
                api, transfer, stage, folderCount, createdFolderCount, fileCount, currentFolder, currentFileLeafName,
            )
        }
    }

    private val _nodes = MutableSharedFlow<NodeChange>(extraBufferCapacity = 64)
    val nodes: SharedFlow<NodeChange> = _nodes
    private val emitNodes = invalidationEmitter(callbackScope, _nodes) { merged, dropped ->
        NodeChange(emptySet(), emptySet(), all = true, imagesChanged = merged?.imagesChanged.orEmpty() + dropped.imagesChanged)
    }

    private val _account = MutableSharedFlow<Unit>(extraBufferCapacity = 8)
    val account: SharedFlow<Unit> = _account

    private val _users = MutableSharedFlow<List<Long>>(extraBufferCapacity = 16)
    /** Handles of users whose data changed (contacts or the own user). */
    val users: SharedFlow<List<Long>> = _users
    private val emitUsers = invalidationEmitter(callbackScope, _users) { _, _ -> emptyList() }

    private val _alerts = MutableSharedFlow<Unit>(extraBufferCapacity = 8)
    val alerts: SharedFlow<Unit> = _alerts

    private val _contactRequests = MutableSharedFlow<Unit>(extraBufferCapacity = 8)
    val contactRequests: SharedFlow<Unit> = _contactRequests

    private val _sets = MutableSharedFlow<Unit>(extraBufferCapacity = 16)
    /** Albums (sets) or their elements changed. */
    val sets: SharedFlow<Unit> = _sets

    private val _syncs = MutableSharedFlow<Unit>(extraBufferCapacity = 16)
    /** The list of syncs, the state of one, or the "stalled" state changed. */
    val syncs: SharedFlow<Unit> = _syncs

    private val _syncActivity = MutableStateFlow<Map<Long, SyncActivity>>(emptyMap())
    /** The last activity of each running sync, by backup ID. A sync that did not report yet since its start has none. */
    val syncActivity: StateFlow<Map<Long, SyncActivity>> = _syncActivity

    private val _events = MutableSharedFlow<MegaEvent>(extraBufferCapacity = 32)
    val events: SharedFlow<MegaEvent> = _events

    private val _sessionEnded = MutableSharedFlow<Unit>(extraBufferCapacity = 4)
    /** The session was closed on the server (killed from another device, password changed, ...). */
    val sessionEnded: SharedFlow<Unit> = _sessionEnded

    private val _sdkLoggedOut = MutableSharedFlow<Int>(extraBufferCapacity = 4)
    /**
     * The SDK logged out on this device after an error, for example API_ESSL when the network
     * intercepts the connection. The value is the MegaError code. The session is still valid.
     */
    val sdkLoggedOut: SharedFlow<Int> = _sdkLoggedOut

    /** Set when syncs were paused because all-files access is missing. The app shows a notice and resets it. */
    val syncsPausedForAccess = MutableStateFlow(false)

    /**
     * Receives every transfer callback on the SDK thread. Set by TransferManager.
     * A direct callback (not a flow) so that no start or finish event can be dropped.
     */
    @Volatile
    var transferSink: MegaTransferListenerInterface? = null

    /** One listener for everything: every registration copies each object it receives. */
    private val listener = object : MegaListenerInterface, MegaTransferListenerInterface by transferForwarder {
        override fun onRequestStart(api: MegaApiJava, request: MegaRequest) {}
        override fun onRequestUpdate(api: MegaApiJava, request: MegaRequest) {}
        override fun onRequestFinish(api: MegaApiJava, request: MegaRequest, e: MegaError) {
            // A logout that the SDK starts by itself has the error that caused it; the app's own has none.
            val cause = if (request.type == MegaRequest.TYPE_LOGOUT) request.paramType else MegaError.API_OK
            when {
                e.errorCode == MegaError.API_ESID || cause == MegaError.API_ESID -> _sessionEnded.tryEmit(Unit)
                // A blocked account shows through EVENT_ACCOUNT_BLOCKED.
                cause != MegaError.API_OK && cause != MegaError.API_EBLOCKED -> _sdkLoggedOut.tryEmit(cause)
            }
        }
        override fun onRequestTemporaryError(api: MegaApiJava, request: MegaRequest, e: MegaError) {}

        override fun onUsersUpdate(api: MegaApiJava, users: ArrayList<MegaUser>?) {
            emitUsers(users?.map { it.handle }.orEmpty())
        }

        override fun onUserAlertsUpdate(api: MegaApiJava, userAlerts: ArrayList<MegaUserAlert>?) {
            _alerts.tryEmit(Unit)
        }

        override fun onNodesUpdate(api: MegaApiJava, nodeList: ArrayList<MegaNode>?) {
            if (nodeList == null) {
                emitNodes(NodeChange(emptySet(), emptySet(), all = true))
                return
            }
            val handles = HashSet<Long>(nodeList.size)
            val parents = HashSet<Long>()
            val relocated = HashSet<Long>()
            val images = HashSet<Long>()
            for (n in nodeList) {
                handles += n.handle
                parents += n.parentHandle
                if (n.hasChanged((MegaNode.CHANGE_TYPE_NAME or MegaNode.CHANGE_TYPE_PARENT).toLong())) relocated += n.handle
                if (n.hasChanged(MegaNode.CHANGE_TYPE_FILE_ATTRIBUTES.toLong())) images += n.handle
            }
            emitNodes(NodeChange(handles, parents, all = false, relocated = relocated, imagesChanged = images))
        }

        override fun onAccountUpdate(api: MegaApiJava) {
            _account.tryEmit(Unit)
        }

        override fun onContactRequestsUpdate(api: MegaApiJava, requests: ArrayList<MegaContactRequest>?) {
            _contactRequests.tryEmit(Unit)
        }

        override fun onEvent(api: MegaApiJava, event: MegaEvent?) {
            // Only the events the app reads, so frequent network-activity events cannot fill the buffer.
            if (event != null && event.type in USED_EVENTS) _events.tryEmit(event)
        }

        override fun onSetsUpdate(api: MegaApiJava, sets: ArrayList<MegaSet>?) {
            _sets.tryEmit(Unit)
        }

        override fun onSetElementsUpdate(api: MegaApiJava, elements: ArrayList<MegaSetElement>?) {
            _sets.tryEmit(Unit)
        }

        override fun onSyncDeleted(api: MegaApiJava, sync: MegaSync) {
            _syncActivity.update { it - sync.backupId }
            _syncs.tryEmit(Unit)
        }

        override fun onSyncStatsUpdated(api: MegaApiJava, syncStats: MegaSyncStats) {
            val activity = SyncActivity(syncStats.isScanning, syncStats.isSyncing, syncStats.uploadCount, syncStats.downloadCount)
            _syncActivity.update { it + (syncStats.backupId to activity) }
        }

        override fun onSyncStateChanged(api: MegaApiJava, sync: MegaSync) {
            holdSync(sync)
            if (sync.runState != MegaSync.SyncRunningState.RUNSTATE_RUNNING.swigValue()) _syncActivity.update { it - sync.backupId }
            _syncs.tryEmit(Unit)
        }

        /** Not forwarded by the SDK bridge: see [syncListener]. */
        override fun onGlobalSyncStateChanged(api: MegaApiJava) {}
    }

    private val syncListener = object : MegaGlassApi.SyncListener {
        // Saved syncs come here before the SDK resumes them.
        override fun onSyncAdded(sync: MegaSync) {
            holdSync(sync)
            _syncs.tryEmit(Unit)
        }

        override fun onGlobalSyncStateChanged() {
            _syncs.tryEmit(Unit)
        }
    }

    init {
        MegaApiJava.setLogLevel(MegaApiJava.LOG_LEVEL_ERROR)
        api.addListener(listener)
        api.setSyncListener(syncListener)
    }

    /** True when a sync of [localPath] needs all-files access: the folder is in shared storage. */
    fun needsAllFilesAccess(localPath: String?): Boolean = FileWrapper.isSharedStorage(localPath, packageName)

    /**
     * Without all-files access, Android shows the folders of shared storage but hides most of
     * their files. A two-way sync would take these files as deleted and remove them from the
     * cloud, so it stays paused until the user gives access again and resumes it.
     */
    private fun holdSync(sync: MegaSync) {
        val state = sync.runState
        if (state == MegaSync.SyncRunningState.RUNSTATE_SUSPENDED.swigValue() ||
            state == MegaSync.SyncRunningState.RUNSTATE_DISABLED.swigValue()) return
        if (!needsAllFilesAccess(sync.localFolder) || Environment.isExternalStorageManager()) return
        api.pauseSync(sync.backupId)
        syncsPausedForAccess.value = true
    }

    fun hasSyncs(): Boolean = api.syncs.keepAlive { it.size() > 0 }

    /** Pauses the syncs that need all-files access when it is missing. Call when the app comes to the front. */
    fun holdSyncsWithoutAccess() {
        if (Environment.isExternalStorageManager()) return
        api.syncs.keepAlive { list -> (0 until list.size()).forEach { holdSync(list.get(it)) } }
    }

    /**
     * Gives the SDK a random device ID in place of a hash of ANDROID_ID (MEGAGLASS-PRIV-001). The
     * file is in [baseDir], so [clearCaches] deletes it at logout and the next login gets a new ID.
     * Call before each login or session resume, off the main thread.
     */
    fun useDeviceId() {
        val file = File(baseDir, DEVICE_ID_FILE)
        val id = catching { file.readText().trim() }.getOrNull()?.takeIf { it.isNotEmpty() }
            ?: UUID.randomUUID().toString().also { id -> catching { file.writeText(id) } }
        api.setStatsId(id)
    }

    /**
     * Removes the SDK caches after a logout. A logout on this device only keeps the node cache,
     * which has the names of all files, and the caches of the public folders that were open.
     */
    suspend fun clearCaches() {
        // Before the lock: an open folder link sees the new owner and stops its load, which can
        // hold the lock for a long time (a large link or no network).
        folderOwner.update { it + 1 }
        folderSessionLock.withLock { if (!endFolderSession()) clearFolderCache() }
        _syncActivity.value = emptyMap()
        baseDir.listFiles()?.forEach { it.deleteRecursively() }
    }

    /** Ends the folder link of [owner], if no other folder link took over since. */
    suspend fun closeFolder(owner: Long) {
        folderSessionLock.withLock { if (folderOwner.value == owner) endFolderSession() }
    }

    /**
     * Logs [folderApi] out and deletes its files. False when the logout did not end in time: the
     * files stay, because the SDK can still use them. Call only with [folderSessionLock] held.
     * (isLoggedIn is always 0 for a folder link, so it cannot tell whether a link is open.)
     */
    suspend fun endFolderSession(): Boolean {
        if (folderApiInstance.isInitialized()) {
            val ended = withTimeoutOrNull(LOGOUT_TIMEOUT_MS) { catching { folderApi.await { localLogout(it) } }.isSuccess }
            if (ended != true) return false
        }
        withContext(Dispatchers.IO) { clearFolderCache() }
        return true
    }

    /**
     * Deletes the SDK files of public folder links: their node cache has the names of all files
     * in the link (MEGAGLASS-PRIV-002). Also deletes the decrypted images and previews of their
     * files ("Open with" copies stay in the open cache, which has a size limit). Call only
     * with [folderSessionLock] held and [folderApi] logged out.
     */
    private fun clearFolderCache() {
        folderDir.listFiles()?.forEach { it.deleteRecursively() }
        folderCopies.forEach { it.deleteRecursively() }
    }

    /** Removes the parts of played media that the SDK keeps on disk, also those of an open folder link. */
    suspend fun clearPlayedMedia() {
        val all = MegaFileServiceReclaimOptions.create() ?: return
        all.ageThreshold = 0
        all.reclaimThreshold = 0
        all.reclaimTarget = 0
        api.await { fileServiceReclaim(all, it) }
        if (folderApiInstance.isInitialized() && folderApi.rootNode != null) folderApi.await { fileServiceReclaim(all, it) }
    }

    /**
     * The SDK keeps the parts of streamed media on disk, in clear text, and by default it never
     * removes them. With a threshold, it removes the files that were not read for 3 days (its
     * default age). The first check comes a minute after login, not 30 minutes: also in a short session.
     */
    private fun reclaimPlayedMedia(sdk: MegaApiJava) {
        val options = sdk.fileServiceGetReclaimOptions() ?: return
        options.reclaimThreshold = 0
        options.reclaimTarget = 0
        options.delay = 60
        sdk.fileServiceSetReclaimOptions(options)
    }

    companion object {
        /** MEGA app key. Empty works; a key from mega.io/developers identifies the app to MEGA. */
        const val APP_KEY = ""
        val INVALID_HANDLE: Long = MegaApiJava.INVALID_HANDLE
        private const val LOGOUT_TIMEOUT_MS = 15_000L
        private const val DEVICE_ID_FILE = "device-id"
        private val USED_EVENTS = setOf(MegaEvent.EVENT_NODES_CURRENT, MegaEvent.EVENT_ACCOUNT_BLOCKED, MegaEvent.EVENT_FATAL_ERROR)
    }
}

/**
 * Removes the listeners of cancelled requests. This waits for the SDK lock, so it must not run
 * on the thread that cancels, which is often the main thread.
 */
private val listenerRemoval = Executors.newSingleThreadExecutor { Thread(it, "mega-listener-removal").apply { isDaemon = true } }

/**
 * Runs one SDK request and suspends until it finishes. The error can be API_OK; both objects are
 * copies, so they stay valid. [onUpdate] receives progress updates.
 */
private suspend fun MegaApiJava.request(
    onUpdate: ((MegaRequest) -> Unit)?,
    call: MegaApiJava.(MegaRequestListenerInterface) -> Unit,
): Pair<MegaError, MegaRequest> = suspendCancellableCoroutine { cont ->
    val listener = object : MegaRequestListenerInterface {
        override fun onRequestStart(api: MegaApiJava, request: MegaRequest) {}
        override fun onRequestUpdate(api: MegaApiJava, request: MegaRequest) {
            if (cont.isActive) {
                try {
                    onUpdate?.invoke(request)
                } catch (e: Exception) {
                    if (cont.isActive) cont.resumeWithException(e)
                    this@request.removeRequestListener(this)
                }
            }
        }
        override fun onRequestTemporaryError(api: MegaApiJava, request: MegaRequest, e: MegaError) {}
        override fun onRequestFinish(api: MegaApiJava, request: MegaRequest, e: MegaError) {
            if (cont.isActive) cont.resume(e to request)
        }
    }
    try {
        call(listener)
    } catch (e: Exception) {
        removeRequestListener(listener)
        if (cont.isActive) cont.resumeWithException(e)
    }
    // Registered after call: cancellation before registration must also remove the delegate.
    cont.invokeOnCancellation { listenerRemoval.execute { removeRequestListener(listener) } }
}

/**
 * Runs one SDK request and suspends until it finishes. An SDK error throws a [MegaException].
 * Usage: `api.await { listener -> createFolder(name, parent, listener) }`.
 * [onUpdate] receives progress updates (for example during fetchNodes).
 */
suspend fun MegaApiJava.await(
    onUpdate: ((MegaRequest) -> Unit)? = null,
    call: MegaApiJava.(MegaRequestListenerInterface) -> Unit,
): MegaRequest {
    val (e, request) = request(onUpdate, call)
    if (e.errorCode != MegaError.API_OK) throw MegaException(e.errorCode, e.errorString ?: "Error ${e.errorCode}", e.syncError, fromSdk = true)
    return request
}

/** Same as [await], but returns the SDK error code instead of throwing. */
suspend fun MegaApiJava.awaitResult(call: MegaApiJava.(MegaRequestListenerInterface) -> Unit): Pair<Int, MegaRequest> {
    val (e, request) = request(null, call)
    return e.errorCode to request
}

/**
 * Runs [block] while this request stays alive. The objects that a request returns (recentActions,
 * megaFolderInfo, megaSet, ...) and their items belong to the request: the SDK frees them when
 * the request object is collected, even while they are still in use.
 */
inline fun <T, R> T.keepAlive(block: (T) -> R): R =
    try {
        block(this)
    } finally {
        Reference.reachabilityFence(this)
    }
