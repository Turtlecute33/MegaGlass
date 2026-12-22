package app.megaglass.android.core.storage

import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.IOException

class SafeFilesTest {
    @get:Rule val temp = TemporaryFolder()

    @Test fun untrustedNamesStayInsideTheirDirectory() {
        val root = temp.newFolder()
        for (name in listOf("", ".", "..", "../../secret", "/tmp/secret", "..\\secret", "a\u0000b")) {
            val safe = localFileName(name)
            assertEquals(root.canonicalFile, File(root, safe).canonicalFile.parentFile)
            assertFalse(safe.contains('\u0000'))
        }
    }

    @Test fun unicodeAndSpecialCharactersArePreserved() {
        val name = "日本語 è 🐈 + # %.txt"
        assertEquals(name, localFileName(name))
    }

    @Test fun remoteNamesLoseDirectionMarksAndControls() {
        assertEquals("invoicefdp.apk", displayName("invoice\u202Efdp.apk"))
        assertEquals("ab.txt", displayName("a\u061C\u200B\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2060\u2061\u2064\u2066\u2067\u2068\u2069\uFEFFb.txt"))
        // Joiners do not change the direction: Persian names and emoji sequences keep them.
        val joined = "\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645 \uD83D\uDC68\u200D\uD83D\uDCBB.txt"
        assertSame(joined, displayName(joined))
        assertEquals("a\uFFFDb\uFFFD\uFFFD\uFFFD\uFFFD\uFFFD.txt", displayName("a\nb\u0000\u001B\u007F\u0085\u009F.txt"))
        assertEquals("invoice.pdf\uFFFD.apk", displayName("invoice.pdf\u2028.apk"))
        val plain = "日本語 è 🐈 + # %.txt"
        assertSame(plain, displayName(plain))
        // The same rules give the names on disk.
        assertEquals("photogpj.apk", localFileName("photo\u202Egpj.apk"))
        assertEquals("file", localFileName("\u202E\u200F"))
        assertEquals("notes_", localFileName("notes."))
        assertEquals("notes._", localFileName("notes.."))
    }

    @Test fun namesLongerThanTheFileSystemAllowsAreCutAndKeepTheirExtension() {
        val name = "日本語".repeat(40) + ".jpg"
        val safe = localFileName(name)
        assertTrue(safe.toByteArray(Charsets.UTF_8).size <= 240)
        assertTrue(safe.endsWith(".jpg"))
        assertTrue(name.startsWith(safe.removeSuffix(".jpg")))
        assertEquals(safe, localFileName(safe))
        File(temp.root, safe).writeText("ok")
    }

    @Test fun cutNamesDoNotSplitCharacters() {
        val safe = localFileName("🐈".repeat(80))
        assertTrue(safe.toByteArray(Charsets.UTF_8).size <= 240)
        assertEquals("🐈".repeat(safe.length / 2), safe)
    }

    @Test fun cloudNamesKeepEverythingButSeparators() {
        val name = "a\u200Fb\u202E\u2066c\u001B" + "\u65E5".repeat(100) + ".txt"
        assertEquals(name, pathComponent(name))
        assertEquals("a_b_c_d", pathComponent("a/b\\c\u0000d"))
        for (bad in listOf("", ".", "..")) assertEquals("file", pathComponent(bad))
    }

    @Test fun namesThatFitAreKept() {
        val name = "a".repeat(236) + ".txt"
        assertEquals(name, localFileName(name))
    }

    @Test fun namesNearTheLimitLeaveSpaceForACollisionSuffix() {
        val name = "a".repeat(251) + ".txt"
        val safe = localFileName(name)
        assertEquals("a".repeat(236) + ".txt", safe)
        val collision = availableName(safe) { it == safe }
        assertTrue(collision.toByteArray(Charsets.UTF_8).size <= 255)
        File(temp.root, collision).writeText("ok")
    }

    @Test fun aCompleteLengthDoesNotProveADownloadFinished() {
        val file = temp.newFile("data")
        file.writeText("abcd")
        assertFalse(VerifiedFiles.contains(file, 4))
        VerifiedFiles.mark(file)
        assertTrue(VerifiedFiles.contains(file, 4))
        assertFalse(VerifiedFiles.contains(file, 5))
        VerifiedFiles.forget(file)
        assertFalse(VerifiedFiles.contains(file, 4))
    }

    @Test fun zeroByteFilesNeedCompletionMetadata() {
        val file = temp.newFile("empty")
        assertFalse(VerifiedFiles.contains(file, 0))
        VerifiedFiles.mark(file)
        assertTrue(VerifiedFiles.contains(file, 0))
        file.delete()
        assertFalse(VerifiedFiles.contains(file, 0))
    }

    @Test fun modifiedCopiesAreNotReused() {
        val file = temp.newFile()
        file.writeText("first")
        VerifiedFiles.mark(file)
        file.writeText("other")
        assertTrue(file.setLastModified(file.lastModified() + 2_000))
        assertFalse(VerifiedFiles.contains(file, 5))
    }

    @Test fun longFileNamesCanBeVerified() {
        val file = File(temp.root, "a".repeat(250))
        file.writeText("ok")
        VerifiedFiles.mark(file)
        assertTrue(VerifiedFiles.contains(file, 2))
    }

    @Test fun failedCommitPreservesThePreviousFile() {
        val target = temp.newFile("previous")
        target.writeText("keep me")
        try {
            replaceFile(File(temp.root, "missing"), target)
            fail("A missing source must fail")
        } catch (_: IOException) { }
        assertEquals("keep me", target.readText())
    }

    @Test fun invalidDestinationIsReported() {
        val file = temp.newFile("not-a-directory")
        try {
            file.ensureDirectory()
            fail("A file cannot be a download directory")
        } catch (_: IOException) { }
    }

    @Test fun collidingNamesPreserveExtensionsAndDotFiles() {
        val occupied = setOf("photo.jpg", "photo (1).jpg", ".env", "folder.ext")
        assertEquals("photo (2).jpg", availableName("photo.jpg", occupied = occupied::contains))
        assertEquals(".env (1)", availableName(".env", occupied = occupied::contains))
        assertEquals("folder.ext (1)", availableName("folder.ext", folder = true, occupied = occupied::contains))
        assertEquals("日本語.txt", availableName("日本語.txt", occupied = occupied::contains))
    }

    @Test fun avatarKeysDoNotCollideWhenJavaStringHashesDo() {
        val a = "Aa@example.com"
        val b = "BB@example.com"
        assertEquals(a.hashCode(), b.hashCode())
        assertNotEquals(privateCacheKey(a), privateCacheKey(b))
    }

    @Test fun imageCacheEvictionProtectsRecentReadersAndSdkWrites() {
        val now = System.currentTimeMillis()
        val old = temp.newFile("old.jpg").apply { writeBytes(ByteArray(10)); setLastModified(now - 600_000) }
        val recent = temp.newFile("recent.jpg").apply { writeBytes(ByteArray(10)) }
        val active = temp.newFile(".getxfer.123.1.mega").apply { writeBytes(ByteArray(10)); setLastModified(now - 600_000) }
        trimImageCache(temp.root, 20, now)
        assertFalse(old.exists())
        assertTrue(recent.exists())
        assertTrue(active.exists())
    }

    @Test fun imageCacheTrimEndsAtEightyPercentOldestFirst() {
        val now = System.currentTimeMillis()
        val root = temp.newFolder("cache")
        val old = (0 until 5).map { i ->
            File(root, "old$i.jpg").apply { writeBytes(ByteArray(20)); setLastModified(now - 600_000 - i * 10_000L) }
        }
        val recent = File(root, "recent.jpg").apply { writeBytes(ByteArray(20)) }
        val active = File(root, ".getxfer.123.1.mega").apply { writeBytes(ByteArray(20)); setLastModified(now - 900_000) }
        trimImageCache(root, 100, now)
        val left = root.walkTopDown().filter { it.isFile }.sumOf { it.length() }
        assertTrue("left $left bytes", left <= 80)
        assertTrue(recent.exists())
        assertTrue(active.exists())
        // The oldest copies go first.
        assertEquals(listOf(true, true, false, false, false), old.map { it.exists() })
    }

    @Test fun aFinishedFileWithAPartNameCanGo() {
        val now = System.currentTimeMillis()
        val part = temp.newFile("backup.part").apply { writeBytes(ByteArray(10)); setLastModified(now - 600_000) }
        trimImageCache(temp.root, 5, now)
        assertFalse(part.exists())
    }

    @Test fun aReusedCopyStaysValidWhenItsTimeCannotBeRenewed() {
        val file = temp.newFile("used.pdf").apply { writeBytes(ByteArray(100)); setLastModified(1_700_000_000_000) }
        VerifiedFiles.mark(file)
        // No new file can be made, as on a full disk.
        temp.root.setWritable(false)
        try {
            assertTrue(VerifiedFiles.reuse(file, 100))
            assertTrue(VerifiedFiles.contains(file, 100))
        } finally {
            temp.root.setWritable(true)
        }
    }

    @Test fun aReusedCopyStaysVerifiedAndGoesLast() {
        val now = System.currentTimeMillis()
        val used = temp.newFile("used.pdf").apply { writeBytes(ByteArray(100)); setLastModified(now - 900_000) }
        val other = temp.newFile("other.pdf").apply { writeBytes(ByteArray(100)); setLastModified(now - 600_000) }
        VerifiedFiles.mark(used)
        assertFalse(VerifiedFiles.reuse(other, 100))
        assertTrue(VerifiedFiles.reuse(used, 100))
        assertTrue(VerifiedFiles.contains(used, 100))
        trimImageCache(temp.root, 150, now)
        assertTrue(used.exists())
        assertFalse(other.exists())
    }

    @Test fun uploadCleanupCannotDeleteUserFilesOutsideItsPrivateRoots() {
        val root = temp.newFolder("uploads")
        val original = temp.newFile("original.jpg").apply { writeText("keep") }
        try {
            deleteUploadCopy(original, listOf(root))
            fail("The original must not be deleted")
        } catch (_: IllegalArgumentException) { }
        assertEquals("keep", original.readText())
    }

    @Test fun confirmedUploadCleanupRemovesItsCopyAndEmptyContainerOnly() {
        val root = temp.newFolder("uploads")
        val container = File(root, "one").apply { mkdir() }
        val copy = File(container, "copy.jpg").apply { writeText("copy") }
        deleteUploadCopy(copy, listOf(root))
        assertFalse(copy.exists())
        assertFalse(container.exists())
        assertTrue(root.exists())
    }

    @Test fun leftoverUploadCopiesGoButQueuedAndNewCopiesStay() {
        val root = temp.newFolder("uploads")
        val start = System.currentTimeMillis()
        fun copy(dir: String, age: Long) = File(root, dir).apply { mkdir() }.let { d ->
            File(d, "file.jpg").apply { writeText("copy"); setLastModified(start - age) }.also { d.setLastModified(start - age) }
        }
        val leftover = copy("leftover", 600_000)
        val queued = copy("queued", 600_000)
        val preparing = copy("preparing", 0)
        val empty = File(root, "empty").apply { mkdir(); setLastModified(start - 600_000) }
        removeUploadCopies(root, setOf(queued.absolutePath), start - 120_000)
        assertFalse(leftover.parentFile!!.exists())
        assertFalse(empty.exists())
        assertTrue(queued.exists())
        assertTrue(preparing.exists())
    }

    @Test fun leftoverCapturesAreFoundButQueuedAndNewCapturesStay() {
        val root = temp.newFolder("captures")
        val start = System.currentTimeMillis()
        fun capture(dir: String, age: Long, bytes: Int = 4) = File(root, dir).apply { mkdir() }.let { d ->
            File(d, "IMG.jpg").apply { writeBytes(ByteArray(bytes)); setLastModified(start - age) }.also { d.setLastModified(start - age) }
        }
        val failed = capture("failed", 600_000)
        val queued = capture("queued", 600_000)
        val current = capture("current", 0)
        val abandoned = capture("abandoned", 7_200_000, bytes = 0)
        assertEquals(listOf(failed), leftoverCaptures(root, setOf(queued.absolutePath), start, start - 3_600_000))
        assertTrue(queued.exists())
        assertTrue(current.exists())
        assertFalse(abandoned.parentFile!!.exists())
    }

    @Test fun aCaptureFolderStaysWhileTheCameraCanStillSaveIntoIt() {
        val root = temp.newFolder("captures")
        val start = System.currentTimeMillis()
        val waiting = File(root, "waiting").apply { mkdir(); setLastModified(start - 600_000) }
        val opened = File(root, "opened").apply { mkdir() }.let { d ->
            File(d, "IMG.jpg").apply { createNewFile(); setLastModified(start - 600_000) }.also { d.setLastModified(start - 600_000) }
        }
        assertEquals(emptyList<File>(), leftoverCaptures(root, emptySet(), start, start - 3_600_000))
        assertTrue(waiting.exists())
        assertTrue(opened.exists())
        // At logout: photos go, folders without a photo stay.
        assertEquals(emptyList<File>(), leftoverCaptures(root, emptySet(), start, 0))
        assertTrue(waiting.exists())
    }

    @Test fun staleImagePartsGoButActiveOnesAndImagesStay() {
        val now = System.currentTimeMillis()
        val stale = temp.newFile("img1.part").apply { setLastModified(now - 3_600_000) }
        val active = temp.newFile("img2.part")
        val image = temp.newFile("image.jpg").apply { setLastModified(now - 3_600_000) }
        removeStaleParts(temp.root, now - 600_000)
        assertFalse(stale.exists())
        assertTrue(active.exists())
        assertTrue(image.exists())
    }

    @Test fun contentUrisAreNotPaths() {
        assertTrue(isContentUri("content://media/external/images/media/1"))
        assertFalse(isContentUri("/storage/emulated/0/DCIM/Camera/a.jpg"))
    }

    @Test fun anUploadSymlinkCannotDeleteAnOriginalOutsideThePrivateRoot() {
        val root = temp.newFolder("uploads")
        val original = temp.newFile("original").apply { writeText("keep") }
        val link = File(root, "alias")
        java.nio.file.Files.createSymbolicLink(link.toPath(), original.toPath())
        try {
            deleteUploadCopy(link, listOf(root))
            fail("The linked original must be preserved")
        } catch (_: IllegalArgumentException) { }
        assertEquals("keep", original.readText())
    }

    @Test fun providerPathsCannotExposePrivateDataOrItsAncestors() {
        val privateRoot = File(temp.root, "private").apply { mkdir() }
        assertTrue(overlapsPrivateStorage(File(privateRoot, "session.bin"), privateRoot))
        assertTrue(overlapsPrivateStorage(privateRoot, privateRoot))
        assertTrue(overlapsPrivateStorage(temp.root, privateRoot))
        assertFalse(overlapsPrivateStorage(File(temp.root, "private-other"), privateRoot))
        assertFalse(overlapsPrivateStorage(File(temp.root, "downloads"), privateRoot))
    }
}
