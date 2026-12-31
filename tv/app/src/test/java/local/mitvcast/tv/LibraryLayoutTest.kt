package local.mitvcast.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class LibraryLayoutTest {
    @Test fun gridPreservesTheColumnAcrossScreenAndBatchBoundaries() {
        assertEquals(8, LibraryLayout.vertical(4, 35, true, true))
        assertEquals(33, LibraryLayout.vertical(29, 35, true, true))
        assertEquals(29, LibraryLayout.vertical(33, 35, true, false))
        assertEquals(31, LibraryLayout.horizontal(32, true, false))
        assertEquals(32, LibraryLayout.horizontal(31, true, true))
    }

    @Test fun partialLastRowIsReachableAndBoundaryMovesEnterToolbar() {
        assertNull(LibraryLayout.vertical(2, 10, true, false))
        assertEquals(9, LibraryLayout.vertical(7, 10, true, true))
        assertNull(LibraryLayout.vertical(8, 10, true, true))
        assertNull(LibraryLayout.vertical(0, 1, true, true))
        assertNull(LibraryLayout.vertical(0, 0, true, false))
    }

    @Test fun listKeepsLineAndPageNavigation() {
        assertEquals(8, LibraryLayout.vertical(7, 32, false, true))
        assertEquals(7, LibraryLayout.vertical(8, 32, false, false))
        assertEquals(8, LibraryLayout.horizontal(6, false, true))
        assertEquals(0, LibraryLayout.horizontal(12, false, false))
        assertNull(LibraryLayout.vertical(31, 32, false, true))
    }

    @Test fun bothViewsFitEachScreenInsideOneDesktopBatch() {
        for (i in 0..250) {
            val first = LibraryLayout.start(i)
            assertEquals(0, first % LibraryLayout.COLUMNS)
            assertEquals(i / 32, first / 32)
            assertEquals(i / 32, (first + LibraryLayout.PAGE - 1) / 32)
        }
    }
}
