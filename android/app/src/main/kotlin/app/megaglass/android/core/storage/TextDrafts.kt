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

    suspend fun keepOnly(wanted: (key: String) -> Boolean): Unit = withContext(io) {
        root.listFiles()?.forEach { if (!wanted(it.name)) it.delete() }
    }

    suspend fun clear() {
        withContext(io) { root.deleteRecursively() }
    }
}
