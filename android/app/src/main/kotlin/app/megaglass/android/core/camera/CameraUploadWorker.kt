package app.megaglass.android.core.camera

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ContentUris
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.database.Cursor
import android.net.Uri
import android.os.PowerManager
import android.provider.MediaStore
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.ProcessLifecycleOwner
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.ForegroundInfo
import androidx.work.WorkerParameters
import app.megaglass.android.MainActivity
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.SessionState
import app.megaglass.android.core.storage.AppSettings
import app.megaglass.android.core.storage.LocalSource
import app.megaglass.android.core.storage.isContentUri
import app.megaglass.android.core.transfers.Direction
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferStatus
import app.megaglass.android.core.transfers.TransfersState
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * Starts the upload work when new media appears and every 6 hours. It ends at once, so that no
 * media change stays without a trigger while an upload runs.
 */
class CameraUploadTrigger(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {

    override suspend fun doWork(): Result {
        val settings = MegaGlassApp.graph.settings.current
        if (!settings.cameraUploads || !CameraUploads.hasPermission(applicationContext, settings.cuIncludeVideos)) return Result.success()
        if (inputData.getBoolean(CameraUploads.KEY_TRIGGERED, false)) {
            CameraUploads.scheduleTrigger(applicationContext, settings, ExistingWorkPolicy.APPEND_OR_REPLACE)
        }
        CameraUploads.uploadNew(applicationContext, settings)
        return Result.success()
    }
}

/**
 * Uploads new photos and videos from the camera folders (DCIM) to the camera uploads folder.
 * Files are read through redacted MediaStore URIs (no copies, no location data); a file is
 * skipped when a node with the same fingerprint already exists in the cloud. Markers
 * (MediaStore DATE_ADDED) keep later runs short.
 *
 * Android stops a job in the background after some minutes. So the run works in batches and
 * saves each one, and the next run also watches the uploads that are in the queue already.
 */
class CameraUploadWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {

    private data class Media(val id: Long, val uri: Uri, val path: String, val name: String, val added: Long, val taken: Long, val video: Boolean) {
        val key get() = "$added:$id"
    }

    /** [source] is what the SDK reads, [name] the name in the cloud. */
    private class Upload(val media: Media, val source: String, val name: String)

    private class Selection(
        val upload: List<Upload>,
        /** In the cloud already, or gone from the device. */
        val handled: List<Media>,
        /** Exists but cannot be read now: the marker stays before it, so that a later run tries again. */
        val unreadable: List<Media>,
        /** In the upload queue from an earlier run, by source: a second upload would fail as a duplicate. */
        val busy: Map<String, Media>,
    )

    private val graph get() = MegaGlassApp.graph
    private val prefs = CuPrefs(context)

    /** Media of this run that is not uploaded, by key: in the current batch, failed, paused or cancelled. */
    private val unfinished = LinkedHashMap<String, Media>()
    /** The markers when the run started, by [Media.video]. */
    private val startMarkers = HashMap<Boolean, Long>()
    private var failed = 0
    /** The last batch ended with a cancel: the user stopped the uploads, or Wi-Fi or the charger is gone. */
    private var cancelled = false
    private var stall: Stall? = null

    override suspend fun doWork(): Result = CameraUploads.running.withLock {
        CameraUploads.unwatched = false
        var failure: String? = null
        try {
            val result = uploadNewMedia()
            if (stall == Stall.STORAGE_FULL) failure = applicationContext.getString(R.string.error_quota)
            else if (failed > 0) failure = applicationContext.resources.getQuantityString(R.plurals.cu_failed, failed, failed)
            result
        } catch (e: CancellationException) {
            // The queued uploads continue in the SDK after a stop (network blip, low battery, time
            // limit). CameraUploads stops them when Wi-Fi only, charging or camera uploads no longer hold.
            throw e
        } catch (e: Exception) {
            failure = applicationContext.resources.userMessage(e, R.string.cu_error)
            Result.retry()
        } finally {
            CameraUploads.rest(applicationContext, graph.settings.current, failure)
        }
    }

    /**
     * Retry is only for a run that could not do its work. A file that failed stays unfinished, and the
     * next run (new media, the safety net, or the user) tries it again: the SDK has already
     * repeated what can work a moment later.
     */
    private suspend fun uploadNewMedia(): Result {
        CameraUploads.setStatus(CuStatus.Scanning)
        var folder: Long? = null
        var processed = 0
        val tried = HashSet<String>()
        while (stall == null) {
            val settings = graph.settings.current
            if (!settings.cameraUploads || !CameraUploads.hasPermission(applicationContext, settings.cuIncludeVideos)) return Result.success()
            // Again for each batch: media can also be added while the uploads run.
            val todo = withContext(Dispatchers.IO) { newMedia(settings) }.filter { it.key !in tried }
            if (todo.isEmpty()) break
            prefs.pending = true
            if (folder == null) {
                // A cold process logs in from the saved session (MegaGlassApp starts it).
                graph.session.start()
                val session = withTimeoutOrNull(SESSION_TIMEOUT_MS) {
                    graph.session.state.first { it == SessionState.Ready || it == SessionState.LoggedOut || it is SessionState.Blocked || it is SessionState.Failed }
                }
                if (session != SessionState.Ready) return if (session == null || session is SessionState.Failed) Result.retry() else Result.success()
                // Before that, the queue does not show the uploads of an earlier process.
                withTimeoutOrNull(SESSION_TIMEOUT_MS) { graph.transfers.resumed.first { it } } ?: return Result.retry()
                folder = withTimeoutOrNull(FOLDER_TIMEOUT_MS) {
                    CameraUploads.ensureFolder(graph.mega, applicationContext.getString(R.string.cu_default_folder))
                } ?: return Result.retry()
                // Earlier versions uploaded from the file path, with the location data. TransferManager
                // stops such uploads when the SDK resumes them; this is a second check. This run
                // queues their media again without it.
                withContext(Dispatchers.IO) { graph.transfers.cancelUploads(Purpose.CAMERA) { !isContentUri(it) } }
                showProgress(0, 0)
            }
            val batch = todo.take(BATCH)
            batch.forEach { tried += it.key }
            if (!upload(batch, folder, settings, processed, processed + todo.size)) return Result.retry()
            processed += batch.size
            // A cancel by the user also ends the run, or "Cancel all" would only start the next batch.
            if (cancelled) return if (CameraUploads.mustStop(applicationContext, graph.settings.current)) Result.retry() else Result.success()
        }
        if (unfinished.isEmpty()) {
            prefs.lastRun = System.currentTimeMillis()
            prefs.pending = false
        }
        return Result.success()
    }

    /** New media by date added: not handled by an earlier run. Local data only. */
    private fun newMedia(settings: AppSettings): List<Media> {
        prefs.beginScan(settings.cuSince, settings.cuIncludeVideos, System.currentTimeMillis() / 1000)
        if (startMarkers.isEmpty()) listOf(false, true).associateWithTo(startMarkers) { prefs.marker(it) }
        // The scan overlaps the last hours: media added in the same second as the marker, or
        // published later (a long video is pending while it records), still gets found.
        val media = types(settings).flatMap { query(it, maxOf(prefs.marker(it) - RESCAN_WINDOW_S, settings.cuSince / 1000)) }
        // Without a record from an earlier version, media up to the marker counts as handled.
        val handled = prefs.handled ?: media.filter { it.added <= prefs.marker(it.video) }.mapTo(HashSet()) { it.key }.also { prefs.handled = it }
        return media.filter { it.key !in handled }.sortedBy { it.added }
    }

    /** The media types of a run, as values of [Media.video]. */
    private fun types(settings: AppSettings) = if (settings.cuIncludeVideos) listOf(false, true) else listOf(false)

    /**
     * Uploads [batch] to [folder] and waits until no upload can continue. Returns false when the
     * folder is gone: a later run tries again. Saves what is uploaded, also when the run stops.
     */
    private suspend fun upload(batch: List<Media>, folder: Long, settings: AppSettings, processed: Int, total: Int): Boolean = coroutineScope {
        batch.associateByTo(unfinished) { it.key }
        val done = ArrayList<Media>()
        val sources = HashMap<String, Media>()
        // The last result of each upload: the user can start a failed one again.
        val results = MutableStateFlow(emptyMap<String, TransferStatus>())
        // Listen before the queue is read (undispatched: subscribed at once), so that no finish event is missed.
        val listener = launch(start = CoroutineStart.UNDISPATCHED) {
            graph.transfers.completed.filter { it.purpose == Purpose.CAMERA && it.direction == Direction.UPLOAD }
                .collect { item -> results.update { it + (item.localPath to item.status) } }
        }
        try {
            val selection = withContext(Dispatchers.IO) { select(batch, folder, settings.cuKeepFileNames, graph.transfers.uploadingPaths()) }
                ?: return@coroutineScope false
            done += selection.handled
            failed += selection.unreadable.size
            selection.upload.associateTo(sources) { it.source to it.media }
            sources += selection.busy
            graph.transfers.upload(selection.upload.map { LocalSource(it.source, it.name, temporary = false) }, folder, Purpose.CAMERA)
            if (sources.isNotEmpty()) {
                var shown = -1
                combine(results, graph.transfers.state, ::Pair).first { (ended, state) ->
                    val left = sources.keys - ended.keys
                    val current = processed + batch.size - left.size
                    if (current != shown) {
                        shown = current
                        CameraUploads.setStatus(CuStatus.Uploading(current, total))
                        showProgress(current, total)
                    }
                    if (left.isEmpty()) return@first true
                    val reason = state.stall(left) ?: return@first false
                    // One paused file does not stop the next batch, but nothing else can upload in the other cases.
                    if (reason != Stall.PAUSED || state.uploadsPaused) stall = reason
                    true
                }
            }
            true
        } finally {
            listener.cancel()
            val ended = results.value
            sources.filterKeys { ended[it] == TransferStatus.COMPLETED }.values.toCollection(done)
            failed += sources.keys.count { ended[it] == TransferStatus.FAILED }
            // The map keeps the order in which the uploads ended.
            cancelled = ended.values.lastOrNull() == TransferStatus.CANCELLED
            if (!ended.keys.containsAll(sources.keys)) CameraUploads.unwatched = true
            done.forEach { unfinished -= it.key }
            save(done, types(settings))
        }
    }

    /** Moves the markers up to just before the oldest unfinished media, and remembers the media that the next scan finds again. */
    private fun save(done: List<Media>, types: List<Boolean>) {
        for (video in types) {
            fun added(media: Collection<Media>) = media.filter { it.video == video }.map { it.added }
            prefs.setMarker(video, nextMarker(prefs.marker(video), added(done), added(unfinished.values)))
        }
        // Remembered, media in the rescan window is not uploaded again after the user deletes it from the cloud.
        val windowStart = types.minOf { prefs.marker(it) } - RESCAN_WINDOW_S
        prefs.handled = (prefs.handled.orEmpty() + done.map { it.key })
            .filterTo(HashSet()) { (it.substringBefore(':').toLongOrNull() ?: 0) >= windowStart }
    }

    /** Media in DCIM added after [since] (seconds), without screenshots and screen recordings. */
    private fun query(video: Boolean, since: Long): List<Media> {
        val uri = if (video) MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL)
        else MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL)
        val projection = arrayOf(
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DATA,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.DATE_ADDED,
            MediaStore.MediaColumns.DATE_TAKEN,
        )
        val selection = "${MediaStore.MediaColumns.DATE_ADDED} > ? AND ${MediaStore.MediaColumns.SIZE} > 0 AND " +
            "${MediaStore.MediaColumns.IS_PENDING} = 0 AND ${MediaStore.MediaColumns.RELATIVE_PATH} LIKE 'DCIM/%' AND " +
            // Samsung and Xiaomi save them in DCIM/Screenshots, DCIM/Screen recordings and DCIM/ScreenRecorder.
            "${MediaStore.MediaColumns.RELATIVE_PATH} NOT LIKE 'DCIM/Screen%'"
        val out = ArrayList<Media>()
        val cursor: Cursor = applicationContext.contentResolver.query(
            uri, projection, selection, arrayOf(since.toString()), "${MediaStore.MediaColumns.DATE_ADDED} ASC",
        ) ?: return out
        cursor.use { c ->
            while (c.moveToNext()) {
                val path = c.getString(1) ?: continue
                val id = c.getLong(0)
                out += Media(id, ContentUris.withAppendedId(uri, id), path, c.getString(2) ?: File(path).name, c.getLong(3), c.getLong(4), video)
            }
        }
        return out
    }

    /**
     * Splits [batch] into what to upload to [folder] and what not. Media up to the marker of an
     * earlier run is new to this app (published late), but is skipped when a copy is in the
     * Rubbish bin. Null when [folder] cannot take uploads any more. Stops when the coroutine is cancelled.
     */
    private suspend fun select(batch: List<Media>, folder: Long, keepNames: Boolean, inQueue: Set<String>): Selection? {
        val api = graph.mega.api
        val parent = CameraUploads.usableFolder(api, folder) ?: return null
        val upload = ArrayList<Upload>()
        val skipped = ArrayList<Media>()
        val unreadable = ArrayList<Media>()
        val busy = HashMap<String, Media>()
        for (m in batch) {
            currentCoroutineContext().ensureActive()
            // A MediaStore row of a deleted file: there is nothing to upload.
            if (!File(m.path).exists()) { skipped += m; continue }
            val source = redacted(m)
            if (source == null) { unreadable += m; continue }
            if (source in inQueue) { busy[source] = m; continue }
            // The fingerprint of what is uploaded: without the location data.
            val fingerprint = api.getFingerprint(source)
            if (fingerprint == null) { unreadable += m; continue }
            // Earlier versions uploaded the original file, which has another fingerprint. The file
            // is read only on this device for it.
            val existing = api.getNodeByFingerprint(fingerprint, parent)
                ?: if (File(m.path).canRead()) api.getFingerprint(m.path)?.let { api.getNodeByFingerprint(it, parent) } else null
            if (existing != null && (m.added <= startMarkers.getValue(m.video) || !api.isInRubbish(existing))) { skipped += m; continue }
            upload += Upload(m, source, if (keepNames) m.name else datedName(m))
        }
        return Selection(upload, skipped, unreadable, busy)
    }

    /**
     * A URI of [m] that Android always reads without the location data (photo EXIF, video
     * metadata). A path read, or a plain MediaStore URI, keeps it for an app with all-files access.
     */
    private fun redacted(m: Media): String? =
        catching { MediaStore.getRedactedUri(applicationContext.contentResolver, m.uri) }.getOrNull()?.toString()

    /** "2026-10-14 13.05.22.jpg", the naming scheme of MEGA camera uploads. */
    private fun datedName(m: Media): String {
        val time = if (m.taken > 0) m.taken else m.added * 1000
        val ext = m.name.substringAfterLast('.', "jpg").lowercase()
        return SimpleDateFormat("yyyy-MM-dd HH.mm.ss", Locale.ROOT).format(Date(time)) + "." + ext
    }

    override suspend fun getForegroundInfo(): ForegroundInfo = foregroundInfo(0, 0)

    private var foreground = false

    /**
     * Makes the run a foreground service with a notification, where Android allows the start: when
     * the app is visible, or without battery restrictions. After a refused start WorkManager would
     * take the run for a foreground one, and not stop it any more when its constraints end.
     */
    private suspend fun showProgress(done: Int, total: Int) {
        val allowed = foreground || ProcessLifecycleOwner.get().lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED) ||
            applicationContext.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(applicationContext.packageName)
        if (allowed && catching { setForeground(foregroundInfo(done, total)) }.isSuccess) foreground = true
    }

    private fun foregroundInfo(done: Int, total: Int): ForegroundInfo {
        val context = applicationContext
        val manager = context.getSystemService(NotificationManager::class.java)
        if (manager.getNotificationChannel(CHANNEL) == null) {
            manager.createNotificationChannel(
                NotificationChannel(CHANNEL, context.getString(R.string.cu_channel), NotificationManager.IMPORTANCE_LOW),
            )
        }
        val open = PendingIntent.getActivity(
            context, 2, Intent(context, MainActivity::class.java).setAction(MainActivity.ACTION_TRANSFERS), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val notification = Notification.Builder(context, CHANNEL)
            .setSmallIcon(R.drawable.ic_photo_camera)
            .setContentTitle(context.getString(R.string.cu_notification_title))
            .setContentText(if (total > 0) context.getString(R.string.cu_progress, done, total) else context.getString(R.string.cu_scanning))
            .setProgress(total, done, total == 0)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(open)
            .setCategory(Notification.CATEGORY_PROGRESS)
            .build()
        return ForegroundInfo(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
    }

    private companion object {
        const val CHANNEL = "camera_uploads"
        const val NOTIFICATION_ID = 2
        const val SESSION_TIMEOUT_MS = 90_000L
        const val FOLDER_TIMEOUT_MS = 60_000L
        /** Six hours, in seconds. */
        const val RESCAN_WINDOW_S = 6 * 60 * 60L
        /** Media in one step. A stop loses at most the scan of one batch. */
        const val BATCH = 200
    }
}

/**
 * The marker of one media type after a batch, from the date-added values of the media that is [done]
 * and that is [unfinished]: just before the oldest unfinished item, otherwise the newest one that is done.
 */
internal fun nextMarker(marker: Long, done: List<Long>, unfinished: List<Long>): Long =
    maxOf(marker, unfinished.minOrNull()?.minus(1) ?: done.maxOrNull() ?: marker)

/** Why uploads in the queue do not continue. */
internal enum class Stall { PAUSED, STORAGE_FULL }

/** Not null when none of the camera uploads from [paths] can continue before the user acts. */
internal fun TransfersState.stall(paths: Set<String>): Stall? {
    val items = active.filter { it.purpose == Purpose.CAMERA && it.localPath in paths }
    // The snapshot can be older than the uploads.
    if (!items.mapTo(HashSet()) { it.localPath }.containsAll(paths)) return null
    return when {
        uploadsPaused || items.all { it.status == TransferStatus.PAUSED } -> Stall.PAUSED
        // The flag is also set for the download quota: then the uploads run, or wait in the queue without an error.
        overQuota && items.any { it.status == TransferStatus.RETRYING } &&
            items.none { it.status == TransferStatus.ACTIVE || it.status == TransferStatus.COMPLETING } -> Stall.STORAGE_FULL
        else -> null
    }
}
