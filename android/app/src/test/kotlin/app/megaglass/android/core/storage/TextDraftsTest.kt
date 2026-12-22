package app.megaglass.android.core.storage

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

class TextDraftsTest {
    @get:Rule val temp = TemporaryFolder()

    @Test fun aDraftStaysUntilItIsRemoved() = runBlocking {
        val root = File(temp.root, "drafts")
        val drafts = TextDrafts(root, this)
        assertNull(drafts.read("a"))
        drafts.write("a", "one")
        drafts.write("a", "two\r\nè")
        drafts.write("b", "")
        assertEquals("two\r\nè", drafts.read("a"))
        assertEquals("", TextDrafts(root, this).read("b"))
        assertEquals(setOf("a", "b"), root.list()!!.toSet())
        drafts.write("a", null)
        assertNull(drafts.read("a"))
    }

    @Test fun aDraftFollowsItsFileToTheNextVersion() = runBlocking {
        val drafts = TextDrafts(temp.root, this)
        for (key in listOf("deleted", "old", "same", "old2", "new2")) drafts.write(key, key)
        drafts.rekey { mapOf("old" to "new", "same" to "same", "old2" to "new2", "new2" to "new2")[it.name] }
        assertEquals(setOf("new", "same", "new2"), temp.root.list()!!.toSet())
        assertEquals("old", drafts.read("new"))
        assertEquals("new2", drafts.read("new2"))
        drafts.clear()
        assertNull(drafts.read("same"))
    }
}
