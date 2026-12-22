package app.megaglass.android.feature.sync

import app.megaglass.android.R
import nz.mega.sdk.MegaEvent
import nz.mega.sdk.MegaSyncStall.SyncPathProblem
import nz.mega.sdk.MegaSyncStall.SyncStallReason
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class SyncTextsTest {
    @Test fun aPathProblemTellsMoreThanTheReason() {
        assertEquals(
            R.string.stall_name_too_long,
            stallText(SyncStallReason.DownloadIssue, listOf(SyncPathProblem.NoProblem, SyncPathProblem.NameTooLongForFilesystem)),
        )
    }

    @Test fun whatTheUserDidIsNotTheCause() {
        assertEquals(
            R.string.stall_delete,
            stallText(SyncStallReason.CannotPerformDeletion, listOf(SyncPathProblem.DeletedOrMovedByUser, SyncPathProblem.FileFolderDeletedByUser)),
        )
    }

    @Test fun anUnknownReasonHasAGeneralText() {
        assertEquals(R.string.stall_other, stallText(SyncStallReason.FileIssue, emptyList()))
    }

    @Test fun eachOtherReasonAndProblemHasItsText() {
        val reasons = (2..13).map { stallText(SyncStallReason.swigToEnum(it), emptyList()) }
        assertEquals(12, (reasons - R.string.stall_other).toSet().size)
        for (value in (1..30) - listOf(14, 15, 19)) {
            val text = stallText(SyncStallReason.FileIssue, listOf(SyncPathProblem.swigToEnum(value)))
            assert(text != R.string.stall_other) { "problem $value" }
        }
    }

    @Test fun onlyADatabaseErrorStopsTheSyncs() {
        assertEquals(R.string.sync_stopped_full, syncsStoppedText(MegaEvent.REASON_ERROR_DB_FULL))
        assertEquals(R.string.sync_stopped_data, syncsStoppedText(MegaEvent.REASON_ERROR_DB_IO_FAILURE))
        assertNull(syncsStoppedText(MegaEvent.REASON_ERROR_NO_JSCD))
        assertNull(syncsStoppedText(MegaEvent.REASON_ERROR_REGENERATE_JSCD))
    }
}
