package app.megaglass.android.feature.viewer

import androidx.compose.foundation.text.input.TextFieldState
import androidx.compose.runtime.Stable
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.mega.SessionState
import app.megaglass.android.core.mega.awaitResult
import app.megaglass.android.core.storage.LocalSource
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferStatus
import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage
import app.megaglass.android.ui.nav.TextEditor
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaApiJava
import nz.mega.sdk.MegaError
import nz.mega.sdk.MegaNode
import nz.mega.sdk.MegaShare
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.nio.charset.Charset
import java.nio.charset.CodingErrorAction

/**
 * Files above this size open read-only in a line list, which stays fast for long logs. The editor
 * lays out all of its text for each key press: about 0.1 s at this size, and 0.5 s at two times it.
 */
private const val EDIT_LIMIT = 128 * 1024

/**
 * The text of a file, and true when a save cannot damage it: only UTF-8. UTF-16 text without a byte
 * order mark is also valid UTF-8, but with zero bytes.
 */
internal fun decodeText(bytes: ByteArray): Pair<String, Boolean> {
    val zero = bytes.indexOf(0)
    return when {
        bytes.startsWith(0xFF, 0xFE) || zero == 1 -> String(bytes, Charsets.UTF_16LE).removePrefix("\uFEFF") to false
        bytes.startsWith(0xFE, 0xFF) || zero == 0 -> String(bytes, Charsets.UTF_16BE).removePrefix("\uFEFF") to false
        else -> try {
            val decoder = Charsets.UTF_8.newDecoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
            decoder.decode(ByteBuffer.wrap(bytes)).toString() to (zero < 0)
        } catch (_: CharacterCodingException) {
            String(bytes, Charset.forName("windows-1252")) to false
        }
    }
}

private fun ByteArray.startsWith(first: Int, second: Int) = size >= 2 && this[0] == first.toByte() && this[1] == second.toByte()

/**
 * A text file in the editor, with its edits and its save. Unsaved text is also on the disk (see
 * TextDrafts): it survives a process stop, a session that fails, and a save that fails. Use it on
 * the main thread.
 */
@Stable
class TextDocument private constructor(private val route: TextEditor) {
    /** Each save makes a new node; the old one becomes a version. */
    var handle by mutableLongStateOf(route.handle)
        private set
    var title by mutableStateOf(route.localPath?.let { File(it).name }.orEmpty())
        private set
    /** The content of the last load or save. Null until the file is loaded. */
    var saved by mutableStateOf<String?>(null)
        private set
    var canEdit by mutableStateOf(false)
        private set
    val editor = TextFieldState()
    val dirty by derivedStateOf { canEdit && editor.text.toString() != saved }
    var saving by mutableStateOf(false)
        private set
    /** The editors that hold this document. A save can end after the last one closed. */
    var editors = 0

    /** The draft on the disk is from this document. The same file can be open in another tab, with edits. */
    private var hasDraft = false

    private val graph get() = MegaGlassApp.graph

    /** Loads the content, and the draft that an earlier editor left. */
    suspend fun load(onProgress: (Float) -> Unit) {
        if (saved != null) return
        var editable = false
        val file = if (route.localPath != null) File(route.localPath) else {
            val api = if (route.folderLink) graph.mega.folderApi else graph.mega.api
            val node = withContext(Dispatchers.IO) { api.getNodeByHandle(handle) }
                ?: throw IOException(graph.context.getString(R.string.viewer_not_found))
            title = node.name.orEmpty()
            // An offline copy opens without a download (MEGAGLASS-UX-003). A save still replaces the cloud file.
            val copy = if (route.folderLink) null else withContext(Dispatchers.IO) {
                editable = folderOf(node) != null
                graph.offline.fileFor(handle)
            }
            copy ?: PreviewCache.fetch(handle, title.ifEmpty { "file.txt" }, node.size, route.folderLink, onProgress)
        }
        val bytes = withContext(Dispatchers.IO) { file.readBytes() }
        val (content, utf8) = withContext(Dispatchers.Default) { decodeText(bytes) }
        editable = editable && utf8 && bytes.size <= EDIT_LIMIT
        if (editable) {
            val draft = graph.drafts.read(MegaApiJava.handleToBase64(handle))
            hasDraft = draft != null
            setText(draft ?: content)
        }
        saved = content
        canEdit = editable
    }

    private fun setText(text: String) = editor.edit { replace(0, length, text) }

    /** The folder where a save can replace [node]. Null for an earlier version: its parent is the version after it. */
    private fun folderOf(node: MegaNode): MegaNode? = graph.mega.api.run {
        getParentNode(node)?.takeIf { it.isFolder && !isInRubbish(node) && getAccess(node) >= MegaShare.ACCESS_READWRITE }
    }

    /** Puts the unsaved text on the disk, or removes the draft when there is none. */
    fun keepDraft() {
        // After a logout no data of the account may stay.
        if (!canEdit || graph.session.state.value.let { it == SessionState.Closing || it == SessionState.LoggedOut }) return
        if (dirty || hasDraft) graph.drafts.write(MegaApiJava.handleToBase64(handle), if (dirty) editor.text.toString() else null)
        hasDraft = dirty
    }

    fun discard() {
        setText(saved.orEmpty())
        keepDraft()
    }

    /** The save outlives the editor. The text becomes clean only after the SDK confirms success. */
    fun save() {
        if (!dirty || saving) return
        val old = handle
        // Two uploads of one file could end in the wrong order.
        if (running.putIfAbsent(old, this) != null) {
            graph.messenger.show(graph.context.getString(R.string.editor_changed))
            return
        }
        saving = true
        val content = editor.text.toString()
        keepDraft()
        graph.scope.launch(Dispatchers.Main) {
            val saveJob = coroutineContext.job
            val sessionMonitor = graph.scope.launch(start = CoroutineStart.UNDISPATCHED) {
                graph.session.state.first { it != SessionState.Ready }
                saveJob.cancel()
            }
            try {
                catching { withContext(Dispatchers.IO) { upload(old, content) } }.onSuccess { (new, name) ->
                    handle = new
                    title = name
                    saved = content
                    graph.drafts.write(MegaApiJava.handleToBase64(old), null)
                    hasDraft = false
                    // The new version stays available offline (MEGAGLASS-UX-001). On a failure the old copy stays, marked old.
                    graph.scope.launch { catching { graph.offline.replaceVersion(old, new) } }
                    graph.scope.launch { showSaved(displayName(name)) }
                }.onFailure {
                    graph.messenger.show(
                        if (editors > 0) graph.context.resources.userMessage(it)
                        else graph.context.getString(R.string.editor_not_saved, displayName(title)),
                    )
                }
            } finally {
                sessionMonitor.cancel()
                running.remove(old)
                saving = false
            }
        }
    }

    /** Replaces the file [old] in the cloud. Returns the new node and its name. */
    private suspend fun upload(old: Long, content: String): Pair<Long, String> {
        val node = graph.mega.api.getNodeByHandle(old)
        val folder = node?.let(::folderOf)
        val name = node?.name.orEmpty()
        // The SDK replaces the file that has this name: it must be this one, and not a newer version.
        if (folder == null || graph.mega.api.getChildNode(folder, name)?.handle != old) {
            throw IOException(graph.context.getString(R.string.editor_changed))
        }
        val copy = graph.files.uploadCopy(name)
        try {
            copy.writeText(content)
            val item = coroutineScope {
                val done = async(start = CoroutineStart.UNDISPATCHED) {
                    graph.transfers.completed.first { it.purpose == Purpose.EDIT && it.localPath == copy.absolutePath }
                }
                graph.transfers.upload(listOf(LocalSource(copy.absolutePath, name, temporary = true)), folder.handle, Purpose.EDIT, startFirst = true)
                done.await()
            }
            if (item.status != TransferStatus.COMPLETED) throw IOException(item.error ?: "Save failed")
            return (item.nodeHandle.takeIf { it != MegaApiJava.INVALID_HANDLE } ?: old) to name
        } catch (e: Exception) {
            // The session ended: the SDK can still read the copy, and the next start removes it.
            if (e !is CancellationException) copy.parentFile?.deleteRecursively()
            throw e
        }
    }

    private suspend fun showSaved(name: String) {
        // With file versions off, the server deletes the previous content.
        val versioned = catching {
            val (code, request) = graph.mega.api.awaitResult { getFileVersionsOption(it) }
            code == MegaError.API_ENOENT || code == MegaError.API_OK && !request.flag
        }.getOrDefault(false)
        if (!graph.session.isReady) return
        graph.messenger.show(graph.context.getString(if (versioned) R.string.editor_saved_version else R.string.editor_saved, name))
    }

    companion object {
        /** The documents that a save writes now, by the handle that it replaces. */
        private val running = HashMap<Long, TextDocument>()

        /** An editor that opens during a save goes on with the same text, not with the old one from the cloud. */
        fun of(route: TextEditor): TextDocument =
            running[route.handle].takeIf { route.localPath == null && !route.folderLink } ?: TextDocument(route)
    }
}
