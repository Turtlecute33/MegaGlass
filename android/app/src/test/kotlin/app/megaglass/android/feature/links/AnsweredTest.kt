package app.megaglass.android.feature.links

import app.megaglass.android.core.mega.MegaException
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import nz.mega.sdk.MegaError
import org.junit.Assert.*
import org.junit.Test

class AnsweredTest {
    @Test fun aRequestWithoutAnAnswerFailsAsANetworkError() = runBlocking {
        val error = runCatching { withTimeout(10_000) { answered(50) { awaitCancellation() } } }.exceptionOrNull()
        assertEquals(MegaError.API_EAGAIN, (error as MegaException).code)
    }

    @Test fun progressKeepsALongRequestAlive() = runBlocking {
        val result = answered(1_000) { progress ->
            repeat(8) {
                delay(200)
                progress()
            }
            "done"
        }
        assertEquals("done", result)
    }

    @Test fun anErrorOfTheRequestPasses() = runBlocking {
        val error = runCatching { answered<Unit>(10_000) { throw MegaException(MegaError.API_ENOENT, "Not found") } }.exceptionOrNull()
        assertEquals(MegaError.API_ENOENT, (error as MegaException).code)
    }
}
