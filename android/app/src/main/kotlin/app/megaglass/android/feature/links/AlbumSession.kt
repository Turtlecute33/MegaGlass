package app.megaglass.android.feature.links

import app.megaglass.android.core.mega.Mega
import app.megaglass.android.core.mega.await
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import nz.mega.sdk.MegaRequest

/**
 * The public album of one link in the main SDK instance. The SDK has only one open at a time, and
 * only the files of that one can download or be copied. The newest use wins: an album that another
 * link replaced opens again with [claim].
 */
class AlbumSession(private val mega: Mega, private val url: String) {
    /** The value of [Mega.publicSetOwner] while this album is the open one. */
    private var owner: Long? = null
    private val uses = MutableStateFlow(0)

    /** Opens the album. [read] gets the request with its elements, before another album can take its place. */
    suspend fun <T> open(read: suspend (MegaRequest) -> T): T = mega.publicSetLock.withLock { read(fetch()) }

    /** Opens the album again when another link took its place. Call before the SDK reads one of its files. */
    suspend fun claim() {
        mega.publicSetLock.withLock { if (owner != mega.publicSetOwner) fetch() }
    }

    /** Keeps the album open until the returned function runs, also after [close]. */
    fun hold(): () -> Unit {
        uses.update { it + 1 }
        return { uses.update { it - 1 } }
    }

    /** Closes the album in the SDK when its downloads and imports have ended. */
    suspend fun close() {
        uses.first { it == 0 }
        mega.publicSetLock.withLock {
            if (owner == mega.publicSetOwner) withContext(Dispatchers.IO) { mega.api.stopPublicSetPreview() }
        }
    }

    /**
     * Not cancellable: until the first request for an album ends, the SDK answers a second one with
     * an empty album.
     */
    private suspend fun fetch(): MegaRequest = withContext(NonCancellable + Dispatchers.IO) {
        owner = ++mega.publicSetOwner
        try {
            answered(ANSWER_MS) { mega.api.await { fetchPublicSet(url, it) } }
        } catch (e: Exception) {
            owner = null
            mega.api.stopPublicSetPreview()
            throw e
        }
    }
}

/** For one small request. */
internal const val ANSWER_MS = 90_000L
