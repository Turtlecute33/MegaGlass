package app.megaglass.android.core.camera

import app.megaglass.android.core.util.catching

import android.Manifest
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.BatteryManager
import android.provider.MediaStore
import androidx.annotation.StringRes
import androidx.compose.runtime.Immutable
import androidx.core.content.edit
import androidx.work.Constraints
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequest
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.OutOfQuotaPolicy
import androidx.work.PeriodicWorkRequestBuilder
import androidx.work.WorkInfo
import androidx.work.WorkManager
import androidx.work.workDataOf
import app.megaglass.android.AppGraph
import app.megaglass.android.R
import app.megaglass.android.core.mega.Mega
import app.megaglass.android.core.mega.MegaException
import app.megaglass.android.core.mega.SessionState
import app.megaglass.android.core.mega.await
import app.megaglass.android.core.mega.awaitResult
import app.megaglass.android.core.storage.AppSettings
import app.megaglass.android.core.transfers.Direction
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferItem
import app.megaglass.android.core.transfers.TransferStatus
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.conflate
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.distinctUntilChangedBy
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.sync.Mutex
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaShare
import java.time.Duration
import java.util.concurrent.TimeUnit

/** What camera uploads are doing now. */
@Immutable
sealed interface CuStatus {
    data object Off : CuStatus
    data object NeedsPermission : CuStatus
    /** No run is active. [lastRun] is the time of the last complete run; [pending]: there is media that is not uploaded yet. */
    data class Idle(val lastRun: Long, val pending: Boolean) : CuStatus
    data object Scanning : CuStatus
    data class Uploading(val done: Int, val total: Int) : CuStatus
    data class Failed(val message: String) : CuStatus
}

/** What must change before an upload can start. */
enum class CuWait(@StringRes val text: Int) {
    NETWORK(R.string.cu_waiting_network),
    WIFI(R.string.cu_waiting_wifi),
    CHARGING(R.string.cu_waiting_charging),
}

/**
 * Schedules the camera uploads and keeps their status. Only one work uploads:
 * [CameraUploadWorker]. It starts on demand ("Upload now") and from [CameraUploadTrigger], which
 * runs soon after new photos or videos appear (MediaStore content trigger), and every 6 hours as a
 * safety net (MEGAGLASS-PERF-001). The two are separate works, because a work with a content
 * trigger also waits for the next new media when it runs again after a retry or a stop.
 */
object CameraUploads {

    private const val PERIODIC = "cu-periodic"
    private const val TRIGGER = "cu-trigger"
    private const val UPLOAD = "cu-now"
    internal const val KEY_TRIGGERED = "triggered"

    private val _status = MutableStateFlow<CuStatus>(CuStatus.Off)
    val status: StateFlow<CuStatus> = _status.asStateFlow()

    /** Held by the active run. A run that was replaced can still end when the next one starts. */
    internal val running = Mutex()

    /** The queue can have uploads that no run watches: from an earlier process, paused, or left by a run that stopped. */
    @Volatile internal var unwatched = true

    private val permissionChecks = MutableStateFlow(0)

    /** Call when the media permission can have changed: Android does not report it. */
    fun checkPermission() = permissionChecks.update { it + 1 }

    internal fun setStatus(status: CuStatus) {
        _status.value = status
    }

    /** Sets the status for the time without an active run. */
    internal fun rest(context: Context, s: AppSettings, failure: String? = null) {
        val prefs = CuPrefs(context)
        _status.value = when {
            !s.cameraUploads -> CuStatus.Off
            !hasPermission(context, s.cuIncludeVideos) -> CuStatus.NeedsPermission
            failure != null -> CuStatus.Failed(failure)
            else -> CuStatus.Idle(prefs.lastRun, prefs.pending)
        }
    }

    private class Input(val settings: AppSettings, val ready: Boolean, val allowed: Boolean)

    /** Starts or stops the schedule when the settings, the session or the permission change. Call once at startup. */
    fun install(graph: AppGraph) {
        val context = graph.context
        graph.scope.launch {
            combine(graph.settings.state, graph.session.state, permissionChecks) { s, session, _ ->
                Input(s, session == SessionState.Ready, hasPermission(context, s.cuIncludeVideos))
            }
                .distinctUntilChangedBy { listOf(it.settings.cameraUploads, scheduleKey(it.settings), it.ready, it.allowed) }
                .collect { input ->
                    when {
                        !input.settings.cameraUploads -> cancel(context)
                        // Each run would start the process and log in for nothing.
                        !input.allowed -> cancelWork(context)
                        input.ready -> schedule(context, input.settings)
                    }
                    // An active run sets the status itself.
                    if (!running.isLocked) rest(context, input.settings, (_status.value as? CuStatus.Failed)?.message)
                }
        }
        val uploading = graph.transfers.state.map { state -> state.active.any { it.isCameraUpload } }.distinctUntilChanged()
        // Uploads can outlive their worker (time limit, changed settings) or run without one
        // (resumed by the SDK after a restart). They also stop when Wi-Fi or charging is lost. The check
        // runs only while camera uploads are in the queue, so an idle process has no timer
        // (MEGAGLASS-PERF-009).
        graph.scope.launch {
            combine(uploading, graph.settings.state, ::Pair).collectLatest { (active, s) ->
                if (!active) return@collectLatest
                // The redacted URI of a video keeps the path of its collection.
                if (!s.cuIncludeVideos) graph.transfers.cancelUploads(Purpose.CAMERA) { "/video/" in it }
                while (true) {
                    if (!s.cameraUploads) {
                        graph.transfers.cancelUploads(Purpose.CAMERA)
                    } else if (mustStop(context, s)) {
                        graph.transfers.cancelUploads(Purpose.CAMERA)
                        // The new work waits for Wi-Fi or the charger, and uploads the rest then.
                        uploadNew(context, s)
                    }
                    delay(POLICY_CHECK_MS)
                }
            }
        }
        // Uploads that no run watched have ended, for example after the user resumed them: a run
        // records them and looks for the rest. Not after a cancel: the same uploads would start again.
        graph.scope.launch {
            uploading.collect { active ->
                val s = graph.settings.current
                if (active || !unwatched || !s.cameraUploads) return@collect
                val last = graph.transfers.state.value.finished.firstOrNull { it.isCameraUpload }
                if (last?.status == TransferStatus.COMPLETED) uploadNew(context, s)
            }
        }
    }

    private val TransferItem.isCameraUpload get() = direction == Direction.UPLOAD && purpose == Purpose.CAMERA

    private const val POLICY_CHECK_MS = 5_000L
    private const val SAFETY_NET_HOURS = 6L

    /** What camera uploads wait for now, by the same rules as the constraints of the work; null when they can run. */
    fun waitingFor(context: Context, s: AppSettings): CuWait? {
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        return when {
            connectivity.activeNetwork == null -> CuWait.NETWORK
            s.cuWifiOnly && connectivity.isActiveNetworkMetered -> CuWait.WIFI
            s.cuRequireCharging && !isPluggedIn(context) -> CuWait.CHARGING
            else -> null
        }
    }

    /** Active uploads must end now. Without a network no upload runs, and the next network decides. */
    internal fun mustStop(context: Context, s: AppSettings) = waitingFor(context, s).let { it != null && it != CuWait.NETWORK }

    /** [waitingFor], again after each change of the network or the charger. For a visible screen only. */
    fun waiting(context: Context, s: AppSettings): Flow<CuWait?> = callbackFlow {
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val network = object : ConnectivityManager.NetworkCallback() {
            override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) { trySend(Unit) }
            override fun onLost(network: Network) { trySend(Unit) }
        }
        val power = object : BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) { trySend(Unit) }
        }
        trySend(Unit)
        connectivity.registerDefaultNetworkCallback(network)
        val actions = IntentFilter(Intent.ACTION_POWER_CONNECTED).apply { addAction(Intent.ACTION_POWER_DISCONNECTED) }
        context.registerReceiver(power, actions, Context.RECEIVER_NOT_EXPORTED)
        awaitClose {
            connectivity.unregisterNetworkCallback(network)
            context.unregisterReceiver(power)
        }
    }.conflate().map { waitingFor(context, s) }.distinctUntilChanged().flowOn(Dispatchers.Default)

    private fun isPluggedIn(context: Context) =
        context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))?.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0

    fun hasPermission(context: Context, videos: Boolean): Boolean {
        fun granted(p: String) = context.checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED
        val images = granted(Manifest.permission.READ_MEDIA_IMAGES)
        return images && (!videos || granted(Manifest.permission.READ_MEDIA_VIDEO))
    }

    private fun constraints(s: AppSettings, triggers: Boolean, batteryNotLow: Boolean = false): Constraints {
        val b = Constraints.Builder()
            .setRequiredNetworkType(if (s.cuWifiOnly) NetworkType.UNMETERED else NetworkType.CONNECTED)
            .setRequiresCharging(s.cuRequireCharging)
            .setRequiresBatteryNotLow(batteryNotLow)
        if (triggers) {
            b.addContentUriTrigger(MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL), true)
            if (s.cuIncludeVideos) b.addContentUriTrigger(MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL), true)
            b.setTriggerContentUpdateDelay(Duration.ofSeconds(10))
            b.setTriggerContentMaxDelay(Duration.ofMinutes(2))
        }
        return b.build()
    }

    /** The settings that the works and the scan depend on. The first number changes when an update changes the works. */
    private fun scheduleKey(s: AppSettings) = "2:${s.cuWifiOnly}:${s.cuRequireCharging}:${s.cuIncludeVideos}:${s.cuSince}"

    private fun schedule(context: Context, s: AppSettings) {
        // Safety net only: the trigger finds new media. Each run is a full SDK login, so it
        // runs seldom and not on a low battery (MEGAGLASS-PERF-001).
        val periodic = PeriodicWorkRequestBuilder<CameraUploadTrigger>(SAFETY_NET_HOURS, TimeUnit.HOURS)
            .setConstraints(constraints(s, triggers = false, batteryNotLow = true))
            .build()
        WorkManager.getInstance(context).enqueueUniquePeriodicWork(PERIODIC, ExistingPeriodicWorkPolicy.UPDATE, periodic)
        val prefs = CuPrefs(context)
        val key = scheduleKey(s)
        if (prefs.scheduleKey == key) {
            scheduleTrigger(context, s, ExistingWorkPolicy.KEEP)
        } else {
            scheduleTrigger(context, s, ExistingWorkPolicy.REPLACE)
            // The new trigger does not know that media waits already, and a pending upload has the old constraints.
            uploadNow(context, s)
            prefs.scheduleKey = key
        }
    }

    /** One-shot work that waits for new media. [CameraUploadTrigger] enqueues it again after each run. */
    internal fun scheduleTrigger(context: Context, s: AppSettings, policy: ExistingWorkPolicy) {
        val trigger = OneTimeWorkRequestBuilder<CameraUploadTrigger>()
            .setConstraints(constraints(s, triggers = true))
            .setInputData(workDataOf(KEY_TRIGGERED to true))
            .build()
        WorkManager.getInstance(context).enqueueUniqueWork(TRIGGER, policy, trigger)
    }

    /**
     * Runs a scan and upload now (expedited when quota allows), in place of one that waits for its
     * constraints or its retry time. The uploads of an active run continue in the new one.
     */
    fun uploadNow(context: Context, s: AppSettings) {
        WorkManager.getInstance(context).enqueueUniqueWork(UPLOAD, ExistingWorkPolicy.REPLACE, uploadRequest(s, expedited = true))
        // A failure on the screen is of an earlier run now.
        if (_status.value is CuStatus.Failed) rest(context, s)
    }

    /** Starts a scan and upload for new media. An active run continues: it looks for new media before it ends. */
    internal suspend fun uploadNew(context: Context, s: AppSettings) {
        val works = WorkManager.getInstance(context)
        if (works.getWorkInfosForUniqueWorkFlow(UPLOAD).first().any { it.state == WorkInfo.State.RUNNING }) return
        works.enqueueUniqueWork(UPLOAD, ExistingWorkPolicy.REPLACE, uploadRequest(s, expedited = false))
    }

    /** Expedited work allows only network and storage constraints: with "Charging only", build() throws. */
    internal fun uploadRequest(s: AppSettings, expedited: Boolean): OneTimeWorkRequest =
        OneTimeWorkRequestBuilder<CameraUploadWorker>()
            .setConstraints(constraints(s, triggers = false))
            .apply { if (expedited && !s.cuRequireCharging) setExpedited(OutOfQuotaPolicy.RUN_AS_NON_EXPEDITED_WORK_REQUEST) }
            .build()

    /** Stops all camera uploads work and forgets the scan state (it belongs to the account). */
    fun cancel(context: Context) {
        CuPrefs(context).reset()
        cancelWork(context)
    }

    private fun cancelWork(context: Context) {
        CuPrefs(context).scheduleKey = ""
        val wm = WorkManager.getInstance(context)
        wm.cancelUniqueWork(PERIODIC)
        wm.cancelUniqueWork(TRIGGER)
        wm.cancelUniqueWork(UPLOAD)
    }

    /**
     * The destination folder: the "camera uploads" user attribute if it points to a usable folder,
     * otherwise a "Camera uploads" folder in Cloud drive (created when missing).
     */
    suspend fun ensureFolder(mega: Mega, defaultName: String): Long? = withContext(Dispatchers.IO) {
        currentFolder(mega)?.let { return@withContext it }
        val api = mega.api
        val root = api.rootNode ?: return@withContext null
        val existing = api.getChildNode(root, defaultName)?.takeIf { it.isFolder }
        val handle = existing?.handle ?: api.await { createFolder(defaultName, root, it) }.nodeHandle
        catching { api.await { setCameraUploadsFolder(handle, it) } }
        handle
    }

    /** Saves a new destination folder in the user attribute (shared with other MEGA apps). */
    suspend fun setFolder(mega: Mega, handle: Long) = withContext(Dispatchers.IO) {
        mega.api.await { setCameraUploadsFolder(handle, it) }
        Unit
    }

    /**
     * The current destination folder, without creating one. Null when none is set or when it is not
     * usable. Throws when the attribute cannot be read: that is not the same as "not set".
     */
    suspend fun currentFolder(mega: Mega): Long? = withContext(Dispatchers.IO) {
        val (code, request) = mega.api.awaitResult { getCameraUploadsFolder(it) }
        when (code) {
            MegaError.API_OK -> usableFolder(mega.api, request.nodeHandle)?.handle
            MegaError.API_ENOENT -> null
            else -> throw MegaException(code, "Error $code", fromSdk = true)
        }
    }

    /** The folder [handle], or null when it cannot take uploads: gone, in the Rubbish bin, or a share that is read-only now. */
    internal fun usableFolder(api: MegaApiJava, handle: Long): MegaNode? =
        api.getNodeByHandle(handle)?.takeIf { it.isFolder && !api.isInRubbish(it) && api.getAccess(it) >= MegaShare.ACCESS_READWRITE }
}

/** Small private state of camera uploads: scan markers and last run. */
internal class CuPrefs(private val prefs: SharedPreferences) {

    constructor(context: Context) : this(context.getSharedPreferences("camera_uploads", Context.MODE_PRIVATE))

    /**
     * MediaStore DATE_ADDED (seconds) of the newest photo or [video] that is uploaded or skipped.
     * Videos have their own marker: runs without videos move only the one for photos.
     */
    fun marker(video: Boolean): Long = prefs.getLong(markerKey(video), 0)

    fun setMarker(video: Boolean, value: Long) = prefs.edit { putLong(markerKey(video), value) }

    private fun markerKey(video: Boolean) = if (video) "marker_videos" else "marker"

    /**
     * Prepares the scan of a run at [now] (seconds). A new [since] (the setting cuSince) starts the
     * scan again.
     */
    fun beginScan(since: Long, videos: Boolean, now: Long) {
        if (prefs.getLong("marker_since", -1) != since) {
            setMarker(video = false, 0)
            setMarker(video = true, 0)
            handled = emptySet()
            prefs.edit { putLong("marker_since", since) }
        }
        // Earlier versions had one marker for both. Without videos, it says nothing about them.
        if (!prefs.contains(markerKey(video = true))) setMarker(video = true, if (videos) marker(video = false) else 0)
        // The clock was ahead when the media was added: the scan would not find newer media.
        for (video in listOf(false, true)) if (marker(video) > now) setMarker(video, now)
    }

    /**
     * Media ("dateAdded:id") in the rescan window that is uploaded or skipped already; null
     * before the first run that records it.
     */
    var handled: Set<String>?
        get() = prefs.getStringSet("handled", null)?.toSet()
        set(value) = prefs.edit { putStringSet("handled", value) }

    /** A run found media to upload, and no run since then ended with all media uploaded. */
    var pending: Boolean
        get() = prefs.getBoolean("pending", false)
        set(value) = prefs.edit { putBoolean("pending", value) }

    /** Time (ms) of the last complete run. */
    var lastRun: Long
        get() = prefs.getLong("last_run", 0)
        set(value) = prefs.edit { putLong("last_run", value) }

    /** Settings of the scheduled works. */
    var scheduleKey: String
        get() = prefs.getString("schedule_key", "") ?: ""
        set(value) = prefs.edit { putString("schedule_key", value) }

    fun reset() = prefs.edit { clear() }
}
