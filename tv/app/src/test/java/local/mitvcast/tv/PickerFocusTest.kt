package local.mitvcast.tv

import org.junit.Assert.*
import org.junit.Test

class PickerFocusTest {
    private val devices = LibrarySwitcher(null)
    private val focus = PickerFocus(devices)
    private val mac = LibrarySource("192.168.1.8", "A", "Mac", "macOS", null)
    private val pc = LibrarySource("192.168.1.9", "B", "PC", "Windows", null)

    @Test fun onlyLiveAndVodRemainWithoutComputers() {
        assertEquals(2, focus.size)
        assertEquals(0, focus.index)
        assertEquals(OnlineKind.LIVE, focus.kind)
        focus.move(1)
        assertEquals(1, focus.index)
        assertEquals(OnlineKind.VOD, focus.kind)
        focus.move(1)
        assertEquals(1, focus.index)
        assertEquals(OnlineKind.VOD, focus.confirm())
        focus.move(-2)
        assertEquals(0, focus.index)
        assertEquals(OnlineKind.LIVE, focus.kind)
        assertNull(devices.focused)
    }

    @Test fun automaticLiveFocusYieldsToDiscoveryAndReturnsWhenLastComputerLeaves() {
        assertEquals(OnlineKind.LIVE, focus.kind)
        devices.connect(mac)
        assertEquals(3, focus.size)
        assertEquals(0, focus.index)
        assertNull(focus.kind)
        assertSame(mac, devices.focused)
        assertNull(focus.confirm())
        devices.choose()
        assertSame(mac, devices.active)
        devices.disconnect(mac)
        assertNull(devices.active)
        assertNull(devices.focused)
        assertEquals(2, focus.size)
        assertEquals(0, focus.index)
        assertEquals(OnlineKind.LIVE, focus.kind)
    }

    @Test fun confirmingDefaultLiveProtectsItFromLateDiscovery() {
        assertEquals(OnlineKind.LIVE, focus.confirm())
        devices.connect(mac)
        devices.connect(pc)
        assertEquals(4, focus.size)
        assertEquals(2, focus.index)
        assertEquals(OnlineKind.LIVE, focus.kind)
        assertNull(devices.active)
        focus.move(-1)
        assertEquals(1, focus.index)
        assertNull(focus.kind)
        assertSame(pc, devices.focused)
    }

    @Test fun movingAgainstTheFirstEdgeStillCountsAsChoosingLive() {
        focus.move(-1)
        devices.connect(mac)
        assertEquals(OnlineKind.LIVE, focus.kind)
        assertEquals(1, focus.index)
        assertNull(devices.active)
    }

    @Test fun explicitMoveProtectsOnlineCardAcrossConnectionChanges() {
        focus.move(1)
        devices.connect(mac)
        devices.connect(pc)
        assertEquals(4, focus.size)
        assertEquals(3, focus.index)
        assertEquals(OnlineKind.VOD, focus.kind)
        devices.disconnect(mac)
        assertEquals(2, focus.index)
        assertEquals(OnlineKind.VOD, focus.kind)
        devices.disconnect(pc)
        assertEquals(1, focus.index)
        assertEquals(OnlineKind.VOD, focus.kind)
        focus.move(-1)
        devices.connect(pc)
        assertEquals(OnlineKind.LIVE, focus.kind)
        assertEquals(1, focus.index)
        focus.move(-1)
        assertNull(focus.confirm())
        devices.choose()
        assertSame(pc, devices.active)
    }

    @Test fun pageMovesAcrossTheLastComputerAndBothOnlineEntriesWithoutAGap() {
        devices.connect(mac)
        devices.connect(pc)
        focus.move(5)
        assertEquals(3, focus.index)
        assertEquals(OnlineKind.VOD, focus.kind)
        focus.move(-1)
        assertEquals(2, focus.index)
        assertEquals(OnlineKind.LIVE, focus.kind)
        focus.move(-1)
        assertSame(pc, devices.focused)
        assertNull(focus.kind)
        focus.move(-5)
        assertEquals(0, focus.index)
        assertSame(mac, devices.focused)
        assertNull(focus.kind)
    }
}
