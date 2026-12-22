package app.megaglass.android.core.camera

import app.megaglass.android.core.storage.AppSettings
import app.megaglass.android.core.transfers.Direction
import app.megaglass.android.core.transfers.Purpose
import app.megaglass.android.core.transfers.TransferItem
import app.megaglass.android.core.transfers.TransferStatus
import app.megaglass.android.core.transfers.TransfersState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class CameraUploadsTest {
    @Test fun uploadNowWithChargingOnlyIsNotExpedited() {
        val request = CameraUploads.uploadRequest(AppSettings(cuRequireCharging = true), expedited = true)
        assertTrue(request.workSpec.constraints.requiresCharging())
        assertFalse(request.workSpec.expedited)
    }

    @Test fun uploadNowWithoutChargingOnlyIsExpedited() {
        assertTrue(CameraUploads.uploadRequest(AppSettings(), expedited = true).workSpec.expedited)
    }

    /** A work with a content trigger would wait for the next new photo after a retry or a stop. */
    @Test fun theUploadWorkHasNoContentTrigger() {
        assertTrue(CameraUploads.uploadRequest(AppSettings(), expedited = false).workSpec.constraints.contentUriTriggers.isEmpty())
    }

    @Test fun aCompleteBatchMovesTheMarkerToItsNewestItem() {
        assertEquals(30, nextMarker(marker = 5, done = listOf(10, 30, 20), unfinished = emptyList()))
    }

    @Test fun anUnfinishedItemKeepsTheMarkerBeforeIt() {
        assertEquals(19, nextMarker(marker = 5, done = listOf(10, 30), unfinished = listOf(40, 20)))
        // The marker does not go back for an item that was published late.
        assertEquals(50, nextMarker(marker = 50, done = emptyList(), unfinished = listOf(20)))
    }

    @Test fun aBatchWithoutItemsOfTheTypeDoesNotMoveItsMarker() {
        assertEquals(5, nextMarker(marker = 5, done = emptyList(), unfinished = emptyList()))
    }

    private fun upload(path: String, status: TransferStatus) =
        TransferItem(path.hashCode(), Direction.UPLOAD, path, path, 0, 0, status, 0, 1, 0, isFolder = false, appData = Purpose.CAMERA)

    private val paths = setOf("a", "b")

    @Test fun runningUploadsAreNotStalled() {
        val one = listOf(upload("a", TransferStatus.PAUSED), upload("b", TransferStatus.ACTIVE))
        assertNull(TransfersState(active = one).stall(paths))
        assertNull(TransfersState(active = one, overQuota = true).stall(paths))
    }

    @Test fun pausedUploadsAreStalled() {
        assertEquals(Stall.PAUSED, TransfersState(active = paths.map { upload(it, TransferStatus.PAUSED) }).stall(paths))
        assertEquals(Stall.PAUSED, TransfersState(active = paths.map { upload(it, TransferStatus.QUEUED) }, uploadsPaused = true).stall(paths))
    }

    @Test fun aSnapshotWithoutAllUploadsIsNotStalled() {
        assertNull(TransfersState(active = listOf(upload("a", TransferStatus.PAUSED))).stall(paths))
    }

    @Test fun aFullStorageIsAStallButADownloadQuotaIsNot() {
        val full = listOf(upload("a", TransferStatus.RETRYING), upload("b", TransferStatus.QUEUED))
        assertEquals(Stall.STORAGE_FULL, TransfersState(active = full, overQuota = true).stall(paths))
        assertNull(TransfersState(active = paths.map { upload(it, TransferStatus.QUEUED) }, overQuota = true).stall(paths))
    }
}
