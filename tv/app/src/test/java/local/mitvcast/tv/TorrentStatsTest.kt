package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class TorrentStatsTest {
    private fun sample(connections: Long = 0, bytes: Long = 0, peers: Long = 0,
                       dht: Long = 120, trackers: Long = 2, seen: Long = 0,
                       webSeeds: Long = 0, webBytes: Long = 0) =
        TorrentStats(longArrayOf(connections, bytes, 0, 3L shl 20, peers, dht, trackers, seen, webSeeds, webBytes))

    @Test fun dhtNodesAndConfiguredTrackersDoNotImplyPeers() {
        val looking = sample()
        assertEquals("BT  0 连接  0 KiB/s  正在找源  DHT 120  已配置 Tracker 2",
            looking.status(0f, 0))
        assertTrue(looking.timeoutMessage().contains("未找到下载节点"))
        assertTrue(sample(dht = 0, trackers = 0).timeoutMessage().contains("UDP"))
    }

    @Test fun disabledDhtDistinguishesMissingTrackerFromNoPeers() {
        val missing = sample(dht = -1, trackers = 0)
        assertTrue(missing.status(0f, 0).contains("缺少 Tracker"))
        assertTrue(missing.timeoutMessage().contains("有效 Tracker"))
        val privateSeed = sample(dht = -1)
        assertTrue(privateSeed.status(0f, 0).contains("DHT 已关闭"))
        assertTrue(privateSeed.timeoutMessage().contains("检查电视网络和 Tracker"))
    }

    @Test fun failedCandidatesRemainDistinctFromNeverFindingAny() {
        val dialing = sample(peers = 4)
        val retrying = sample(seen = 1)
        assertTrue(dialing.status(0f, 0).contains("正在连接"))
        assertTrue(retrying.status(0f, 0).contains("继续找源"))
        assertTrue(dialing.timeoutMessage().contains("无法连上"))
        assertEquals(dialing.timeoutMessage(), retrying.timeoutMessage())
    }

    @Test fun establishedPeersMayNotBeSendingPieces() {
        val connected = sample(connections = 2, peers = 4, seen = 1)
        assertTrue(connected.status(0f, 0).contains("2 连接  0 KiB/s  等待分片"))
        assertTrue(connected.timeoutMessage().contains("未收到所需分片"))
    }

    @Test fun webSeedsAreOnlyConfiguredUntilTheyDeliverData() {
        val looking = sample(dht = 0, trackers = 1, webSeeds = 8)
        assertTrue(looking.status(0f, 0).contains("已配置 Tracker 1  Web 8"))
        assertTrue(looking.timeoutMessage().contains("Web 源"))
        val peerOnly = sample(connections = 3, bytes = 1024, webSeeds = 8)
        assertTrue(peerOnly.status(1024f, 0).contains("3 个连接    1 KiB/s"))
    }

    @Test fun webSeedProgressMakesSenseWithoutPeersAndWithMixedSources() {
        val webOnly = sample(bytes = 1024, webSeeds = 8, webBytes = 1024)
        assertEquals("BT    Web 源    1 KiB/s    已缓冲 1.0 秒    缓存 3.0 MiB",
            webOnly.status(1024f, 1000))
        val mixed = sample(connections = 3, bytes = 2048, webSeeds = 8, webBytes = 1024)
        assertTrue(mixed.status(2048f, 0).contains("3 连接 + Web"))
    }

    @Test fun onceDataArrivesShowBufferAndDistinguishSlowProgressFromIdle() {
        val downloading = sample(connections = 1, bytes = 100, peers = 1, seen = 1)
        assertEquals("BT    1 个连接    <1 KiB/s    已缓冲 1.5 秒    缓存 3.0 MiB",
            downloading.status(100f, 1500))
        assertTrue(downloading.status(0f, 0).contains("0 KiB/s"))
        assertTrue(downloading.status(1024f, 0).contains("1 KiB/s"))
        assertTrue(downloading.status(1048576f, 0).contains("1.0 MiB/s"))
    }
}
