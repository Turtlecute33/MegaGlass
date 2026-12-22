package app.megaglass.android.core.storage

import java.io.File
import java.io.IOException
import java.util.UUID

/** A download stays in staging until the SDK confirms the complete top-level transfer. */
internal class OfflineFiles(private val root: File) {
    private val pending get() = File(root, ".pending").ensureDirectory()

    private fun staged(id: String): File {
        require(isSafeId(id))
        return File(pending, id)
    }

    /** Staging for download [id] of node [key]. The key file shows that the download was not removed since. */
    fun stage(id: String, key: String): File {
        val dir = staged(id).ensureDirectory()
        File(dir, KEY_FILE).writeText(key)
        return File(dir, "data").ensureDirectory()
    }

    /** Node key of a staged download, or null when it was discarded. */
    fun stagedKey(id: String): String? = runCatching { File(staged(id), KEY_FILE).readText() }.getOrNull()

    fun stagedIds(): List<String> = pending.list().orEmpty().filter(::isSafeId)

    fun entry(key: String): File? {
        val dir = File(root, key)
        val marker = File(dir, ".complete")
        if (!marker.isFile) return null
        val name = runCatching { marker.readText() }.getOrNull() ?: return null
        if (!isSingleComponent(name)) return null
        return File(File(dir, "data"), name).takeIf { it.exists() }
    }

    fun keys(): Set<String> = root.listFiles().orEmpty()
        .filter { !it.name.startsWith('.') && entry(it.name) != null }.map { it.name }.toSet()

    fun commit(id: String, key: String) {
        val staged = staged(id)
        val files = File(staged, "data").listFiles().orEmpty()
        if (files.size != 1) throw IOException("Offline download is incomplete")
        File(staged, ".complete").writeText(files.single().name)
        val target = File(root, key)
        // Keep existing data, including copies from earlier versions without completion metadata,
        // until the new copy is in place. It must not be lost because a replacement failed.
        if (target.exists()) {
            val backup = File(root, "$PREVIOUS$key-${UUID.randomUUID()}")
            if (!target.renameTo(backup)) throw IOException("Cannot preserve previous offline copy")
            if (!staged.renameTo(target)) {
                backup.renameTo(target)
                throw IOException("Cannot save offline copy")
            }
            backup.deleteRecursively()
        } else if (!staged.renameTo(target)) throw IOException("Cannot save offline copy")
        // Last: until the rename, the key is the only record that this download was asked for.
        File(target, KEY_FILE).delete()
    }

    /** The key goes first: a process stop in the middle must not start a cancelled download again. */
    fun discard(id: String): Boolean {
        val dir = staged(id)
        File(dir, KEY_FILE).delete()
        return dir.deleteRecursively()
    }

    /**
     * Deletes the copy of [key] in staging, so that a process stop in the middle leaves no partial
     * copy that looks complete: staging without a key is discarded at the next start.
     */
    fun remove(key: String): Boolean {
        val dir = File(root, key)
        if (!dir.exists()) return true
        File(dir, KEY_FILE).delete()
        val id = UUID.randomUUID().toString()
        return dir.renameTo(staged(id)) && discard(id)
    }

    /** Deletes all copies and all staging. */
    fun clear(): Boolean {
        root.list().orEmpty().filter { !it.startsWith('.') }.forEach(::remove)
        stagedIds().forEach(::discard)
        return root.deleteRecursively()
    }

    /** Removes the previous copies of [key] that an interrupted [commit] left. */
    fun removePrevious(key: String) {
        root.listFiles().orEmpty().filter { it.name.startsWith("$PREVIOUS$key-") }.forEach { it.deleteRecursively() }
    }

    /**
     * A process stop between the two renames of [commit] leaves only the previous copy: it goes
     * back. A stop after them leaves a previous copy that is not needed any more.
     */
    fun recover() {
        for (backup in root.listFiles().orEmpty().filter { it.name.startsWith(PREVIOUS) }) {
            // ".previous-<key>-<36-character UUID>"
            val key = backup.name.removePrefix(PREVIOUS).dropLast(37)
            val target = File(root, key)
            if (!key.startsWith('.') && isSingleComponent(key) && !target.exists()) {
                if (!backup.renameTo(target)) throw IOException("Cannot restore offline copy")
            } else {
                backup.deleteRecursively()
            }
        }
    }

    companion object {
        private const val KEY_FILE = ".key"
        private const val PREVIOUS = ".previous-"

        fun isSafeId(id: String) = id.matches(Regex("[A-Za-z0-9_-]+"))

        /** Only the structure: copies of earlier versions keep names that the current rules would change. */
        fun isSingleComponent(name: String) = name.isNotEmpty() && name != "." && name != ".." && '/' !in name && '\u0000' !in name
    }
}
