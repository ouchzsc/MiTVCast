package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class LibrarySwitcherTest {
    private fun source(id: String?, peer: String = "192.168.1.3") =
        LibrarySource(peer, "电影", "电脑", "测试", id)
    private val mac = source("8c7730de-a8c5-4f73-8666-fc055c97e29e")
    private val pc = source("fdddc17f-d582-45c6-bf52-5920e076be38")
    private val devices = LibrarySwitcher(pc.key)

    @Test fun oneComputerStillNeedsConfirmationAndBackReturnsToThePicker() {
        devices.open()
        assertFalse(devices.opened)
        devices.connect(mac)
        assertTrue(devices.opened)
        assertNull(devices.active)
        assertSame(mac, devices.focused)
        assertEquals(0, devices.focusedIndex)
        assertEquals(1, devices.count)
        devices.choose()
        assertSame(mac, devices.active)
        val request = devices.newSelection(mac)!!
        devices.back()
        assertTrue(devices.opened)
        assertNull(devices.active)
        assertSame(mac, devices.focused)
        devices.back()
        assertFalse(devices.opened)
        devices.open()
        assertTrue(devices.opened)
        assertNull(devices.active)
        devices.choose()
        assertSame(mac, devices.active)
        assertFalse(devices.acceptSelection(mac.peer, request))
    }

    @Test fun concurrentSharesPreferLastChoiceInEitherOrder() {
        for ((first, second) in listOf(mac to pc, pc to mac)) {
            devices.connect(first)
            assertTrue(devices.opened)
            assertNull(devices.active)
            assertSame(first, devices.focused)
            devices.connect(second)
            assertNull(devices.active)
            assertSame(pc, devices.focused)
            devices.choose()
            assertSame(pc, devices.active)
            devices.back()
            assertTrue(devices.opened)
            assertSame(pc, devices.focused)
            devices.back()
            assertFalse(devices.opened)
            devices.open()
            assertNull(devices.active)
            devices.disconnect(first)
            devices.disconnect(second)
            assertFalse(devices.opened)
        }
    }

    @Test fun newChoiceSurvivesDisconnectAndReconnectWithinActivity() {
        devices.connect(pc)
        devices.connect(mac)
        devices.move(1)
        devices.choose()
        devices.disconnect(mac)
        devices.disconnect(pc)
        devices.connect(pc)
        devices.connect(mac)
        assertSame(mac, devices.focused)
    }

    @Test fun arrivalsPreserveBrowsingAndExplicitExit() {
        devices.connect(mac)
        devices.choose()
        devices.connect(pc)
        assertSame(mac, devices.active)
        devices.disconnect(pc)
        devices.back()
        assertTrue(devices.opened)
        devices.back()
        assertFalse(devices.opened)
        devices.connect(pc)
        assertFalse(devices.opened)
        devices.open()
        assertNull(devices.active)
        devices.move(1)
        devices.connect(source(null))
        assertSame(pc, devices.focused)
        devices.move(1)
        assertSame(devices.sources.last(), devices.focused)
        devices.move(-2)
        assertSame(mac, devices.focused)
    }

    @Test fun movingPastLastComputerKeepsPreferredFocusThroughReconnect() {
        devices.connect(mac)
        devices.connect(pc)
        devices.choose()
        val request = devices.newSelection(pc)!!
        devices.devices()
        devices.move(1)
        assertSame(pc, devices.focused)
        assertEquals(1, devices.focusedIndex)
        val third = source(null, "192.168.1.6")
        devices.connect(third)
        assertSame(pc, devices.focused)
        assertEquals(1, devices.focusedIndex)
        assertEquals(3, devices.count)
        val replacement = source(pc.key, "192.168.1.8")
        devices.connect(replacement)
        devices.disconnect(pc)
        devices.disconnect(third)
        assertSame(replacement, devices.focused)
        assertEquals(1, devices.focusedIndex)
        devices.back()
        assertFalse(devices.opened)
        assertNull(devices.active)
        assertFalse(devices.acceptSelection(pc.peer, request))
        devices.open()
        assertTrue(devices.opened)
        assertNull(devices.active)
        assertSame(replacement, devices.focused)
        devices.choose()
        assertSame(replacement, devices.active)
        assertFalse(devices.acceptSelection(replacement.peer, request))
    }

    @Test fun pageMovesClampToFirstAndLastComputer() {
        val computers = List(7) { source(null, "192.168.1.${it + 2}") }
        computers.forEach { devices.connect(it) }
        devices.move(-1)
        assertEquals(0, devices.focusedIndex)
        devices.move(3)
        devices.move(3)
        assertSame(computers.last(), devices.focused)
        devices.move(3)
        assertEquals(6, devices.focusedIndex)
        assertSame(computers.last(), devices.focused)
        devices.move(1)
        assertSame(computers.last(), devices.focused)
        devices.move(-3)
        assertSame(computers[3], devices.focused)
        devices.move(-9)
        assertSame(computers.first(), devices.focused)
    }

    @Test fun reopeningFallsBackToAvailableComputerIfPreferredOneLeft() {
        devices.connect(mac)
        devices.move(1)
        devices.connect(pc)
        assertSame(mac, devices.focused)
        devices.move(1)
        assertSame(pc, devices.focused)
        devices.back()
        devices.disconnect(pc)
        devices.open()
        assertSame(mac, devices.focused)
        assertNull(devices.active)
        devices.move(1)
        devices.choose()
        assertSame(mac, devices.active)
        devices.disconnect(mac)
        devices.open()
        devices.move(1)
        assertFalse(devices.opened)
        assertEquals(0, devices.count)
        assertNull(devices.focused)
        assertNull(devices.active)
    }

    @Test fun duplicateAnnouncementReplacesOnlyTheMatchingInstallation() {
        devices.connect(mac)
        devices.connect(pc)
        devices.choose()
        val old = devices.newSelection(pc)!!
        val replacement = source(pc.key.uppercase(), "192.168.1.8")
        assertSame(pc, devices.connect(replacement))
        devices.disconnect(pc)
        assertEquals(listOf(mac, replacement), devices.sources)
        assertSame(replacement, devices.active)
        assertSame(replacement, devices.focused)
        assertFalse(devices.acceptSelection(replacement.peer, old))
        assertFalse(devices.acceptSelection(pc.peer, old))
    }

    @Test fun pendingPlaybackRequiresTheRightPeerAndOnlyWorksOnce() {
        devices.connect(mac)
        devices.choose()
        val id = devices.newSelection(mac)!!
        devices.connect(pc)
        devices.disconnect(pc)
        assertFalse(devices.acceptSelection("192.168.1.4", id))
        assertFalse(devices.acceptSelection(mac.peer, "invalid"))
        assertTrue(devices.acceptSelection(mac.peer, id.uppercase()))
        assertFalse(devices.acceptSelection(mac.peer, id))
    }

    @Test fun switchingDevicesOrTimingOutDiscardsLateLoadsEvenOnSameIP() {
        devices.connect(pc)
        devices.connect(mac)
        devices.choose()
        val stale = devices.newSelection(pc)!!
        devices.devices()
        devices.move(1)
        devices.choose()
        val timedOut = devices.newSelection(mac)!!
        devices.cancelSelection(mac)
        assertFalse(devices.acceptSelection(mac.peer, timedOut))
        val current = devices.newSelection(mac)!!
        assertFalse(devices.acceptSelection(pc.peer, stale))
        devices.cancelSelection(pc)
        assertTrue(devices.acceptSelection(mac.peer, current))
    }

    @Test fun activeDisconnectShowsPickerInsteadOfOpeningUnrelatedFolder() {
        devices.connect(mac)
        devices.connect(pc)
        devices.choose()
        val id = devices.newSelection(pc)!!
        devices.disconnect(pc)
        assertTrue(devices.opened)
        assertNull(devices.active)
        assertSame(mac, devices.focused)
        assertFalse(devices.acceptSelection(pc.peer, id))
        devices.disconnect(mac)
        assertFalse(devices.opened)
        assertNull(devices.focused)
    }

    @Test fun legacyLibrariesUsePeerAddressAndNoRequestIdentifier() {
        val first = source(null)
        val second = source(null, "192.168.1.4")
        devices.connect(first)
        devices.choose()
        assertNull(devices.newSelection(first))
        devices.connect(second)
        devices.connect(mac)
        assertEquals(3, devices.count)
        assertSame(first, devices.connect(source(null)))
        assertEquals(3, devices.count)
        assertTrue(second.acceptsReply(null))
        assertFalse(second.acceptsReply(mac.beginRequest()))
    }

    @Test fun onlyLatestRequestOwnsPagesErrorsAndChunksFromItsSource() {
        assertFalse(pc.acceptsReply(null))
        val old = mac.beginRequest()!!
        val other = pc.beginRequest()!!
        val retried = mac.beginRequest()!!
        assertFalse(mac.acceptsReply(old))
        assertFalse(mac.acceptsReply(other))
        assertFalse(mac.acceptsReply(null))
        assertTrue(mac.acceptsReply(retried))
        assertTrue(mac.acceptsReply(retried.uppercase()))
        assertTrue(pc.acceptsReply(other))
    }
}
