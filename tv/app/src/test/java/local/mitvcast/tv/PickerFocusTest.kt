package local.mitvcast.tv

import org.junit.Assert.*
import org.junit.Test

class PickerFocusTest {
    private val devices = LibrarySwitcher(null)
    private val focus = PickerFocus(devices)

    @Test fun onlineTilesRemainAvailableWithoutComputers() {
        assertEquals(3, focus.size)
        assertEquals(0, focus.index)
        focus.move(1)
        assertEquals(OnlineKind.LIVE, focus.kind)
        focus.move(1)
        focus.move(1)
        assertEquals(OnlineKind.VOD, focus.kind)
        focus.move(-2)
        assertNull(focus.kind)
        assertEquals(0, focus.index)
    }

    @Test fun activeOnlineCardDoesNotJumpWhenSharesChange() {
        focus.move(1)
        val a = LibrarySource("192.168.1.8", "A", "Mac", "macOS", null)
        val b = LibrarySource("192.168.1.9", "B", "PC", "Windows", null)
        devices.connect(a)
        devices.connect(b)
        assertEquals(3, focus.index)
        assertEquals(5, focus.size)
        devices.disconnect(a)
        assertEquals(2, focus.index)
        focus.move(-1)
        assertNull(focus.kind)
        assertNull(devices.focused)
        focus.move(-1)
        assertSame(b, devices.focused)
        devices.choose()
        assertSame(b, devices.active)
    }
}
