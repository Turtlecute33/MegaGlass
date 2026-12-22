package app.megaglass.android.core.storage

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

/**
 * The unsaved texts of the text editor, a file in [root] for each cloud file. Not in the cache:
 * Android deletes cache files when space is low.
 */
class TextDrafts(private val root: File, private val scope: CoroutineScope) {
    /** One at a time, in the order of the calls. */
    private val io = Dispatchers.IO.limitedParallelism(1)

    suspend fun read(key: String): String? = withContext(io) { File(root, key).takeIf { it.isFile }?.readText() }

    /** Null removes the draft. */
    fun write(key: String, text: String?): Job = scope.launch(io) {
        val file = File(root, key)
        if (text == null) {
            file.delete()
            return@launch
        }
        val tmp = File(root.ensureDirectory(), "$key.tmp")
        tmp.writeText(text)
        replaceFile(tmp, file)
    }

    /** Gives each draft its new key: null removes it. A draft that has the new key already stays. */
    suspend fun rekey(newKey: (key: String) -> String?): Unit = withContext(io) {
        root.listFiles()?.forEach { file ->
            val key = newKey(file.name)
            if (key == file.name) return@forEach
            val target = key?.let { File(root, it) }
            if (target == null || target.exists() || !file.renameTo(target)) file.delete()
        }
    }

    suspend fun clear() {
        withContext(io) { root.deleteRecursively() }
    }
}
