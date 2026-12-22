package app.megaglass.android.feature.viewer

import app.megaglass.android.core.util.FileType
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import java.io.File

class PlaybackQueueTest {
    @After fun clear() = PlaybackQueue.clear()

    private fun entry(key: String, handle: Long, name: String, file: File? = null) =
        MediaEntry(key, handle, name, FileType.AUDIO, 1, hasThumbnail = false, hasPreview = false, folderLink = false, file = file)

    @Test fun mediaIdsRevealNoHandlesNamesOrPaths() {
        val cloud = entry("h:1234567890", 1234567890, "Private song.mp3")
        val local = entry("f:/data/user/0/app/files/offline/x/Diary.m4a", -1, "Diary.m4a", File("/data/user/0/app/files/offline/x/Diary.m4a"))
        val ids = PlaybackQueue.replace(listOf(cloud, local, cloud))
        assertEquals(3, ids.toSet().size)
        for (id in ids) {
            for (secret in listOf("1234567890", "Private", "Diary", "/data/", "h:", "f:")) assertFalse(id, id.contains(secret))
        }
        assertSame(cloud, PlaybackQueue[ids[0]])
        assertSame(local, PlaybackQueue[ids[1]])
    }

    @Test fun unknownIdsResolveToNothing() {
        val id = PlaybackQueue.replace(listOf(entry("h:1", 1, "a.mp3"))).single()
        assertNull(PlaybackQueue["h:1"])
        assertNull(PlaybackQueue[null])
        PlaybackQueue.clear()
        assertNull(PlaybackQueue[id])
    }

    @Test fun aNewQueueRemovesTheTracksOfTheLastOne() {
        val old = PlaybackQueue.replace(listOf(entry("h:1", 1, "a.mp3"), entry("h:2", 2, "b.mp3")))
        val new = PlaybackQueue.replace(listOf(entry("h:2", 2, "b.mp3")))
        old.forEach { assertNull(PlaybackQueue[it]) }
        assertEquals("b.mp3", PlaybackQueue[new.single()]?.name)
    }

    @Test fun waitsUntilNoTrackNeedsTheLink() = runBlocking {
        val link = entry("h:1", 1, "a.mp3").copy(folderLink = true)
        PlaybackQueue.replace(listOf(link, entry("h:2", 2, "b.mp3")))
        val gone = async(start = CoroutineStart.UNDISPATCHED) { PlaybackQueue.awaitGone { it.folderLink } }
        PlaybackQueue.replace(listOf(link))
        yield()
        assertFalse(gone.isCompleted)
        PlaybackQueue.replace(listOf(entry("h:2", 2, "b.mp3")))
        withTimeout(5_000) { gone.await() }
    }
}
