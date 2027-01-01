package local.mitvcast.tv

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.File
import java.nio.file.Files
import java.util.UUID

class LocalPlaylistTest {
    @get:Rule val root = TemporaryFolder()
    private val files by lazy { PlaylistFiles(root.root) }
    private val url = "https://example.test/live.m3u8?key=a%2Bb"
    private val sample = ("\uFEFF#EXTM3U\r\n#EXTINF:-1 group-title=\"自然\",山野台\r\n$url\r\n" +
        "#EXTINF:-1,相对路径\n../clip.mp4\n#EXTINF:-1,协议相对路径\n//example.test/clip.ts\n" +
        "#EXTINF:-1,本地路径\nfile:///sample.mkv\n").toByteArray()

    @Test fun privateCopyKeepsNameAndBytesButLoadsOnlyAbsoluteMedia() {
        val id = files.save("  山野频道 (1).m3u  ", sample)
        val uuid = UUID.fromString(id.removePrefix("local-m3u:"))
        assertEquals("local-m3u:$uuid", id)
        assertTrue(files.exists(id))
        assertEquals("山野频道 (1).m3u", files.label(id))
        val copy = File(root.root, "local-m3u/$uuid.m3u")
        assertArrayEquals("山野频道 (1).m3u\n".toByteArray() + sample, copy.readBytes())
        assertEquals(listOf(OnlineEntry("山野台", url, "自然")), PlaylistFiles(root.root).load(id))
        val other = files.save("山野频道 (1).m3u", sample)
        assertTrue(id != other)
        files.remove(id)
        assertFalse(files.exists(id))
        assertTrue(files.exists(other))
    }

    @Test fun unsafeTitlesNeverBecomePathsOrRevealAddresses() {
        for (name in listOf(null, "", "../private.m3u", "x\\file.m3u", "a\nb", "a\u202eb",
            "https://example.test/list?token=x", "a".repeat(300))) {
            val id = files.save(name, sample)
            assertEquals("本地播放列表", files.label(id))
            assertEquals(url, files.load(id).single().url)
        }
    }

    @Test fun rejectsNonContentAndTraversalUris() {
        PlaylistFiles.validateUri("content://com.android.externalstorage.documents/document/primary%3AList%2Ftv.m3u")
        for (raw in listOf("file:///tv.m3u", "https://example.test/tv.m3u", "content:tv.m3u",
            "content:///file", "content://provider", "content://a@provider/file", "content://provider/../file",
            "content://provider/a%2F%2E%2E%2Fb", "content://provider/%00file", "content://provider/file#frag")) {
            assertThrows(IllegalArgumentException::class.java) { PlaylistFiles.validateUri(raw) }
        }
    }

    @Test fun invalidIdsAndSymlinksCannotAccessOtherFiles() {
        val outside = root.newFile("keep.m3u").apply { writeText("keep") }
        val id = files.save("本地.m3u", sample)
        val link = UUID.randomUUID()
        Files.createSymbolicLink(File(root.root, "local-m3u/$link.m3u").toPath(), outside.toPath())
        for (key in listOf("local-m3u:../keep", "local-m3u:..%2fkeep", id + "/../../keep",
            id + "\n", id.removePrefix("local-m3u:"), "local-m3u:$link")) {
            assertFalse(files.exists(key))
            assertEquals("本地播放列表", files.label(key))
            assertThrows(IllegalArgumentException::class.java) { files.load(key) }
            files.remove(key)
        }
        assertEquals("keep", outside.readText())
        assertTrue(files.exists(id))
    }

    @Test fun countsBytesEvenWhenNoSizeWasReported() {
        val bytes = ByteArray(PlaylistFiles.LIMIT) { 32 }
        assertArrayEquals(bytes, PlaylistFiles.readBounded(bytes.inputStream()))
        val tooLarge = ByteArrayInputStream(ByteArray(PlaylistFiles.LIMIT + 8192))
        assertThrows(IllegalArgumentException::class.java) { PlaylistFiles.readBounded(tooLarge) }
        assertEquals(8191, tooLarge.available())
    }

    @Test fun failedImportsLeaveNoFiles() {
        for (invalid in listOf(byteArrayOf(), byteArrayOf(0xff.toByte()), byteArrayOf(0) + sample,
            "#EXTM3U\n#EXTINF:0,无效\nrelative.m3u8".toByteArray(), ByteArray(PlaylistFiles.LIMIT + 1))) {
            assertThrows(Exception::class.java) { files.save("无效.m3u", invalid) }
        }
        assertTrue(root.root.walkTopDown().none { it.isFile })
    }
}
