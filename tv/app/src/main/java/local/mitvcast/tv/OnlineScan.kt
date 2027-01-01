package local.mitvcast.tv

import java.util.Collections
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit.MILLISECONDS
import java.util.concurrent.TimeUnit.NANOSECONDS
import kotlin.concurrent.thread

internal data class ScanProgress(
    val checked: Int,
    val total: Int,
    val unavailable: Set<String>,
    val finished: Boolean
)

/** One page, one run. Only the coordinator delivers snapshots. */
internal class OnlineScan(private val check: (OnlineEntry) -> ProbeResult) {
    private val workers = Executors.newFixedThreadPool(4) { task ->
        Thread(task, "MiTVCast-probe").apply { isDaemon = true }
    }
    private var timeoutMillis = 90_000L
    private var started = false
    @Volatile private var cancelled = false
    @Volatile private var coordinator: Thread? = null

    // Exercise the same deadline path with a shorter budget in unit tests.
    internal constructor(timeoutMillis: Long, check: (OnlineEntry) -> ProbeResult) : this(check) {
        require(timeoutMillis in 1..90_000L)
        this.timeoutMillis = timeoutMillis
    }

    @Synchronized fun start(rows: List<OnlineEntry>, progress: (ScanProgress) -> Unit) {
        if (started || cancelled) return
        started = true
        val deadline = System.nanoTime() + MILLISECONDS.toNanos(timeoutMillis)
        val targets = rows.asSequence().filterNot { it.detail }.distinctBy { it.url }.toList()
        coordinator = thread(start = false, isDaemon = true, name = "MiTVCast-scan") {
            try {
                scan(targets, deadline, progress)
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
            } catch (e: RejectedExecutionException) {
                if (!cancelled) throw e
            } finally {
                workers.shutdownNow()
                coordinator = null
            }
        }
        coordinator?.start()
    }

    @Synchronized fun cancel() {
        cancelled = true
        coordinator?.interrupt()
        workers.shutdownNow()
    }

    private fun scan(targets: List<OnlineEntry>, deadline: Long, progress: (ScanProgress) -> Unit) {
        val unavailable = linkedSetOf<String>()
        var checked = 0
        var reported = -1
        fun remaining() = deadline - System.nanoTime()
        fun publish(finished: Boolean) {
            val snapshot = synchronized(unavailable) {
                if (!finished && checked == reported) return
                reported = checked
                ScanProgress(checked, targets.size, Collections.unmodifiableSet(LinkedHashSet(unavailable)), finished)
            }
            if (!cancelled) progress(snapshot)
        }

        if (targets.isNotEmpty()) publish(false)
        for (entry in targets) {
            if (cancelled || remaining() <= 0) break
            workers.execute {
                if (cancelled || remaining() <= 0) return@execute
                val result = try {
                    check(entry)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    return@execute
                } catch (_: Exception) {
                    ProbeResult.UNKNOWN
                }
                synchronized(unavailable) {
                    if (cancelled || remaining() <= 0 || Thread.currentThread().isInterrupted) return@execute
                    if (result == ProbeResult.UNAVAILABLE) unavailable.add(entry.url)
                    checked++
                }
            }
        }
        workers.shutdown()
        while (!cancelled) {
            val left = remaining()
            if (left <= 0 || workers.awaitTermination(minOf(left, MILLISECONDS.toNanos(200)), NANOSECONDS)) break
            if (remaining() > 0) publish(false)
        }
        workers.shutdownNow()
        if (!cancelled) publish(true)
    }
}
