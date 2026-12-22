package app.megaglass.android.core

import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.take
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class MessengerTest {
    private val messenger = Messenger()

    @Test fun messagesWaitForTheUiAndTheNewestStay() = runBlocking {
        (1..20).forEach { messenger.show("$it") }
        assertEquals((5..20).map { "$it" }, messenger.messages.take(16).toList().map { it.text })
    }

    @Test fun clearForgetsOnlyEarlierMessages() = runBlocking {
        messenger.show("before")
        messenger.clear()
        messenger.show("after")
        assertTrue(messenger.isCleared(messenger.messages.first()))
        assertFalse(messenger.isCleared(messenger.messages.first()))
    }
}
