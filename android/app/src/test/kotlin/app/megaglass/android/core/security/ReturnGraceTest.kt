package app.megaglass.android.core.security

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ReturnGraceTest {
    private var now = 1_000L
    private val grace = ReturnGrace(limitMs = 120_000, clock = { now })

    @Test fun aReturnWithoutAPickerLocks() {
        assertFalse(grace.consume())
    }

    @Test fun theGraceAppliesToOneReturnOnly() {
        grace.expect()
        grace.leave()
        now += 60_000
        assertTrue(grace.consume())
        assertFalse(grace.consume())
    }

    @Test fun anExpiredGraceStillLocks() {
        grace.expect()
        grace.leave()
        now += 120_000
        assertFalse(grace.consume())
    }

    @Test fun aPickerThatDidNotStopTheAppEndsTheGraceAtTheResume() {
        grace.expect()
        grace.leave()
        grace.resume()
        assertFalse(grace.consume())
    }

    @Test fun aPickerStartedAtTheResumeKeepsItsGrace() {
        // A settings page returns, and at the resume the app opens the folder picker.
        grace.expect()
        grace.leave()
        assertTrue(grace.consume())
        grace.expect()
        grace.resume()
        grace.leave()
        assertTrue(grace.consume())
    }

    @Test fun aPickerThatClosedAtOnceDoesNotKeepTheGraceForALaterExit() {
        // The picker closes within 700 ms: the process gets no stop and no start.
        grace.expect()
        grace.leave()
        grace.resume()
        now += 30_000
        grace.leave()
        assertFalse(grace.consume())
    }

    @Test fun aLaunchThatDidNotOpenDoesNotKeepTheGraceForALaterExit() {
        // No app can open the intent: no pause follows, and the user goes Home later.
        grace.expect()
        now += 30_000
        grace.leave()
        assertFalse(grace.consume())
    }

    @Test fun aLaunchFromTheBackgroundDoesNotKeepTheGrace() {
        // The app was already paused, so the other activity did not open.
        grace.leave()
        grace.expect()
        assertFalse(grace.consume())
    }

    @Test fun aNewIntentAfterTheStartTellsTheLockToCheck() {
        // Picker open, Home, then the launcher icon: the start uses the grace, then the new intent comes.
        grace.expect()
        grace.leave()
        assertTrue(grace.consume())
        assertTrue(grace.cancel())
        assertFalse(grace.cancel())
    }

    @Test fun aNewIntentBeforeTheStartEndsTheGrace() {
        grace.expect()
        grace.leave()
        assertFalse(grace.cancel())
        assertFalse(grace.consume())
    }

    @Test fun aNewIntentAfterTheResumeDoesNotLock() {
        // The return from the picker is complete; a link that comes later is not a return.
        grace.expect()
        grace.leave()
        assertTrue(grace.consume())
        grace.resume()
        assertFalse(grace.cancel())
    }

    @Test fun aNewIntentWithoutAGraceDoesNotLock() {
        assertFalse(grace.consume())
        assertFalse(grace.cancel())
    }
}
