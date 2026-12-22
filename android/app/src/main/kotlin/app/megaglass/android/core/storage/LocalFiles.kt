package app.megaglass.android.core.storage

import app.megaglass.android.core.util.FileType
import app.megaglass.android.core.util.catching

import android.content.ContentResolver
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Environment
import android.os.Process
import android.os.storage.StorageManager
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.system.ErrnoException
import android.system.OsConstants
import androidx.core.content.FileProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

/**
 * [path] is a file path or a content:// URI, which the SDK reads through FileWrapper.
 * [temporary] sources are private copies removed only after a successful upload.
 */
data class LocalSource(val path: String, val name: String, val temporary: Boolean) {
    val isContentUri: Boolean get() = isContentUri(path)
}

/** The device has not enough free space for a private copy. */
class NoSpaceException : IOException("Not enough free space")

/** Local file system helpers: real paths for content URIs, download folders, sharing. */
class LocalFiles(private val context: Context) {

    val hasAllFilesAccess: Boolean get() = Environment.isExternalStorageManager()

    /** Download/MegaGlass with all-files access, otherwise the app's own external folder. */
    fun defaultDownloadDir(): File =
        if (hasAllFilesAccess) {
            File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "MegaGlass")
        } else {
            context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: File(context.filesDir, "downloads")
        }

    fun downloadDir(settings: AppSettings): File =
        (settings.downloadDir?.let(::File)?.takeIf { hasAllFilesAccess } ?: defaultDownloadDir()).apply { mkdirs() }

    /** [dir] as file managers show it: relative to the device storage, for example Download/MegaGlass. */
    fun displayPath(dir: File): String =
        dir.absolutePath.removePrefix(Environment.getExternalStorageDirectory().absolutePath + File.separator)

    /** Folder for files opened with other apps; cleared from the cache settings. */
    val openDir: File get() = File(context.cacheDir, "open").apply { mkdirs() }

    /**
     * Private copies for uploads, a folder each. Not in the cache: Android deletes cache files when
     * space is low, also while an upload or its Retry still needs them.
     */
    val uploadsDir: File get() = File(context.filesDir, "uploads")

    /** The folders with private copies for uploads. An update can find queued copies in the cache. */
    val uploadRoots: List<File> get() = listOf(uploadsDir, File(context.cacheDir, "uploads"), File(context.cacheDir, "edit"))

    /** A new private file for an upload with the cloud name [name], in a folder of its own. */
    fun uploadCopy(name: String): File =
        File(File(uploadsDir, UUID.randomUUID().toString()).ensureDirectory(), localFileName(name))

    /** Upload copies older than this run belong to an earlier process. */
    private val startedAt = System.currentTimeMillis()

    /**
     * Returns a path the SDK can read for [uri]. With all-files access, a URI from the app's own
     * pickers maps to a real path, which avoids a copy. Other content is copied into [uploadsDir].
     * A URI [shared] by another app is always read through the content resolver, so that the
     * sender's access applies: a path, document ID or _data value from the sender can name a
     * file that only this app can read.
     */
    suspend fun resolveForUpload(uri: Uri, shared: Boolean): LocalSource? = withContext(Dispatchers.IO) {
        if (uri.scheme != ContentResolver.SCHEME_CONTENT) return@withContext null
        // "userId@authority" also names the app's own provider.
        val authority = uri.authority?.substringAfterLast('@')
        if (authority == context.packageName + ".files") return@withContext null
        // This app can read all of MediaStore, so a MediaStore URI alone proves nothing. Android
        // always records a grant for a real share of such a URI (the provider forces URI
        // permissions); a URI that the sender only wrote into the intent has none.
        if (shared && authority == MediaStore.AUTHORITY && !hasGrant(uri)) return@withContext null
        val name = displayName(uri) ?: "file-${System.currentTimeMillis()}"
        if (!shared) realPath(uri)?.let { path ->
            val f = File(path)
            if (f.isFile && f.canRead()) return@withContext LocalSource(f.absolutePath, f.name, temporary = false)
        }
        // A copy that cannot fit fails now, not after it has filled the storage.
        size(uri)?.let(::reserve)
        val target = uploadCopy(name)
        try {
            context.contentResolver.openInputStream(uri)?.use { input ->
                target.outputStream().use { copy(input, it) }
            } ?: throw IOException("Cannot read shared file")
            LocalSource(target.absolutePath, name, temporary = true)
        } catch (e: Exception) {
            target.parentFile?.deleteRecursively()
            throw if ((e.cause as? ErrnoException)?.errno == OsConstants.ENOSPC) NoSpaceException() else e
        }
    }

    /** In blocks, so that a cancelled upload stops before the end of a large file. */
    private suspend fun copy(input: InputStream, output: OutputStream) {
        val buffer = ByteArray(1 shl 20)
        while (true) {
            currentCoroutineContext().ensureActive()
            val read = input.read(buffer)
            if (read < 0) return
            output.write(buffer, 0, read)
        }
    }

    private fun hasGrant(uri: Uri) =
        context.checkUriPermission(uri, Process.myPid(), Process.myUid(), Intent.FLAG_GRANT_READ_URI_PERMISSION) == PackageManager.PERMISSION_GRANTED

    /**
     * Keeps the read access to [uri] after the activity that got it from a share or a picker
     * closes, until [dropAccess]. A URI without a grant gets none: see [resolveForUpload].
     */
    fun keepAccess(uri: Uri) {
        if (hasGrant(uri)) catching { context.grantUriPermission(context.packageName, uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
    }

    fun dropAccess(uri: Uri) {
        catching { context.revokeUriPermission(context.packageName, uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
    }

    /** Makes [bytes] free for a private copy: Android removes cached data for it when necessary. */
    private fun reserve(bytes: Long) {
        val storage = context.getSystemService(StorageManager::class.java)
        val volume = storage.getUuidForPath(context.filesDir)
        try {
            storage.allocateBytes(volume, bytes)
        } catch (_: IOException) {
            throw NoSpaceException()
        }
    }

    private fun size(uri: Uri): Long? = catching {
        context.contentResolver.query(uri, arrayOf(OpenableColumns.SIZE), null, null, null)?.use { c ->
            if (c.moveToFirst() && !c.isNull(0)) c.getLong(0) else null
        }
    }.getOrNull()

    /** A file in the private storage of this app: a share from another app must not upload it. */
    private fun isPrivate(file: File): Boolean {
        return overlapsPrivateStorage(file, context.dataDir) ||
            overlapsPrivateStorage(file, context.createDeviceProtectedStorageContext().dataDir)
    }

    fun displayName(uri: Uri): String? = catching {
        context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
            if (c.moveToFirst()) c.getString(0) else null
        }
    }.getOrNull()

    /** Real file path behind a content URI, when it can be found. Only with all-files access, else null. */
    fun realPath(uri: Uri): String? = queryRealPath(uri)?.takeUnless { isPrivate(File(it)) }

    private fun queryRealPath(uri: Uri): String? {
        if (!hasAllFilesAccess) return null
        catching {
            val document = DocumentsContract.isDocumentUri(context, uri)
            // A document in a tree has both IDs: its own comes first.
            val documentId = when {
                document -> DocumentsContract.getDocumentId(uri)
                DocumentsContract.isTreeUri(uri) -> DocumentsContract.getTreeDocumentId(uri)
                else -> null
            }
            if (documentId != null && uri.authority == "com.android.externalstorage.documents") {
                val parts = documentId.split(":", limit = 2)
                if (parts.size == 2) {
                    val base = if (parts[0].equals("primary", true)) Environment.getExternalStorageDirectory().path
                    else "/storage/${parts[0]}"
                    return "$base/${parts[1]}"
                }
            }
            if (documentId != null && uri.authority == "com.android.providers.downloads.documents") {
                downloadsPath(documentId)?.let { return it }
            }
            if (document && uri.authority == "com.android.providers.media.documents") {
                val (type, id) = DocumentsContract.getDocumentId(uri).split(":", limit = 2).let { it[0] to it.getOrNull(1) }
                val base = when (type) {
                    "image" -> MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                    "video" -> MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                    "audio" -> MediaStore.Audio.Media.EXTERNAL_CONTENT_URI
                    else -> MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL)
                }
                id?.toLongOrNull()?.let { dataColumn(android.content.ContentUris.withAppendedId(base, it)) }?.let { return it }
            }
            // Only MediaStore: the _data value of another provider can name any file.
            if (uri.authority == MediaStore.AUTHORITY) dataColumn(uri)?.let { return it }
        }
        return null
    }

    /** Downloads provider IDs: "raw:" holds the path, "msf:" is a MediaStore row. */
    private fun downloadsPath(id: String): String? = when {
        id.startsWith("raw:") -> id.removePrefix("raw:")
        id.startsWith("msf:") -> id.removePrefix("msf:").toLongOrNull()
            ?.let { dataColumn(MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL, it)) }
        else -> null
    }

    @Suppress("DEPRECATION")
    private fun dataColumn(uri: Uri): String? = catching {
        context.contentResolver.query(uri, arrayOf(MediaStore.MediaColumns.DATA), null, null, null)?.use { c ->
            if (c.moveToFirst()) c.getString(0) else null
        }
    }.getOrNull()

    /**
     * Removes upload copies and text editor save copies that no upload in the SDK queue ([inUse])
     * reads. Copies of this run stay, for Retry, unless [all]; then only the copies of the last
     * minutes stay.
     */
    fun cleanUploadTemp(inUse: Set<String>, all: Boolean = false) {
        val before = if (all) System.currentTimeMillis() - 120_000 else startedAt
        uploadRoots.forEach { removeUploadCopies(it, inUse, before) }
    }

    /** Photos from "Take photo", a folder each, until their upload succeeds. */
    val capturesDir: File get() = File(context.filesDir, "pending-uploads")

    /** Photos from "Take photo" that this process waits for or uploads: they stay for Retry. */
    private val captures: MutableSet<String> = ConcurrentHashMap.newKeySet()

    /** [photo] belongs to this process: the camera app has it open, or it uploads. */
    fun claimCapture(photo: File) {
        captures += photo.absolutePath
    }

    /**
     * Moves the photos that no upload reads ([inUse]) to the gallery: their upload failed, was
     * cancelled, or never started. Photos of this process ([claimCapture]) stay, and so do photos
     * of the last minutes: the camera can return them to a new process, and their folder screen
     * uploads them when the session is ready. With [all] (logout), every photo goes, and empty
     * folders stay. Returns how many it moved.
     */
    @Synchronized
    fun rescueCaptures(inUse: Set<String>, all: Boolean = false): Int {
        val now = System.currentTimeMillis()
        val leftovers = if (all) leftoverCaptures(capturesDir, inUse, now, emptyBefore = 0)
        else leftoverCaptures(capturesDir, inUse + captures, now - RECENT_CAPTURE_MS, now - OPEN_CAPTURE_MS)
        return leftovers.count { catching { moveToGallery(it) }.isSuccess }
    }

    /** Moves a photo from [capturesDir] to Pictures/MegaGlass, where the user owns it. */
    fun moveToGallery(photo: File) {
        val resolver = context.contentResolver
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, photo.name)
            put(MediaStore.MediaColumns.MIME_TYPE, FileType.mimeType(photo.name))
            put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/MegaGlass")
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        val uri = resolver.insert(MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY), values)
            ?: throw IOException("Cannot save the photo")
        try {
            (resolver.openOutputStream(uri) ?: throw IOException("Cannot save the photo")).use { out ->
                photo.inputStream().use { it.copyTo(out) }
            }
            // A row that stays pending is not in the gallery, and MediaStore deletes it later:
            // the capture must stay then.
            if (resolver.update(uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null) != 1) {
                throw IOException("Cannot save the photo")
            }
        } catch (e: Exception) {
            catching { resolver.delete(uri, null, null) }
            throw e
        }
        photo.delete()
        photo.parentFile?.delete()
    }

    /**
     * content:// URI for a local file, for sharing and "open with". The SDK names the files inside
     * a downloaded folder: other apps get the name without direction marks, as this app shows it.
     */
    fun shareUri(file: File): Uri {
        val authority = context.packageName + ".files"
        val name = localFileName(file.name)
        return if (name == file.name) FileProvider.getUriForFile(context, authority, file)
        else FileProvider.getUriForFile(context, authority, file, name)
    }

    private companion object {
        /** A photo saved this recently can still be on its way to the upload: a slow login takes minutes. */
        const val RECENT_CAPTURE_MS = 10 * 60_000L
        /** A capture folder without a photo this recent: the camera app can still be open. */
        const val OPEN_CAPTURE_MS = 60 * 60_000L
    }
}
