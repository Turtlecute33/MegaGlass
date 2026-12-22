package app.megaglass.android.feature.sync

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import androidx.annotation.StringRes
import androidx.compose.runtime.Immutable
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.MegaException
import app.megaglass.android.core.mega.SyncActivity
import app.megaglass.android.core.mega.await
import app.megaglass.android.core.mega.keepAlive
import app.megaglass.android.core.storage.displayName
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.debounce
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaSync
import nz.mega.sdk.MegaSyncStall
import nz.mega.sdk.MegaSyncStall.SyncPathProblem
import java.io.File

enum class SyncRunState { RUNNING, PAUSED, LOADING, DISABLED }

@Immutable
data class SyncItem(
    val backupId: Long,
    val name: String,
    val localPath: String,
    val remoteHandle: Long,
    val remotePath: String,
    val state: SyncRunState,
    /** Readable SDK error, or null when the sync has no error. */
    val error: String?,
    /** The local folder is in shared storage: the sync must not run without all-files access. */
    val needsAccess: Boolean,
)

@Immutable
data class StallItem(@StringRes val text: Int, val localPaths: List<String>, val cloudPaths: List<String>)

data class SyncsState(
    val syncs: List<SyncItem>? = null,
    val stalled: Boolean = false,
    /** Some syncs are paused because all-files access is missing. */
    val accessMissing: Boolean = false,
)

/** Two-way syncs of this device. The SDK runs them while the app process is alive. */
class SyncViewModel : ViewModel() {

    private val graph = MegaGlassApp.graph
    private val api get() = graph.mega.api

    private val _state = MutableStateFlow(SyncsState())
    val state: StateFlow<SyncsState> = _state.asStateFlow()
    val activity: StateFlow<Map<Long, SyncActivity>> get() = graph.mega.syncActivity
    private var loadJob: Job? = null

    init {
        load()
        viewModelScope.launch { graph.mega.syncs.debounce(300).collect { load() } }
    }

    fun load() {
        loadJob?.cancel()
        loadJob = viewModelScope.launch {
            val (items, stalled) = withContext(Dispatchers.IO) {
                val list = api.syncs
                list.keepAlive { (0 until it.size()).map { i -> it.get(i).toItem() } } to api.isSyncStalled
            }
            val accessMissing = !graph.files.hasAllFilesAccess && items.any { it.needsAccess }
            _state.value = SyncsState(items, stalled, accessMissing)
        }
    }

    private fun MegaSync.toItem(): SyncItem {
        val run = runState
        return SyncItem(
            backupId = backupId,
            name = name ?: File(localFolder.orEmpty()).name,
            localPath = localFolder.orEmpty(),
            remoteHandle = megaHandle,
            // Shared folders in the path have names that others chose.
            remotePath = displayName(api.getNodePathByHandle(megaHandle) ?: lastKnownMegaFolder.orEmpty()),
            state = when (run) {
                MegaSync.SyncRunningState.RUNSTATE_RUNNING.swigValue() -> SyncRunState.RUNNING
                MegaSync.SyncRunningState.RUNSTATE_SUSPENDED.swigValue() -> SyncRunState.PAUSED
                MegaSync.SyncRunningState.RUNSTATE_PENDING.swigValue(),
                MegaSync.SyncRunningState.RUNSTATE_LOADING.swigValue() -> SyncRunState.LOADING
                else -> SyncRunState.DISABLED
            },
            error = if (error != 0) MegaSync.getMegaSyncErrorCode(error) else null,
            needsAccess = graph.mega.needsAllFilesAccess(localFolder),
        )
    }

    private val busy = mutableSetOf<Long>()

    fun pause(item: SyncItem) = act(item) { api.await { graph.mega.api.setSyncState(item.backupId, MegaSync.SyncRunningState.RUNSTATE_SUSPENDED, it) } }

    fun resume(item: SyncItem) {
        // Without all-files access the sync would see hidden files as deleted (see Mega.holdSyncsWithoutAccess).
        if (item.needsAccess && !graph.files.hasAllFilesAccess) {
            graph.messenger.show(graph.context.getString(R.string.sync_needs_access))
            return
        }
        act(item) { api.await { graph.mega.api.setSyncState(item.backupId, MegaSync.SyncRunningState.RUNSTATE_RUNNING, it) } }
    }

    fun remove(item: SyncItem) = act(item) { api.await { graph.mega.api.removeSync(item.backupId, it) } }

    private fun act(item: SyncItem, block: suspend () -> Unit) {
        if (!busy.add(item.backupId)) return
        viewModelScope.launch {
            try {
                catching { withContext(Dispatchers.IO) { block() } }
                    .onFailure { graph.messenger.show(it.syncMessage()) }
                load()
            } finally {
                busy.remove(item.backupId)
            }
        }
    }

    /** Adds a two-way sync between a local folder and a cloud folder. Returns an error text or null. */
    suspend fun add(localPath: String, remoteHandle: Long, name: String): String? = catching {
        withContext(Dispatchers.IO) {
            api.await { syncFolder(MegaSync.SyncType.TYPE_TWOWAY, localPath, name, remoteHandle, null, it) }
        }
    }.fold(onSuccess = { load(); null }, onFailure = { load(); it.syncMessage() })

    /** The sync reason of a failed sync request (for example "Active sync below path"), else the text of the error. */
    private fun Throwable.syncMessage(): String =
        (this as? MegaException)?.syncError?.takeIf { it != 0 }?.let(MegaSync::getMegaSyncErrorCode) ?: graph.context.resources.userMessage(this)

    /** Items that the sync cannot resolve alone (name clashes, permissions, ...). */
    suspend fun stalls(): List<StallItem> = withContext(Dispatchers.IO) {
        val request = catching { api.await { requestMegaSyncStallList(it) } }.getOrNull()
            ?: return@withContext emptyList()
        request.keepAlive { r ->
            val list = r.megaSyncStallList ?: return@keepAlive emptyList()
            (0 until list.size()).map { i ->
                val s = list.get(i)
                val problems = listOf(false, true).flatMap { cloud ->
                    (0 until s.pathCount(cloud).toInt()).map { SyncPathProblem.swigToEnum(s.pathProblem(cloud, it)) }
                }
                StallItem(stallText(s.reason(), problems), s.paths(cloud = false), s.paths(cloud = true))
            }
        }
    }

    /** A move has two paths on a side; each of them can be empty. */
    private fun MegaSyncStall.paths(cloud: Boolean): List<String> =
        (0 until pathCount(cloud).toInt()).map { displayName(path(cloud, it).orEmpty()) }.filter { it.isNotEmpty() }
}
