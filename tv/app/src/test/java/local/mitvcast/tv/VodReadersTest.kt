package local.mitvcast.tv

import org.junit.Assert.*
import org.junit.Test

class VodReadersTest {
    private val a = "a".repeat(64)
    private val b = "b".repeat(64)
    private val mac = VodBridge.Offer("aa", "剧场", "192.168.1.10", "Mac · 书房")
    private val windows = VodBridge.Offer("bb", "剧场", "192.168.1.20", "Windows · 客厅")
    private val prefs = mutableMapOf<String, String>()
    private val online = mutableMapOf(a to listOf(windows, mac), b to listOf(mac, windows))
    private val readers = VodReaders(prefs::get) { online[it].orEmpty() }

    @Test fun cinemaTakesOnlyAnAuthorizedCapableReaderForEachExactSource() {
        val newer = mac.copy(cinema = true)
        online[a] = listOf(newer, windows)
        online[b] = listOf(mac)
        assertTrue(readers.cinema(listOf(a, b)).isEmpty())
        prefs[VodReaders.LEGACY] = mac.deviceId.uppercase()
        val snapshot = readers.cinema(listOf(a, b))
        assertEquals(mapOf(a to mac.deviceId), snapshot)
        prefs[VodReaders.setting(a)] = ""
        assertTrue(readers.cinema(listOf(a, b)).isEmpty())
        assertEquals(mapOf(a to mac.deviceId), snapshot)
        online[b] = listOf(windows.copy(cinema = true))
        assertTrue(readers.cinema(listOf(a, b)).isEmpty())
        prefs[VodReaders.setting(b)] = windows.deviceId
        assertEquals(mapOf(b to windows.deviceId), readers.cinema(listOf(a, b)))
        assertTrue(readers.cinema(listOf(a)).isEmpty())
    }

    @Test fun oneSiteOffersAllComputersAndTelevisionWithoutImplicitTrust() {
        assertTrue(readers.canSwitch(a))
        assertNull(readers.trusted(a))
        val choices = readers.choices(a, "订阅 1")
        assertEquals(listOf(mac, windows, null), choices.map { it.offer })
        assertEquals(listOf("剧场 · Mac · 书房", "剧场 · Windows · 客厅", "剧场 · 电视直连"), choices.map { it.label })
        online[a] = listOf(mac, windows)
        assertEquals(choices, readers.choices(a, "订阅 1"))
        assertNull(readers.trusted(a))
    }

    @Test fun previousGrantIsInheritedUntilViewerOverridesOneSubscription() {
        prefs[VodReaders.LEGACY] = mac.deviceId.uppercase()
        assertEquals(mac, readers.trusted(a))
        assertEquals(mac, readers.trusted(b))
        prefs[VodReaders.setting(a)] = windows.deviceId
        assertEquals(windows, readers.trusted(a))
        assertEquals(mac, readers.trusted(b))
        prefs[VodReaders.setting(b)] = ""
        assertNull(readers.preferred(b))
        assertNull(readers.trusted(b))
        assertEquals(windows, readers.trusted(a))
        assertEquals("AA", prefs[VodReaders.LEGACY])
    }

    @Test fun offlineSelectionNeverFallsThroughToAnotherComputerOrLegacyDefault() {
        prefs[VodReaders.LEGACY] = mac.deviceId
        prefs[VodReaders.setting(a)] = windows.deviceId
        online[a] = listOf(mac)
        assertNull(readers.trusted(a))
        assertEquals(listOf(mac, null), readers.choices(a, "本地").map { it.offer })
        online.remove(a)
        assertTrue(readers.canSwitch(a))
        assertEquals("本地 · 电视直连", readers.choices(a, "本地").single().label)
        online[a] = listOf(windows)
        assertEquals(windows, readers.trusted(a))
        assertEquals(mac, readers.trusted(b))
    }

    @Test fun addressFallbackDoesNotAdvertiseAnUnrelatedComputerOrExposeUrls() {
        online.remove(a)
        assertFalse(readers.canSwitch(a))
        assertEquals("本地", readers.choices(a, "本地").single().label)
        online[a] = listOf(mac.copy(name = "https://mock.invalid/secret"),
            mac.copy(deviceId = "cc", peer = "192.168.1.11", name = "剧场"))
        val labels = readers.choices(a, "本地").map { it.label }
        assertTrue(labels.none { it.contains("secret") })
        assertTrue(labels[0].contains(mac.peer))
        assertTrue(labels[1].contains("192.168.1.11"))
    }
}
