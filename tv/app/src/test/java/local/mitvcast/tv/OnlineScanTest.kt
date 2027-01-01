package local.mitvcast.tv

import local.mitvcast.tv.ProbeResult.*
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.atomic.AtomicInteger

class OnlineScanTest {
    private fun row(i: Int) = OnlineEntry("节目 $i", "https://media.test/$i.mp4")

    private class Events {
        val updates = CopyOnWriteArrayList<ScanProgress>()
        val callers = CopyOnWriteArrayList<Thread>()
        private val done = CountDownLatch(1)

        fun record(event: ScanProgress) {
            callers.add(Thread.currentThread())
            updates.add(event)
            if (event.finished) done.countDown()
        }

        fun last(): ScanProgress {
            assertTrue("missing final progress", done.await(5, SECONDS))
            assertEquals(1, updates.count { it.finished })
            assertEquals(1, callers.distinct().size)
            assertFalse(callers.contains(Thread.currentThread()))
            return updates.last()
        }
    }

    @Test fun emptyAndDetailsOnlyFinishOnceOffCallerThread() {
        for (rows in listOf(emptyList(), listOf(row(0).copy(detail = true)))) {
            val events = Events()
            val scan = OnlineScan { error("nothing to check") }
            scan.start(rows, events::record)
            assertEquals(ScanProgress(0, 0, emptySet(), true), events.last())
            assertEquals(1, events.updates.size)
        }
    }

    @Test fun filtersDetailsBeforeDeduplicatingAndOnlyMarksConfirmedFailures() {
        val calls = CopyOnWriteArrayList<OnlineEntry>()
        val scan = OnlineScan {
            calls.add(it)
            when (it.url) {
                row(1).url -> UNAVAILABLE
                row(2).url -> UNKNOWN
                row(3).url -> throw IllegalArgumentException()
                else -> AVAILABLE
            }
        }
        val events = Events()
        val input = (1..4).map(::row).toMutableList()
        input.add(0, row(1).copy(detail = true))
        input.add(row(1).copy(title = "重复"))
        input.add(row(5).copy(detail = true))
        scan.start(input, events::record)
        input.clear()
        scan.start(listOf(row(6)), events::record)
        assertEquals(ScanProgress(4, 4, setOf(row(1).url), true), events.last())
        assertEquals((1..4).map(::row), calls.sortedBy { it.title })
    }

    @Test fun atMostFourChecksRunAtOnce() {
        val running = AtomicInteger()
        val peak = AtomicInteger()
        val started = CountDownLatch(4)
        val gate = CountDownLatch(1)
        val events = Events()
        val scan = OnlineScan {
            val concurrent = running.incrementAndGet()
            peak.updateAndGet { old -> maxOf(old, concurrent) }
            started.countDown()
            try { gate.await(); AVAILABLE } finally { running.decrementAndGet() }
        }
        try {
            scan.start((1..32).map(::row), events::record)
            assertTrue(started.await(3, SECONDS))
            gate.countDown()
            assertEquals(ScanProgress(32, 32, emptySet(), true), events.last())
            assertEquals(4, peak.get())
        } finally {
            gate.countDown()
            scan.cancel()
        }
    }

    @Test fun intermediateSnapshotsAreOrderedImmutableAndNeverChange() {
        val firstUpdate = CountDownLatch(1)
        val events = Events()
        val scan = OnlineScan {
            if (it.url != row(1).url) firstUpdate.await()
            UNAVAILABLE
        }
        try {
            scan.start((1..3).map(::row)) {
                events.record(it)
                if (it.checked == 1 && !it.finished) firstUpdate.countDown()
            }
            val last = events.last()
            assertEquals((1..3).map { row(it).url }.toSet(), last.unavailable)
            val partial = events.updates.first { it.checked == 1 }
            assertEquals(setOf(row(1).url), partial.unavailable)
            assertTrue(events.updates.zipWithNext().all { (a, b) -> a.checked <= b.checked && !a.finished })
            assertThrows(UnsupportedOperationException::class.java) {
                (partial.unavailable as MutableSet<String>).clear()
            }
        } finally {
            firstUpdate.countDown()
            scan.cancel()
        }
    }

    @Test fun cancelImmediatelyInterruptsActiveChecksAndDropsQueuedWork() {
        val calls = AtomicInteger()
        val started = CountDownLatch(4)
        val interrupted = CountDownLatch(4)
        val gate = CountDownLatch(1)
        val events = Events()
        val scan = OnlineScan {
            calls.incrementAndGet()
            started.countDown()
            try {
                gate.await()
            } catch (e: InterruptedException) {
                interrupted.countDown()
                throw e
            }
            UNAVAILABLE
        }
        try {
            scan.start((1..60).map(::row), events::record)
            assertTrue(started.await(3, SECONDS))
            scan.cancel()
            scan.cancel()
            assertTrue(interrupted.await(2, SECONDS))
            assertEquals(4, calls.get())
            assertTrue(events.updates.none { it.finished || it.checked > 0 })
        } finally {
            scan.cancel()
            gate.countDown()
        }
    }

    @Test fun deadlineReportsPartialResultsAndInterruptsPendingProbe() {
        val interrupted = CountDownLatch(1)
        val gate = CountDownLatch(1)
        val events = Events()
        val scan = OnlineScan(800) {
            if (it.url == row(2).url) {
                try { gate.await() } finally { interrupted.countDown() }
            }
            UNAVAILABLE
        }
        try {
            scan.start(listOf(row(1), row(2)), events::record)
            assertEquals(ScanProgress(1, 2, setOf(row(1).url), true), events.last())
            assertTrue(interrupted.await(2, SECONDS))
        } finally {
            scan.cancel()
            gate.countDown()
        }
    }
}
