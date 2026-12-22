package app.megaglass.android.core.storage

import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption

// The joiners U+200C and U+200D stay: they do not change the direction, and Persian text and
// emoji sequences need them.
private fun Char.isDirectionMark() =
    this == '\u061C' || this == '\u200B' || this in '\u200E'..'\u200F' || this in '\u202A'..'\u202E' ||
        this in '\u2060'..'\u2069' || this == '\uFEFF'

private fun Char.isControl() = this <= '\u001F' || this in '\u007F'..'\u009F' || this == '\u2028' || this == '\u2029'

/**
 * Whoever uploads a file chooses its name. Direction marks can show "invoice<U+202E>fdp.apk" as
 * "invoicekpa.pdf", and control characters and line breaks can hide a part of a name. Names on
 * screen and on disk drop the marks and replace the controls with U+FFFD.
 */
fun displayName(name: String): String {
    if (name.none { it.isDirectionMark() || it.isControl() }) return name
    return buildString { for (c in name) if (!c.isDirectionMark()) append(if (c.isControl()) '\uFFFD' else c) }
}

/**
 * [name] as a single path component, with no other change: the name of an upload in the cloud.
 * An edited file must keep its exact name, so that its upload replaces it.
 */
fun pathComponent(name: String): String =
    name.replace('/', '_').replace('\\', '_').replace('\u0000', '_')
        .takeUnless { it.isEmpty() || it == "." || it == ".." } ?: "file"

/**
 * Names supplied by cloud nodes and document providers, for files on this device. A name
 * longer than [SHORT_NAME_BYTES] is cut to that length; the extension stays. The rest of the
 * 255 bytes that Android file systems allow is for the " (1)" of a name collision.
 * The SDK writes a dot at the end as "%2e": without it, a download is at the path that was asked for.
 */
fun localFileName(name: String): String {
    val local = shortName(pathComponent(displayName(name)))
    return if (local.endsWith('.')) local.dropLast(1) + '_' else local
}

private const val SHORT_NAME_BYTES = 240

private fun utf8Length(codePoint: Int) = when {
    codePoint < 0x80 -> 1
    codePoint < 0x800 -> 2
    codePoint < 0x10000 -> 3
    else -> 4
}

private fun utf8Length(s: String) = s.toByteArray(Charsets.UTF_8).size

private fun shortName(name: String): String {
    if (utf8Length(name) <= SHORT_NAME_BYTES) return name
    val dot = name.lastIndexOf('.')
    val extension = if (dot > 0 && utf8Length(name.substring(dot)) <= 16) name.substring(dot) else ""
    val budget = SHORT_NAME_BYTES - utf8Length(extension)
    val base = StringBuilder()
    var bytes = 0
    var i = 0
    // Cut between code points, so that no character is split.
    while (i < name.length - extension.length) {
        val c = name.codePointAt(i)
        if (bytes + utf8Length(c) > budget) break
        base.appendCodePoint(c)
        bytes += utf8Length(c)
        i += Character.charCount(c)
    }
    return base.toString() + extension
}

fun isContentUri(path: String): Boolean = path.startsWith("content://")

fun File.ensureDirectory(): File = apply {
    // mkdirs() is also false when another thread made the folder first.
    if (!isDirectory && !mkdirs() && !isDirectory) throw IOException("Cannot create folder: $name")
}

/** Includes parent directories: recursively uploading an ancestor also exposes private data. */
fun overlapsPrivateStorage(file: File, privateRoot: File): Boolean = try {
    val source = file.canonicalFile.toPath()
    val root = privateRoot.canonicalFile.toPath()
    source.startsWith(root) || root.startsWith(source)
} catch (_: IOException) { true }

/** Preserve both files on a name collision, including collisions inside a queued batch. */
fun availableName(name: String, folder: Boolean = false, occupied: (String) -> Boolean): String {
    if (!occupied(name)) return name
    val dot = if (folder) -1 else name.lastIndexOf('.').takeIf { it > 0 } ?: -1
    val base = if (dot >= 0) name.substring(0, dot) else name
    val extension = if (dot >= 0) name.substring(dot) else ""
    var number = 1
    while (true) {
        val candidate = "$base (${number++})$extension"
        if (!occupied(candidate)) return candidate
    }
}

/**
 * Removes the upload copies in [root] (a folder each) that no path in [inUse] reads and that
 * were last written before [before]: newer copies can still be in preparation.
 */
fun removeUploadCopies(root: File, inUse: Set<String>, before: Long) {
    root.listFiles()?.forEach { dir ->
        val prefix = dir.absolutePath + File.separator
        if (inUse.any { it == dir.absolutePath || it.startsWith(prefix) }) return@forEach
        if (dir.walkTopDown().all { it.lastModified() < before }) dir.deleteRecursively()
    }
}

/**
 * The photos in [root] (a folder each) that no path in [inUse] reads and that were last written
 * before [before]. A folder without a photo is removed when it was last written before
 * [emptyBefore]: until then the camera app can still be open and save the photo into it.
 */
fun leftoverCaptures(root: File, inUse: Set<String>, before: Long, emptyBefore: Long): List<File> {
    val photos = ArrayList<File>()
    root.listFiles()?.forEach { dir ->
        val prefix = dir.absolutePath + File.separator
        if (inUse.any { it == dir.absolutePath || it.startsWith(prefix) }) return@forEach
        val saved = dir.listFiles().orEmpty().filter { it.isFile && it.length() > 0 }
        val cutoff = if (saved.isEmpty()) emptyBefore else before
        if (!dir.walkTopDown().all { it.lastModified() < cutoff }) return@forEach
        if (saved.isEmpty()) dir.deleteRecursively() else photos += saved
    }
    return photos
}

/** Commits a completed private file without first deleting the previous copy. */
fun replaceFile(source: File, target: File) {
    Files.move(source.toPath(), target.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
}

fun privateCacheKey(value: String): String = java.security.MessageDigest.getInstance("SHA-256")
    .digest(value.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }

/** The SDK writes a download into ".getxfer.<pid>.<number>.mega" next to its target. */
private const val SDK_STAGING = ".getxfer."

/**
 * Trim copies that can be fetched again, protecting recent readers and the staging files of the
 * SDK: a paused download continues in its file at any age, and the SDK deletes that file itself.
 * It reads the size and time of each file once, and over [budget] it trims to 80 % of it, so
 * that the next trim does not start after only a few writes (MEGAGLASS-PERF-008).
 */
fun trimImageCache(root: File, budget: Long, now: Long = System.currentTimeMillis()) {
    val files = root.walkTopDown().filter { it.isFile }.map { Triple(it, it.length(), it.lastModified()) }.toList()
    var bytes = files.sumOf { it.second }
    if (bytes <= budget) return
    val target = budget * 8 / 10
    for ((file, size, time) in files.filter { !it.first.name.startsWith(SDK_STAGING) && it.third < now - 120_000 }.sortedBy { it.third }) {
        // A reader can have renewed the time meanwhile.
        if (file.lastModified() == time && file.delete()) bytes -= size
        if (bytes <= target) break
    }
}

/**
 * Removes the ".part" files in [root] last written before [before]. The SDK writes the file of
 * a cancelled image request when the request finishes, after its reader has gone.
 */
fun removeStaleParts(root: File, before: Long) {
    root.walkTopDown().filter { it.isFile && it.name.endsWith(".part") && it.lastModified() < before }.forEach { it.delete() }
}

/** Only app-owned upload copies may be removed after the SDK confirms success. */
fun deleteUploadCopy(file: File, roots: List<File>) {
    val source = file.canonicalFile
    require(roots.any { source.toPath().startsWith(it.canonicalFile.toPath()) && source != it.canonicalFile }) {
        "Upload source is outside private temporary storage"
    }
    if (source.exists() && (!source.isFile || !source.delete())) throw IOException("Cannot remove upload copy")
    val parent = source.parentFile
    if (parent != null && roots.none { parent == it.canonicalFile } && parent.list()?.isEmpty() == true) parent.delete()
}

/** A byte count alone does not prove that the SDK finished and verified a download. */
object VerifiedFiles {
    private fun marker(file: File): File {
        val key = privateCacheKey(file.name)
        return File(file.parentFile, ".verified-$key")
    }

    fun contains(file: File, size: Long): Boolean {
        if (!file.isFile || file.length() != size) return false
        val marker = marker(file)
        return marker.isFile && runCatching { marker.readText() == "$size:${file.lastModified()}" }.getOrDefault(false)
    }

    /** As [contains], and renews the time of the copy, so that a trim removes it last. */
    fun reuse(file: File, size: Long): Boolean {
        if (!contains(file, size)) return false
        val time = file.lastModified()
        // Without free space the copy keeps its old time, and stays valid.
        runCatching {
            file.setLastModified(System.currentTimeMillis())
            mark(file)
        }.onFailure { file.setLastModified(time) }
        return true
    }

    fun forget(file: File) { marker(file).delete() }

    fun mark(file: File) {
        if (!file.isFile) throw IOException("Downloaded file is missing")
        val target = marker(file)
        val tmp = File.createTempFile("verified", ".tmp", file.parentFile)
        try {
            tmp.writeText("${file.length()}:${file.lastModified()}")
            replaceFile(tmp, target)
        } finally {
            tmp.delete()
        }
    }
}
