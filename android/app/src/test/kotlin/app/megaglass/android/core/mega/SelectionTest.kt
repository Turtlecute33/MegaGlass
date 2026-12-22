package app.megaglass.android.core.mega

import org.junit.Assert.assertEquals
import org.junit.Test

class SelectionTest {
    // 1 contains 2, 2 contains 3; 4 is elsewhere.
    private val parents = mapOf(2L to 1L, 3L to 2L, 4L to 9L)
    private val parent: (Long) -> Long? = { parents[it] }

    @Test fun anItemInsideASelectedFolderIsDropped() {
        assertEquals(listOf(2L, 4L), withoutNested(listOf(2L, 3L, 4L), parent))
        assertEquals(listOf(1L), withoutNested(listOf(3L, 1L), parent))
    }

    @Test fun itemsInDifferentFoldersStay() {
        assertEquals(listOf(3L, 4L), withoutNested(listOf(3L, 4L), parent))
    }

    // Item 3 was in folder 2, which was in folder 1; item 4 was in folder 9.
    private val oldFolders = mapOf(3L to 2L, 2L to 1L, 4L to 9L)

    @Test fun anItemWaitsUntilItsOldFolderIsBack() {
        val noParent: (Long) -> Long? = { null }
        assertEquals(listOf(2L, 4L), restoreFirst(listOf(3L, 2L, 4L), oldFolders::get, noParent))
        assertEquals(listOf(3L, 4L), restoreFirst(listOf(3L, 4L), oldFolders::get, noParent))
    }

    @Test fun anItemWaitsForAParentOfItsOldFolder() {
        assertEquals(listOf(1L), restoreFirst(listOf(3L, 1L), oldFolders::get, parent))
    }

    @Test fun itemsThatWaitForEachOtherAllGoAtOnce() {
        val folders = mapOf(1L to 2L, 2L to 1L)
        assertEquals(listOf(1L, 2L), restoreFirst(listOf(1L, 2L), folders::get) { null })
    }
}
