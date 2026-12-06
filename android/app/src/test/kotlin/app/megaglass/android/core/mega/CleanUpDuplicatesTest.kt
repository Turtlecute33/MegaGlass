package app.megaglass.android.core.mega

import app.megaglass.android.core.util.FileType
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class CleanUpDuplicatesTest {
    private val now = 1_800_000_000L

    private fun file(
        handle: Long,
        fingerprint: String? = "fp",
        created: Long = 100,
        depth: Int = 0,
        path: String = "",
        name: String = "a.jpg",
        kind: FileType = FileType.IMAGE,
    ) = CleanUpFile(
        handle, name, kind, size = 1000, modified = now - 1000, duration = -1, path = path, depth = depth,
        fingerprint = fingerprint, created = created,
    )

    private fun handles(files: List<CleanUpFile>) = files.map { it.handle }

    @Test fun filesWithoutFingerprintAreNeverDuplicates() {
        val files = listOf(file(1, null), file(2, null), file(3, ""), file(4, ""))
        assertTrue(files.cleanUp(CleanUpFilter.DUPLICATES, now).matches.isEmpty())
    }

    @Test fun oldestStaysInGroupOfThree() {
        val files = listOf(file(1, created = 300), file(2, created = 100), file(3, created = 200))
        val r = files.cleanUp(CleanUpFilter.DUPLICATES, now)
        assertEquals(listOf(1L, 3L), handles(r.matches))
        assertEquals(mapOf(1L to files[1], 3L to files[1]), r.originals)
    }

    @Test fun unknownCreatedSortsLast() {
        val files = listOf(file(1, created = 0), file(2, created = 500), file(3, created = -1))
        val r = files.cleanUp(CleanUpFilter.DUPLICATES, now)
        assertEquals(setOf(1L, 3L), r.originals.keys)
        assertTrue(r.originals.values.all { it.handle == 2L })
    }

    @Test fun tieBreaksByDepthThenPathThenHandle() {
        val deep = file(1, depth = 1, path = "A")
        val top = file(2, depth = 0, name = "z.jpg")
        assertEquals(2L, listOf(deep, top).cleanUp(CleanUpFilter.DUPLICATES, now).originals.values.first().handle)

        val b = file(3, depth = 1, path = "b")
        val a = file(4, depth = 1, path = "A")
        assertEquals(4L, listOf(b, a).cleanUp(CleanUpFilter.DUPLICATES, now).originals.values.first().handle)

        val h9 = file(9)
        val h5 = file(5)
        val r = listOf(h9, h5).cleanUp(CleanUpFilter.DUPLICATES, now)
        assertEquals(mapOf(9L to h5), r.originals)
    }

    @Test fun originalNeverMatchesEvenWhenOtherRulesSelectIt() {
        val files = listOf(file(1, created = 1), file(2, created = 2), file(3, created = 3))
        val filter = CleanUpFilter(duplicatesOnly = true, nameContains = "a.jpg")
        assertEquals(listOf(2L, 3L), handles(files.cleanUp(filter, now).matches))
    }

    @Test fun combinesWithOtherRulesUsingAnd() {
        val files = listOf(
            file(1, created = 1, kind = FileType.VIDEO, name = "a.mp4"),
            file(2, created = 2, kind = FileType.VIDEO, name = "b.mp4"),
            file(3, created = 3, kind = FileType.IMAGE, name = "c.jpg"),
        )
        val filter = CleanUpFilter(duplicatesOnly = true, groups = setOf(CleanUpGroup.VIDEOS))
        assertEquals(listOf(2L), handles(files.cleanUp(filter, now).matches))
    }

    @Test fun subfoldersOffUsesOnlyTopLevelFiles() {
        val top = file(1, created = 5)
        val sub = file(2, created = 1, depth = 1, path = "S")
        val filter = CleanUpFilter.DUPLICATES.copy(includeSubfolders = false)
        val off = listOf(top, sub).cleanUp(filter, now)
        assertTrue(off.matches.isEmpty())
        assertTrue(off.originals.isEmpty())
        val on = listOf(top, sub).cleanUp(CleanUpFilter.DUPLICATES, now)
        assertEquals(listOf(1L), handles(on.matches))
    }

    @Test fun presetHasRuleAndFindsCopies() {
        assertTrue(CleanUpFilter.DUPLICATES.hasRule)
        assertFalse(CleanUpFilter().hasRule)
        val files = listOf(file(1, created = 1), file(2, created = 2), file(3, fingerprint = "other"))
        assertEquals(listOf(2L), handles(files.matching(CleanUpFilter.DUPLICATES, now)))
    }

    @Test fun originalsMapIsEmptyWithoutTheRule() {
        val files = listOf(file(1), file(2))
        assertTrue(files.cleanUp(CleanUpFilter(nameContains = "a"), now).originals.isEmpty())
    }

    @Test fun originalPathInCopyLabel() {
        assertEquals("Photos/2023/a.jpg", file(1, path = "Photos/2023").fullPath)
        assertEquals("a.jpg", file(1).fullPath)
    }
}
