package app.megaglass.android.feature.drive

import app.megaglass.android.core.util.catching
import app.megaglass.android.core.util.userMessage

import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import app.megaglass.android.MegaGlassApp
import app.megaglass.android.R
import app.megaglass.android.core.storage.LocalSource
import app.megaglass.android.core.storage.NoSpaceException
import app.megaglass.android.core.storage.displayName
import app.megaglass.android.ui.components.TextInputDialog
import app.megaglass.android.ui.components.invalidNameError
import app.megaglass.android.ui.components.rememberStorageAccess
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** Starts uploads into a folder from the system pickers and the camera. */
@Stable
class Uploader internal constructor(
    private val pickFiles: () -> Unit,
    private val pickFolder: () -> Unit,
    private val photo: () -> Unit,
    private val newText: () -> Unit,
) {
    fun files() = pickFiles()
    fun folder() = pickFolder()
    fun takePhoto() = photo()
    fun newTextFile() = newText()
}

/**
 * Uploads content URIs into [parent]. URIs from the app's pickers use real paths when possible
 * (no copy); URIs [shared] by other apps are always copied.
 */
suspend fun uploadUris(uris: List<Uri>, parent: Long, shared: Boolean) {
    val graph = MegaGlassApp.graph
    val resources = graph.context.resources
    val account = graph.mega.api.myUserHandle
    val sources = uris.distinct()
    var started = 0
    var unreadable = 0
    var noSpace = 0
    // The user can leave the activity, which ends its access, before the last copy starts.
    sources.forEach(graph.files::keepAccess)
    try {
        // Each file starts when its copy is ready, so that it does not wait for the copies of the
        // other files. The transfer job starts now, while the app is visible, and keeps the app
        // running while the copies are made.
        graph.transfers.preparing {
            for (uri in sources) {
                val result = catching { graph.files.resolveForUpload(uri, shared) }
                val source = result.getOrNull()
                if (source == null) {
                    if (result.exceptionOrNull() is NoSpaceException) noSpace++ else unreadable++
                    continue
                }
                try {
                    check(graph.session.isReady && graph.mega.api.myUserHandle == account) { "The account changed while preparing this upload" }
                    graph.transfers.upload(listOf(source), parent)
                    started++
                } catch (e: Exception) {
                    // Not in withContext: it does not run after a cancel.
                    if (source.temporary) File(source.path).parentFile?.deleteRecursively()
                    throw e
                }
            }
        }
    } finally {
        sources.forEach(graph.files::dropAccess)
    }
    if (unreadable > 0) graph.messenger.show(resources.getQuantityString(R.plurals.upload_unreadable, unreadable, unreadable))
    if (noSpace > 0) graph.messenger.show(resources.getQuantityString(R.plurals.upload_no_space, noSpace, noSpace))
    if (started > 0) graph.messenger.show(resources.getQuantityString(R.plurals.upload_started, started, started))
}

/**
 * Starts an upload in the app scope and shows an error as a message: the target folder can be
 * gone (deleted, share removed) when a picker returns.
 */
private fun launchUpload(block: suspend () -> Unit) {
    val graph = MegaGlassApp.graph
    graph.scope.launch {
        catching { block() }.onFailure { graph.messenger.show(graph.context.resources.userMessage(it)) }
    }
}

@Composable
fun rememberUploader(parent: Long): Uploader {
    val graph = MegaGlassApp.graph
    val resources = LocalResources.current
    val target by rememberUpdatedState(parent)
    val storage = rememberStorageAccess()
    // Saveable: the system can destroy this activity while the camera app is open.
    var photoPath by rememberSaveable { mutableStateOf<String?>(null) }
    var askTextName by remember { mutableStateOf(false) }

    val files = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        if (uris.isNotEmpty()) launchUpload { uploadUris(uris, target, shared = false) }
    }
    val folder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        uri ?: return@rememberLauncherForActivityResult
        val path = graph.files.realPath(uri)
        if (path == null) {
            graph.messenger.show(resources.getString(if (graph.files.hasAllFilesAccess) R.string.folder_not_local else R.string.folder_upload_needs_access))
            return@rememberLauncherForActivityResult
        }
        launchUpload {
            graph.transfers.upload(listOf(LocalSource(path, File(path).name, temporary = false)), target)
            graph.messenger.show(resources.getString(R.string.folder_upload_started, File(path).name))
        }
    }
    val camera = rememberLauncherForActivityResult(ActivityResultContracts.TakePicture()) { ok ->
        val f = photoPath?.let(::File)
        if (ok && f != null && f.length() > 0) {
            // Also in a new process, when the system stopped the one that started the camera.
            graph.files.claimCapture(f)
            graph.scope.launch {
                catching { graph.transfers.upload(listOf(LocalSource(f.absolutePath, f.name, temporary = true)), target) }.onFailure { e ->
                    // The photo is in no other place: it goes to the gallery.
                    val saved = withContext(Dispatchers.IO) { catching { graph.files.moveToGallery(f) }.isSuccess }
                    graph.messenger.show(if (saved) resources.getString(R.string.photo_saved_to_gallery) else resources.userMessage(e))
                }
            }
        } else if (f != null) {
            f.delete()
            f.parentFile?.delete()
        }
        photoPath = null
    }

    if (askTextName) {
        val invalid = stringResource(R.string.invalid_name)
        TextInputDialog(
            title = stringResource(R.string.new_text_file),
            label = stringResource(R.string.name),
            confirmLabel = stringResource(R.string.create),
            initial = "notes.txt",
            selectBaseName = true,
            onConfirm = { name ->
                launchUpload {
                    val file = withContext(Dispatchers.IO) { graph.files.uploadCopy(name).apply { writeText("") } }
                    graph.transfers.upload(listOf(LocalSource(file.absolutePath, name, temporary = true)), target)
                    graph.messenger.show(resources.getQuantityString(R.plurals.upload_started, 1, 1))
                }
            },
            onDismiss = { askTextName = false },
            validate = { invalidNameError(it, invalid) },
        )
    }

    return remember {
        fun pick(start: () -> Unit) {
            if (!graph.lock.startOutside(start)) graph.messenger.show(resources.getString(R.string.no_picker_app))
        }
        Uploader(
            pickFiles = { pick { files.launch(arrayOf("*/*")) } },
            pickFolder = {
                storage.ensure {
                    if (storage.granted) pick { folder.launch(null) }
                    else graph.messenger.show(resources.getString(R.string.folder_upload_needs_access))
                }
            },
            photo = {
                // A captured photo is the only original until its upload succeeds. Cache
                // eviction and a second capture must not remove or replace it. A folder for each
                // capture keeps the file name (the cloud name) clean.
                val dir = File(graph.files.capturesDir, java.util.UUID.randomUUID().toString()).apply { mkdirs() }
                val stamp = SimpleDateFormat("yyyyMMdd_HHmmss", Locale.ROOT).format(Date())
                val f = File(dir, "IMG_$stamp.jpg")
                photoPath = f.absolutePath
                graph.files.claimCapture(f)
                if (!graph.lock.startOutside { camera.launch(graph.files.shareUri(f)) }) {
                    dir.deleteRecursively()
                    photoPath = null
                    graph.messenger.show(resources.getString(R.string.no_camera_app))
                }
            },
            newText = { askTextName = true },
        )
    }
}

@Composable
fun UploadDestinationDialog(uris: List<Uri>, onDismiss: () -> Unit) {
    val graph = MegaGlassApp.graph
    val files = remember(uris) { uris.distinct() }
    // The names of the first shared files (the dialog shows three lines), so that the user sees
    // what the other app sends.
    val names by produceState<String?>(null, files) {
        value = withContext(Dispatchers.IO) {
            files.take(5).joinToString(", ") { uri -> displayName(graph.files.displayName(uri) ?: uri.lastPathSegment ?: "?").take(100) }
        }
    }
    // The app scope: the dialog leaves the composition before large files finish copying.
    FolderPickerDialog(
        title = pluralStringResource(R.plurals.upload_items, files.size, files.size),
        confirmLabel = stringResource(R.string.upload_here),
        onPick = { target -> launchUpload { uploadUris(files, target, shared = true) } },
        onDismiss = onDismiss,
        detail = names,
    )
}
