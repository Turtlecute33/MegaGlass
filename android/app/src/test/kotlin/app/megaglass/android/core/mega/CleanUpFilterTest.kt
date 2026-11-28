package app.megaglass.android.core.mega

import app.megaglass.android.core.util.FileType
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class CleanUpFilterTest {
    private val now = 1_800_000_000L
    private val day = 86_400L
    private val mb = 1024L * 1024L
    private var nextHandle = 1L

    private fun file(
        name: String = "a.jpg",
        kind: FileType = FileType.IMAGE,
        size: Long = 1000,
        modified: Long = now - 10 * day,
        duration: Int = -1,
        depth: Int = 0,
        width: Int = 0,
        height: Int = 0,
    ) = CleanUpFile(nextHandle++, name, kind, size, modified, duration, path = "", depth = depth, width = width, height = height)

    private val megabyte = 1_000_000L

    private fun video(size: Long, duration: Int, width: Int = 0, height: Int = 0) =
        file("v.mkv", FileType.VIDEO, size = size, duration = duration, width = width, height = height)

    /** A 10-minute video that an uploader stored as 12 seconds (it read only the start). */
    @Test fun lengthThatNoRealFileCanHaveIsNotKnown() {
        val stored = video(400 * megabyte, 12, 1920, 1080)
        val clip = video(25 * megabyte, 12, 1920, 1080)
        val phone4k = video(140 * megabyte, 20, 3840, 2160)
        assertEquals(listOf(null, 12, 20), listOf(stored, clip, phone4k).map { it.length })
        val files = listOf(stored, clip, phone4k)
        assertEquals(listOf(phone4k, clip), files.matching(CleanUpFilter(shorterThanSeconds = 30), now))
        assertEquals(listOf(phone4k, clip), files.matching(CleanUpFilter(longerThanSeconds = 5), now))
    }

    @Test fun bitrateLimitDependsOnKindAndResolution() {
        // No resolution: the limit of 4K video.
        assertEquals(12, video(400 * megabyte, 12).length)
        assertEquals(null, video(2_000 * megabyte, 12).length)
        // A small video has a lower limit, but not below 4 Mbit/s.
        assertEquals(5, video(2 * megabyte, 5, 320, 240).length)
        assertEquals(null, video(40 * megabyte, 5, 640, 360).length)
        // Audio: 20 Mbit/s at most.
        assertEquals(180, file("song.mp3", FileType.AUDIO, size = 8 * megabyte, duration = 180).length)
        assertEquals(null, file("podcast.mp3", FileType.AUDIO, size = 80 * megabyte, duration = 20).length)
        // Other kinds have no length.
        assertEquals(null, file("photo.jpg", FileType.IMAGE, size = 1, duration = 10).length)
    }

    private fun CleanUpFilter.hits(f: CleanUpFile) = matches(f, now)

    @Test fun emptyFilterMatchesNothing() {
        assertFalse(CleanUpFilter().hasRule)
        assertFalse(CleanUpFilter().hits(file()))
        assertTrue(listOf(file()).matching(CleanUpFilter(includeSubfolders = false), now).isEmpty())
        assertFalse(CleanUpFilter(nameContains = "  ").hasRule)
    }

    @Test fun typeGroups() {
        val images = CleanUpFilter(groups = setOf(CleanUpGroup.IMAGES))
        assertTrue(images.hits(file(kind = FileType.IMAGE)))
        assertFalse(images.hits(file(kind = FileType.VIDEO)))
        val docs = CleanUpFilter(groups = setOf(CleanUpGroup.DOCUMENTS))
        for (k in listOf(FileType.PDF, FileType.DOCUMENT, FileType.SPREADSHEET, FileType.PRESENTATION, FileType.TEXT)) {
            assertTrue(k.name, docs.hits(file(kind = k)))
        }
        assertFalse(docs.hits(file(kind = FileType.CODE)))
        val other = CleanUpFilter(groups = setOf(CleanUpGroup.OTHER))
        for (k in listOf(FileType.CODE, FileType.APK, FileType.OTHER)) assertTrue(k.name, other.hits(file(kind = k)))
        assertTrue(CleanUpFilter(groups = setOf(CleanUpGroup.ARCHIVES)).hits(file(kind = FileType.ARCHIVE)))
        assertTrue(CleanUpFilter(groups = setOf(CleanUpGroup.AUDIO)).hits(file(kind = FileType.AUDIO)))
        val two = CleanUpFilter(groups = setOf(CleanUpGroup.IMAGES, CleanUpGroup.VIDEOS))
        assertTrue(two.hits(file(kind = FileType.VIDEO)))
        assertFalse(two.hits(file(kind = FileType.AUDIO)))
    }

    @Test fun everyGroupTogetherSelectsEveryFile() {
        val all = CleanUpFilter(groups = CleanUpGroup.entries.toSet())
        for (k in FileType.entries.filter { it != FileType.FOLDER }) assertTrue(k.name, all.hits(file(kind = k)))
    }

    @Test fun subfolderToggle() {
        val on = CleanUpFilter(groups = setOf(CleanUpGroup.IMAGES))
        assertTrue(on.hits(file(depth = 2)))
        val off = on.copy(includeSubfolders = false)
        assertTrue(off.hits(file(depth = 0)))
        assertFalse(off.hits(file(depth = 1)))
    }

    @Test fun sizeRules() {
        val larger = CleanUpFilter(largerThanMb = 10)
        assertTrue(larger.hits(file(size = 10 * mb + 1)))
        assertFalse(larger.hits(file(size = 10 * mb)))
        val smaller = CleanUpFilter(smallerThanMb = 10)
        assertTrue(smaller.hits(file(size = 10 * mb - 1)))
        assertFalse(smaller.hits(file(size = 10 * mb)))
        val between = CleanUpFilter(largerThanMb = 1, smallerThanMb = 3)
        assertTrue(between.hits(file(size = 2 * mb)))
        assertFalse(between.hits(file(size = 4 * mb)))
        assertFalse(between.hits(file(size = mb / 2)))
    }

    @Test fun lengthRules() {
        val shorter = CleanUpFilter(shorterThanSeconds = 30)
        assertTrue(shorter.hits(file(kind = FileType.VIDEO, duration = 29)))
        assertFalse(shorter.hits(file(kind = FileType.VIDEO, duration = 30)))
        assertTrue(shorter.hits(file(kind = FileType.AUDIO, duration = 5)))
        val longer = CleanUpFilter(longerThanSeconds = 60)
        assertTrue(longer.hits(file(kind = FileType.AUDIO, duration = 61)))
        assertFalse(longer.hits(file(kind = FileType.AUDIO, duration = 60)))
    }

    @Test fun lengthRuleNeedsKnownLengthAndMediaType() {
        val shorter = CleanUpFilter(shorterThanSeconds = 30)
        assertFalse(shorter.hits(file(kind = FileType.VIDEO, duration = -1)))
        assertFalse(shorter.hits(file(kind = FileType.VIDEO, duration = 0)))
        assertFalse(shorter.hits(file(kind = FileType.IMAGE, duration = 5)))
        assertFalse(CleanUpFilter(longerThanSeconds = 1).hits(file(kind = FileType.VIDEO, duration = 0)))
    }

    @Test fun dateRule() {
        val old = CleanUpFilter(notChangedDays = 30)
        assertTrue(old.hits(file(modified = now - 31 * day)))
        assertFalse(old.hits(file(modified = now - 30 * day)))
        assertFalse(old.hits(file(modified = now - day)))
        assertFalse(old.hits(file(modified = 0)))
    }

    @Test fun nameRuleIgnoresCase() {
        val f = CleanUpFilter(nameContains = "holiday")
        assertTrue(f.hits(file(name = "My HOLIDAY 2020.jpg")))
        assertTrue(f.copy(nameContains = " HoLi ").hits(file(name = "holiday.png")))
        assertFalse(f.hits(file(name = "work.jpg")))
    }

    @Test fun rulesCombineWithAnd() {
        val f = CleanUpFilter(groups = setOf(CleanUpGroup.IMAGES), largerThanMb = 1, nameContains = "cat", notChangedDays = 10)
        val good = file(name = "cat.jpg", size = 2 * mb, modified = now - 20 * day)
        assertTrue(f.hits(good))
        assertFalse(f.hits(good.copy(kind = FileType.VIDEO)))
        assertFalse(f.hits(good.copy(size = mb / 2)))
        assertFalse(f.hits(good.copy(name = "dog.jpg")))
        assertFalse(f.hits(good.copy(modified = now - day)))
        assertFalse(f.copy(includeSubfolders = false).hits(good.copy(depth = 1)))
    }

    @Test fun presets() {
        assertTrue(CleanUpFilter.IMAGES.includeSubfolders)
        assertEquals(setOf(CleanUpGroup.IMAGES), CleanUpFilter.IMAGES.groups)
        assertEquals(setOf(CleanUpGroup.VIDEOS), CleanUpFilter.SHORT_VIDEOS.groups)
        assertEquals(30L, CleanUpFilter.SHORT_VIDEOS.shorterThanSeconds)
        assertEquals(100L, CleanUpFilter.LARGE_FILES.largerThanMb)
        assertEquals(365L, CleanUpFilter.OLD_FILES.notChangedDays)
        for (p in listOf(CleanUpFilter.IMAGES, CleanUpFilter.SHORT_VIDEOS, CleanUpFilter.LARGE_FILES, CleanUpFilter.OLD_FILES)) {
            assertTrue(p.hasRule)
            assertTrue(p.includeSubfolders)
        }
        assertTrue(CleanUpFilter.SHORT_VIDEOS.hits(file(kind = FileType.VIDEO, duration = 10)))
        assertFalse(CleanUpFilter.SHORT_VIDEOS.hits(file(kind = FileType.VIDEO, duration = 45)))
        assertTrue(CleanUpFilter.LARGE_FILES.hits(file(size = 101 * mb)))
        assertTrue(CleanUpFilter.OLD_FILES.hits(file(modified = now - 400 * day)))
    }

    @Test fun resultsAreLargestFirstThenByName() {
        val a = file(name = "b.jpg", size = 5)
        val b = file(name = "A.jpg", size = 5)
        val c = file(name = "z.jpg", size = 9)
        val skipped = file(name = "x.mp4", kind = FileType.VIDEO, size = 100)
        val out = listOf(a, skipped, b, c).matching(CleanUpFilter.IMAGES, now)
        assertEquals(listOf(c, b, a), out)
    }
}
