package app.megaglass.android.core

import app.megaglass.android.core.util.catching

import android.content.ClipData
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import androidx.lifecycle.ProcessLifecycleOwner
import app.megaglass.android.MainActivity
import app.megaglass.android.R
import app.megaglass.android.core.security.AppLock
import app.megaglass.android.core.storage.LocalFiles
import app.megaglass.android.core.storage.OfflineStore
import app.megaglass.android.core.storage.localFileName
import app.megaglass.android.core.storage.VerifiedFiles
import app.megaglass.android.core.storage.trimImageCache
import app.megaglass.android.core.transfers.AlreadyPreparingException
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferItem
import app.megaglass.android.core.transfers.TransferManager
import app.megaglass.android.core.transfers.TransferStatus
import app.megaglass.android.core.util.FileType
import app.megaglass.android.feature.viewer.PreviewCache
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.withContext
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.launch
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaNode
import java.io.File
import java.util.concurrent.atomic.AtomicInteger

/** A short message for the snackbar. [round] counts the calls of [Messenger.clear] before it. */
class UiMessage(val text: String, val actionLabel: String?, val onAction: (() -> Unit)?, val round: Int)

/** App-wide snackbar messages. They wait for the UI; of a long queue, the newest stay. */
class Messenger {
    private val queue = Channel<UiMessage>(16, BufferOverflow.DROP_OLDEST)
    /** Each message goes to one collector only (AppRoot). */
    val messages: Flow<UiMessage> = queue.receiveAsFlow()

    private val round = AtomicInteger()

    fun show(text: String, actionLabel: String? = null, onAction: (() -> Unit)? = null) {
        queue.trySend(UiMessage(text, actionLabel, onAction, round.get()))
    }

    /** Forgets the messages up to now, also one that waits in the UI: after a logout they must not show names of files. */
    fun clear() {
        round.incrementAndGet()
    }

    fun isCleared(message: UiMessage) = message.round != round.get()
}

/**
 * Opens or shares cloud files with other apps: downloads them into the cache, then starts
 * the app chooser with content:// URIs (FileProvider), so other apps get temporary read access only.
 */
class FileOpener(
    private val context: Context,
    private val transfers: TransferManager,
    private val files: LocalFiles,
    private val offline: OfflineStore,
    private val messenger: Messenger,
    private val lock: AppLock,
    private val scope: CoroutineScope,
) {
    /** One Send: the files that are ready, and the downloads that it waits for, by node handle. */
    private class Batch(val ready: MutableList<File>, val waiting: MutableMap<Long, File>)

    /** Nodes that an Open with or a Send prepares now. Also the lock for [batches]. */
    private val preparing = HashSet<Long>()

    /** By the appData of their downloads. */
    private val batches = HashMap<String, Batch>()

    init {
        scope.launch {
            transfers.completed.collect { item ->
                when (item.purpose) {
                    Purpose.OPEN -> if (synchronized(preparing) { preparing.remove(item.nodeHandle) }) {
                        if (item.status == TransferStatus.COMPLETED) viewWhenUnlocked(File(item.localPath))
                        else if (item.status == TransferStatus.FAILED) showError(item)
                    }
                    Purpose.SHARE -> onShared(item)
                }
            }
        }
    }

    private fun showError(item: TransferItem) = messenger.show(item.error ?: context.getString(R.string.error_title))

    private fun onShared(item: TransferItem) {
        if (item.status != TransferStatus.COMPLETED) {
            if (endBatch(item.appData) && item.status == TransferStatus.FAILED) showError(item)
            return
        }
        val ready = synchronized(preparing) {
            // No batch: the Send ended before.
            val batch = batches[item.appData] ?: return
            preparing -= item.nodeHandle
            batch.waiting.remove(item.nodeHandle)?.let(batch.ready::add)
            if (batch.waiting.isNotEmpty()) return
            batches -= item.appData
            batch.ready
        }
        // A logout while it waited removed the files.
        whenUnlocked { send(ready.filter { it.exists() }) }
    }

    /** Ends a Send that cannot be complete any more, with its other downloads. False when it ended before. */
    private fun endBatch(key: String): Boolean {
        val batch = synchronized(preparing) {
            batches.remove(key)?.also { preparing -= it.waiting.keys }
        } ?: return false
        batch.waiting.values.forEach { transfers.cancelDownloadTo(it.absolutePath) }
        return true
    }

    /**
     * Runs [block] on the main thread when the app is in front and not locked: a download can end
     * while the lock screen or another app shows, and the chooser must not or cannot open then.
     * Other completions do not wait.
     */
    private fun whenUnlocked(block: () -> Unit) {
        scope.launch(Dispatchers.Main) {
            lock.awaitOpen(ProcessLifecycleOwner.get().lifecycle)
            block()
        }
    }

    /** Opens [file] in another app when the app is in front and not locked (see [whenUnlocked]). */
    fun viewWhenUnlocked(file: File) = whenUnlocked { file.takeIf { it.exists() }?.let(::view) }

    private fun cacheFile(handle: Long, name: String) =
        File(File(files.openDir, MegaApiJava.handleToBase64(handle)), localFileName(name))

    /** The offline copy of the node (only of an [account] node), or the complete copy in cache/open. */
    private suspend fun localCopy(handle: Long, name: String, size: Long, account: Boolean = true): File? =
        withContext(Dispatchers.IO) {
            (if (account) offline.fileFor(handle) else null)
                ?: cacheFile(handle, name).takeIf { VerifiedFiles.reuse(it, size) }
        }

    /**
     * Removes the oldest copies in cache/open over the size limit, before a new download
     * (MEGAGLASS-PERF-012). Not while a Send waits: its ready files must stay.
     */
    suspend fun trimCopies() {
        if (synchronized(preparing) { batches.isNotEmpty() }) return
        withContext(Dispatchers.IO) { trimImageCache(files.openDir, PreviewCache.BUDGET) }
    }

    /** One request for a node at a time: a second one would take the completion of the first. */
    private fun claim(handles: Set<Long>) = synchronized(preparing) {
        if (handles.any(preparing::contains)) throw AlreadyPreparingException()
        preparing += handles
    }

    private fun release(handles: Set<Long>) = synchronized(preparing) { preparing -= handles }

    /**
     * Opens a cloud file in another app. An offline copy opens without a download
     * (MEGAGLASS-UX-003). With [node], a node of a public link, the main SDK instance downloads it.
     */
    suspend fun open(handle: Long, name: String, size: Long, folderLink: Boolean = false, node: MegaNode? = null) {
        val claimed = setOf(handle)
        claim(claimed)
        try {
            localCopy(handle, name, size, account = !folderLink && node == null)?.let { copy ->
                release(claimed)
                viewWhenUnlocked(copy)
                return
            }
            trimCopies()
            val target = cacheFile(handle, name)
            if (node != null) transfers.downloadPublicNodeTo(node, target, Purpose.OPEN)
            else transfers.downloadTo(handle, target, Purpose.OPEN, folderLink)
        } catch (e: Exception) {
            release(claimed)
            throw e
        }
        tellWhenPaused()
    }

    /** Shares cloud files (as files, not links) with another app. */
    suspend fun share(items: List<Triple<Long, String, Long>>) {
        val claimed = items.mapTo(HashSet()) { it.first }
        claim(claimed)
        val ready = ArrayList<File>()
        val waiting = LinkedHashMap<Long, File>()
        try {
            for ((handle, name, size) in items.distinctBy { it.first }) {
                val copy = localCopy(handle, name, size)
                if (copy != null) ready += copy else waiting[handle] = cacheFile(handle, name)
            }
            if (waiting.isNotEmpty()) trimCopies()
        } catch (e: Exception) {
            release(claimed)
            throw e
        }
        release(claimed - waiting.keys)
        if (waiting.isEmpty()) {
            whenUnlocked { send(ready) }
            return
        }
        val downloads = waiting.toList()
        val key = Purpose.SHARE + ":" + System.nanoTime()
        synchronized(preparing) { batches[key] = Batch(ready, waiting) }
        try {
            for ((handle, target) in downloads) {
                transfers.downloadTo(handle, target, key)
                // An earlier file can have failed while this one started.
                if (synchronized(preparing) { key !in batches }) {
                    transfers.cancelDownloadTo(target.absolutePath)
                    return
                }
            }
        } catch (e: Exception) {
            endBatch(key)
            throw e
        }
        tellWhenPaused()
    }

    private fun tellWhenPaused() {
        if (transfers.state.value.downloadsPaused) messenger.show(context.getString(R.string.open_waiting_paused))
    }

    /** Opens a local file in another app. */
    fun view(file: File) {
        // FileProvider serves only the folders in file_paths.xml.
        val uri = catching { files.shareUri(file) }.getOrElse {
            messenger.show(context.getString(R.string.error_title))
            return
        }
        choose(
            Intent(Intent.ACTION_VIEW)
                .setDataAndType(uri, FileType.mimeType(file.name))
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK),
        )
    }

    fun send(list: List<File>) {
        if (list.isEmpty()) return
        val uris = catching { ArrayList(list.map(files::shareUri)) }.getOrElse {
            messenger.show(context.getString(R.string.error_title))
            return
        }
        val intent = if (uris.size == 1) {
            Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_STREAM, uris[0]).setType(FileType.mimeType(list[0].name))
        } else {
            Intent(Intent.ACTION_SEND_MULTIPLE).putParcelableArrayListExtra(Intent.EXTRA_STREAM, uris).setType("*/*")
        }
        intent.clipData = ClipData.newRawUri(null, uris[0]).apply { uris.drop(1).forEach { addItem(ClipData.Item(it)) } }
        choose(intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
    }

    /** Shares a text (a link). */
    fun shareText(text: String) = choose(Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_TEXT, text).setType("text/plain"))

    /** Shows the apps that can take [intent], without this app: it cannot upload its own copies. */
    private fun choose(intent: Intent) {
        val chooser = Intent.createChooser(intent, null)
            .putExtra(Intent.EXTRA_EXCLUDE_COMPONENTS, arrayOf(ComponentName(context, MainActivity::class.java)))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        lock.startOutside { context.startActivity(chooser) }
    }

    fun clear() = synchronized(preparing) {
        preparing.clear()
        batches.clear()
    }
}
