package app.megaglass.android.feature.links

import app.megaglass.android.core.mega.MegaException
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import nz.mega.sdk.MegaError

/**
 * Runs an SDK [request] with a time limit: without a network the SDK repeats it and never answers.
 * After [limitMs] without an answer or a call of `progress`, it fails with a network error.
 */
internal suspend fun <T> answered(limitMs: Long, request: suspend (progress: () -> Unit) -> T): T = coroutineScope {
    val progress = Channel<Unit>(Channel.CONFLATED)
    val watchdog = launch {
        while (withTimeoutOrNull(limitMs) { progress.receive() } != null) Unit
        throw MegaException(MegaError.API_EAGAIN, "No answer", fromSdk = true)
    }
    try {
        request { progress.trySend(Unit) }
    } finally {
        watchdog.cancel()
    }
}
