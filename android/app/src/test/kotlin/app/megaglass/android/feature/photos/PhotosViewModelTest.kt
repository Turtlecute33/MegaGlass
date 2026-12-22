package app.megaglass.android.feature.photos

import app.megaglass.android.core.mega.NodeItem
import app.megaglass.android.core.util.FileType
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant
import java.time.LocalDate
import java.util.TimeZone

class PhotosViewModelTest {
    private fun media(time: String, type: FileType = FileType.IMAGE): MediaItem {
        val seconds = Instant.parse(time).epochSecond
        return MediaItem(
            NodeItem(
                handle = seconds, parentHandle = 1, name = "a", isFolder = false, type = type, size = 1, modified = seconds, created = seconds,
                hasThumbnail = false, hasPreview = false, isFavourite = false, label = 0, isExported = false, isOutShare = false,
                isInShare = false, isTakenDown = false, isSensitive = false, duration = -1,
            ),
            seconds,
        )
    }

    /** In Newfoundland, clocks went back from 00:01 to 23:01 of the day before. */
    @Test fun aDayThatRepeatsHasOneSection() {
        val zone = TimeZone.getDefault()
        TimeZone.setDefault(TimeZone.getTimeZone("America/St_Johns"))
        try {
            val photos = listOf("2010-11-07T04:00:00Z", "2010-11-07T02:31:30Z", "2010-11-07T02:30:30Z").map { media(it) }
            val sections = PhotosViewModel.group(photos)
            assertEquals(listOf(LocalDate.of(2010, 11, 7), LocalDate.of(2010, 11, 6)), sections.map { it.day })
            assertEquals(listOf(2, 1), sections.map { it.items.size })
        } finally {
            TimeZone.setDefault(zone)
        }
    }

    @Test fun theFilterSelectsTheType() {
        val photo = media("2026-01-02T12:00:00Z")
        val video = media("2026-01-01T12:00:00Z", FileType.VIDEO)
        fun shown(filter: MediaFilter) = PhotosViewModel.group(listOf(photo, video), filter).flatMap { it.items }
        assertEquals(listOf(photo, video), shown(MediaFilter.ALL))
        assertEquals(listOf(photo), shown(MediaFilter.PHOTOS))
        assertEquals(listOf(video), shown(MediaFilter.VIDEOS))
    }

    @Test fun changesThatDoNotStopStillReload() = runBlocking {
        val changes = MutableSharedFlow<Unit>()
        var reloads = 0
        val collector = launch(start = CoroutineStart.UNDISPATCHED) { changes.collectPaced(settleMs = 30, pauseMs = 30) { reloads++ } }
        var sent = 0
        withTimeout(10_000) { while (reloads < 2) { changes.emit(Unit); sent++; delay(5) } }
        collector.cancelAndJoin()
        assertTrue("$sent changes gave $reloads reloads", sent > reloads)
    }
}
