package dev.grainwire.internal

import kotlinx.coroutines.Dispatchers
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Test
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit

class HandlerQueueTest {
    @Test
    fun `the app has caught up once half of the calls and half of their bytes are worked off`() {
        fun caughtUp(limit: Int, maxBytes: Long): List<Boolean> {
            val queue = HandlerQueue(limit, maxBytes, Dispatchers.Default, onError = { throw it }, onCaughtUp = {})
            val seen = CopyOnWriteArrayList<Boolean>()
            val queued = CompletableFuture<Unit>()
            val over = CompletableFuture<Unit>()
            val handler = Handler<() -> Unit> { seen.add(queue.tellWhenCaughtUp()) }
            queue.add(handler) { queued.get(10, TimeUnit.SECONDS) }
            repeat(4) { queue.add(handler, 25) { it() } }
            queue.add(handler) { over.complete(Unit) }
            queued.complete(Unit)
            over.get(10, TimeUnit.SECONDS)
            return seen
        }

        // Behind each of the four calls wait 75, 50, 25 and 0 bytes, and 4, 3, 2 and 1 calls.
        assertEquals(listOf(false, true, true, true), caughtUp(limit = 100, maxBytes = 100))
        assertEquals(listOf(false, false, true, true), caughtUp(limit = 4, maxBytes = 1000))
    }
}
