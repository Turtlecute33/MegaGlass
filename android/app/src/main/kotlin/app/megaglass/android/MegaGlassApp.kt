package app.megaglass.android

import android.app.Application
import android.content.Context
import android.os.StrictMode
import android.os.Trace
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import app.megaglass.android.core.FileOpener
import app.megaglass.android.core.camera.CameraUploads
import app.megaglass.android.core.mega.SessionState
import app.megaglass.android.feature.contacts.ContactDirectory
import app.megaglass.android.feature.photos.PhotosRepository
import app.megaglass.android.feature.sync.syncsStoppedText
import app.megaglass.android.feature.viewer.PreviewCache
import app.megaglass.android.feature.viewer.PlaybackService
import app.megaglass.android.core.Messenger
import app.megaglass.android.core.mega.Mega
import app.megaglass.android.core.security.AppLock
import app.megaglass.android.core.mega.NodeRepository
import app.megaglass.android.core.mega.Session
import app.megaglass.android.core.media.MegaImages
import app.megaglass.android.core.storage.FolderSorts
import app.megaglass.android.core.storage.LocalFiles
import app.megaglass.android.core.storage.OfflineStore
import app.megaglass.android.core.storage.SessionStore
import app.megaglass.android.core.storage.Settings
import app.megaglass.android.core.storage.TextDrafts
import app.megaglass.android.core.storage.trimImageCache
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferJobService
import app.megaglass.android.core.transfers.TransferManager
import app.megaglass.android.core.util.userMessage
import app.megaglass.android.core.util.catching
import coil3.ImageLoader
import coil3.PlatformContext
import coil3.SingletonImageLoader
import coil3.memory.MemoryCache
import coil3.request.crossfade
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaEvent
import java.io.File
import java.io.IOException

/** The app's objects, created once. Features get their dependencies from here. */
class AppGraph(val context: Context) {
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default + CoroutineExceptionHandler { _, e -> uncaught(e) })
    val mega = Mega(context)
    val settings = Settings(context, scope)
    val folderSorts = FolderSorts(context)
    val files = LocalFiles(context)
    val drafts = TextDrafts(File(context.filesDir, "drafts"), scope)
    val images = MegaImages(context, mega)
    val nodes = NodeRepository(mega)
    val transfers = TransferManager(
        mega, context.resources, scope,
        files.uploadRoots + files.capturesDir,
    )
    val offline = OfflineStore(context, transfers, scope, mega.events.filter { it.type == MegaEvent.EVENT_NODES_CURRENT })
    val session = Session(
        mega, context.resources, SessionStore(context), settings, scope, onLoggedOut = ::clearUserData,
        onReady = { nodes.loadRoots(); transfers.beginSession(); mega.holdSyncsWithoutAccess() },
        onSaveFailed = { messenger.show(context.getString(R.string.session_not_saved)) },
    )
    val messenger = Messenger()
    val lock = AppLock(settings)
    val opener = FileOpener(context, transfers, files, offline, messenger, lock, scope)

    init {
        transfers.onActive = { TransferJobService.schedule(context) }
        transfers.onError = { messenger.show(it) }
        transfers.retryOffline = { offline.makeAvailable(listOf(it)) }
        transfers.retryOpen = {
            if (it.purpose == Purpose.SHARE) opener.share(listOf(Triple(it.nodeHandle, it.name, it.total)))
            else opener.open(it.nodeHandle, it.name, it.total)
        }
        transfers.onPaused = { paused -> settings.update { it.copy(transfersPaused = paused) } }
        CameraUploads.install(this)
        // The SDK resumes the uploads of an earlier run when the nodes are current; the copies
        // that no upload reads are left over from failed or cancelled uploads, or from a stop
        // while the camera was open.
        scope.launch(Dispatchers.IO, start = CoroutineStart.UNDISPATCHED) {
            mega.events.first { it.type == MegaEvent.EVENT_NODES_CURRENT }
            files.cleanUploadTemp(transfers.uploadingPaths())
            // A save of another device, or one that the SDK resumed, can have replaced the file of a draft.
            // The parent of an old version is the version after it: the draft goes to the newest one, but
            // not when it is saved already (a later version has its size).
            drafts.rekey { draft ->
                val versions = generateSequence(mega.api.getNodeByHandle(MegaApiJava.base64ToHandle(draft.name))) { node ->
                    mega.api.getParentNode(node)?.takeUnless { it.isFolder }
                }.toList()
                versions.lastOrNull()?.takeIf { versions.drop(1).none { it.size == draft.length() } }?.let { MegaApiJava.handleToBase64(it.handle) }
            }
            // The same for photos from "Take photo": no screen shows them, so they go to the
            // gallery. Each time the app comes to the foreground: the camera app can save a photo
            // after this process started, when the process that waited for it had stopped.
            // With the app lock, only after an unlock.
            ProcessLifecycleOwner.get().lifecycle.currentStateFlow
                .map { it.isAtLeast(Lifecycle.State.STARTED) }.distinctUntilChanged().filter { it }
                .collect {
                    lock.locked.first { !it }
                    if (!files.capturesDir.list().isNullOrEmpty()) showSaved(files.rescueCaptures(transfers.uploadingPaths()))
                }
        }
        // Decrypted copies of cloud files stay only up to a size limit. Those of public links stay
        // only while the link is open, and no link is open in a new process.
        scope.launch(Dispatchers.IO) {
            File(context.cacheDir, "links").deleteRecursively()
            mega.folderSessionLock.withLock { mega.endFolderSession() }
            listOf("preview", "open").forEach { trimImageCache(File(context.cacheDir, it), PreviewCache.BUDGET) }
            images.trim()
        }
        // The SDK stops all syncs when it cannot use its database.
        scope.launch {
            mega.events.filter { it.type == MegaEvent.EVENT_FATAL_ERROR && mega.hasSyncs() }.collect { event ->
                syncsStoppedText(event.number.toInt())?.let { messenger.show(context.getString(it)) }
            }
        }
        // Thumbnails of changed files are stale.
        scope.launch {
            nodes.changes.filter { it.imagesChanged.isNotEmpty() }.collect { change ->
                change.imagesChanged.forEach(images::invalidate)
                // Decoded bitmaps in memory are stale too (PERF-13). Match on the key prefix: Coil can add extras to the key.
                SingletonImageLoader.get(context).memoryCache?.let { cache ->
                    val prefixes = change.imagesChanged.map { "node:$it:" }
                    cache.keys.filter { k -> prefixes.any { k.key.startsWith(it) } }.forEach(cache::remove)
                }
            }
        }
        // The cached photo timeline is stale after each node change. Undispatched: no change
        // can arrive before the collector starts (MEGAGLASS-PERF-004).
        scope.launch(start = CoroutineStart.UNDISPATCHED) { nodes.changes.collect { PhotosRepository.onNodesChanged() } }
    }

    private suspend fun clearUserData() {
        // A step that writes or that checks its result can fail, for example with full storage. The
        // steps after it still remove their data, and the first error goes to the session at the end.
        val settingsCleared = catching { settings.update { it.copy(cameraUploads = false, cuSince = 0, transfersPaused = false) } }
        CameraUploads.cancel(context)
        transfers.endSession()
        messenger.clear()
        // Photos from "Take photo" that did not upload belong to the user of this device, not to
        // the account: they go to the gallery, not with the session of the next account. Only when
        // the app is in front and unlocked: the gallery is open to anyone who has the phone, the app
        // locks on its return from the background, and the camera app can still write a photo. The
        // lock screen also covers the login, so no other account can log in before.
        scope.launch(Dispatchers.IO) {
            lock.awaitOpen(ProcessLifecycleOwner.get().lifecycle)
            showSaved(files.rescueCaptures(emptySet(), all = true))
        }
        opener.clear()
        PlaybackService.stop(context)
        ContactDirectory.clearIfCreated()
        val sortsCleared = catching { folderSorts.clear() }
        images.clear()
        PhotosRepository.clear()
        val offlineCleared = catching { offline.clear() }
        drafts.clear()
        files.openDir.deleteRecursively()
        File(context.cacheDir, "preview").deleteRecursively()
        File(context.cacheDir, "links").deleteRecursively()
        files.uploadRoots.forEach { it.deleteRecursively() }
        File(context.cacheDir, "avatar").deleteRecursively()
        coil3.SingletonImageLoader.get(context).memoryCache?.clear()
        mega.clearCaches()
        listOf(settingsCleared, sortsCleared, offlineCleared).forEach { it.getOrThrow() }
    }

    /** Most settings writes have no caller that waits: on a full disk they show a message, not a crash. */
    private fun uncaught(e: Throwable) {
        if (e is IOException) messenger.show(context.resources.userMessage(e))
        else Thread.currentThread().run { uncaughtExceptionHandler?.uncaughtException(this, e) }
    }

    private fun showSaved(photos: Int) {
        if (photos > 0) messenger.show(context.resources.getQuantityString(R.plurals.captures_saved, photos, photos))
    }
}

class MegaGlassApp : Application(), SingletonImageLoader.Factory {

    override fun onCreate() {
        super.onCreate()
        if (BuildConfig.DEBUG) enableStrictMode()
        // The SDK does local file access through FileWrapper; content URIs need the context.
        mega.privacy.android.data.filewrapper.FileWrapper.init(this)
        // The SDK load and start are most of the cold start: a trace section measures them (MEGAGLASS-PERF-003).
        Trace.beginSection("AppGraph")
        try {
            graph = AppGraph(this)
        } finally {
            Trace.endSection()
        }
        ProcessLifecycleOwner.get().lifecycle.addObserver(graph.lock)
        ProcessLifecycleOwner.get().lifecycle.addObserver(object : DefaultLifecycleObserver {
            // The transfer job can only start while the app is visible. Transfers that continued
            // without it (the system stopped it) get it back here.
            override fun onStart(owner: LifecycleOwner) {
                if (graph.transfers.needsJob) TransferJobService.schedule(this@MegaGlassApp)
            }

            // All-files access and the media permission can change while the app is in the background.
            override fun onResume(owner: LifecycleOwner) {
                CameraUploads.checkPermission()
                graph.scope.launch(Dispatchers.IO) { graph.mega.holdSyncsWithoutAccess() }
            }
        })
        // A corrupt settings file is now empty, so the passcode is gone: the saved session must
        // not open without it. Log out on this device, as "Clear data" would.
        if (graph.settings.lost) {
            graph.session.discardSaved()
            graph.scope.launch {
                graph.session.state.first { it == SessionState.LoggedOut }
                graph.settings.clearLost()
            }
        }
        graph.session.start()
    }

    /** Debug builds log disk and network work on the main thread, leaks and unsafe intents (MEGAGLASS-PERF-003). */
    private fun enableStrictMode() {
        StrictMode.setThreadPolicy(StrictMode.ThreadPolicy.Builder().detectAll().penaltyLog().build())
        StrictMode.setVmPolicy(StrictMode.VmPolicy.Builder().detectAll().penaltyLog().build())
    }

    override fun newImageLoader(context: PlatformContext): ImageLoader =
        graph.images.register(ImageLoader.Builder(context))
            .memoryCache { MemoryCache.Builder().maxSizePercent(context, 0.25).build() }
            // The SDK image files are the disk cache.
            .diskCache(null)
            .crossfade(150)
            .build()

    companion object {
        lateinit var graph: AppGraph
            private set
    }
}
