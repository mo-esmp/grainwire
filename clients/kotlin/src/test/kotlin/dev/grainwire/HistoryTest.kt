package dev.grainwire

import dev.grainwire.support.Missed
import dev.grainwire.support.Published
import dev.grainwire.support.ScriptedGateway
import dev.grainwire.support.changed
import dev.grainwire.support.joinedReply
import dev.grainwire.support.json
import dev.grainwire.support.resynced
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import dev.grainwire.support.value
import dev.grainwire.support.watch
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

/** Kept events and pages of history, against a gateway the test scripts. */
class HistoryTest {
    // ---------------------------------------------------------------- a room that keeps events

    @Test
    fun `a room names its place after a reconnect, and gets the missed kept events before the snapshot`() = scripted {
        val room = join(connected(), snapshot(h = 2))
        val seen = room.watch()
        deliver(changed(1, 1, h = 3))
        reconnected()

        // The join after the reconnect says which room the client followed and how far it got in its history.
        val rejoin = untilSent("sys/join", 2)
        assertEquals(json("cmd" to rejoin.cmd, "create" to false, "ri" to "i1", "h" to 3), rejoin.body)

        // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which the
        // app already has.
        val missed = listOf(Missed(3, 1), Missed(5, 4), Missed(6, 5))
        deliver(snapshot(value = 5, h = 6, after = 3, missed = missed, se = "e2"))
        reply(rejoin, joinedReply)
        deliver(changed(1, 6, h = 7, se = "e2"))
        assertEquals(listOf("S0", "E1#1h3", "E4h5r", "E5h6r", "S5", "E6#1h7"), seen)
    }

    @Test
    fun `a room that has seen no kept event joins again with what it always sent`() = scripted {
        join(connected())
        reconnected()
        val rejoin = untilSent("sys/join", 2)
        assertEquals(json("cmd" to rejoin.cmd, "create" to false), rejoin.body)
    }

    @Test
    fun `a room names its place in a sync, and tells the app of a gap in the catch-up with the snapshot`() = scripted {
        val room = join(connected(), snapshot(h = 2))
        val seen = room.watch()
        val syncing = start { room.sync() }
        val sync = untilSent("sys/sync", 1)
        assertEquals(json("cmd" to sync.cmd, "ri" to "i1", "se" to "e1", "seq" to 0, "h" to 2), sync.body)
        val missed = listOf(Missed(399, 298), Missed(400, 299))
        deliver(snapshot(at = 300, value = 300, h = 400, after = 2, missed = missed, gap = true))
        reply(sync, resynced)
        syncing.value
        assertEquals(listOf("S0", "E298h399r", "E299h400r", "S300!"), seen)

        // A handler added afterwards gets the snapshot the room has, and is told of its gap too.
        val late = room.watch()
        settle()
        assertEquals(listOf("S300!"), late)
    }

    @Test
    fun `a snapshot that could hide kept events is held back until the room has been asked`() = scripted {
        val room = join(connected(), snapshot(h = 2))
        val seen = room.watch()

        // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the room
        // was never told where this client is. The client does not apply it; it asks, from where it stands.
        deliver(changed(1, 1, h = 3))
        deliver(snapshot(value = 9, h = 5, se = "e2"))
        val sync = untilSent("sys/sync", 1)
        assertEquals(json("cmd" to sync.cmd, "ri" to "i1", "se" to "e1", "seq" to 1, "h" to 3), sync.body)
        assertEquals(listOf("S0", "E1#1h3"), seen)
        assertEquals(value(0), room.view)
        deliver(snapshot(value = 9, h = 5, after = 3, missed = listOf(Missed(4, 7), Missed(5, 9)), se = "e2"))
        reply(sync, resynced)
        assertEquals(listOf("S0", "E1#1h3", "E7h4r", "E9h5r", "S9"), seen)
    }

    @Test
    fun `a room asks once its join is over when a snapshot is held back in the middle of it`() = scripted {
        join(connected(), snapshot(h = 2))
        reconnected()
        val rejoin = untilSent("sys/join", 2)
        deliver(snapshot(value = 9, h = 5, se = "e2"))
        pass(1000)
        assertEquals(0, sent("sys/sync").size)
        reply(rejoin, joinedReply)
        assertEquals(JsonPrimitive(2), sent("sys/sync").single().body["h"])
    }

    // ---------------------------------------------------------------- pages of history

    /** Answers a history request with a page of "changed" events at the given positions. */
    private fun ScriptedGateway.page(to: Published, positions: List<Long>, next: Long? = null) = reply(
        to,
        json(
            "status" to "ok",
            "code" to "history",
            "ri" to "i1",
            "events" to positions.map { json("t" to "changed", "h" to it, "d" to value(it.toInt() * 10)) },
            "next" to next,
        ),
    )

    private val HistoryPage.positions get() = events.map { it.position }
    private val Published.before get() = body["before"]

    @Test
    fun `pages go backwards from what the app has been given`() = scripted {
        val room = join(connected(), snapshot(h = 10))
        deliver(changed(1, 11, h = 11))

        // Without a position the first page ends just before the join: the live event after it is not asked for again.
        var paging = start { room.history(limit = 2) }
        val first = untilSent("sys/history", 1)
        assertEquals(json("cmd" to first.cmd, "ri" to "i1", "before" to 11, "limit" to 2), first.body)
        page(first, listOf(8, 10), next = 8)
        assertEquals(listOf<Long>(8, 10), paging.value.positions)
        assertTrue(paging.value.more)
        assertEquals("changed" to value(80), paging.value.events.first().run { name to data })

        // A position the app names does not move where the pages without one continue.
        paging = start { room.history(before = 5) }
        val named = untilSent("sys/history", 2)
        assertEquals(json("cmd" to named.cmd, "ri" to "i1", "before" to 5), named.body)
        page(named, emptyList())
        assertEquals(emptyList<Long>(), paging.value.positions)
        assertFalse(paging.value.more)

        // The next page without a position ends where the first one began. It is the last: the reply names no next.
        paging = start { room.history() }
        val second = untilSent("sys/history", 3)
        assertEquals(json("cmd" to second.cmd, "ri" to "i1", "before" to 8), second.body)
        page(second, listOf(3))
        assertEquals(listOf<Long>(3), paging.value.positions)

        // Arguments are checked before anything is sent.
        for ((limit, before) in listOf(0 to null, 101 to null, null to 0L)) {
            start { room.history(limit, before) }.failedWith<IllegalArgumentException>()
        }
        assertEquals(3, sent("sys/history").size)
    }

    @Test
    fun `pages asked for at the same time follow one another, so none is returned twice`() = scripted {
        val room = join(connected(), snapshot(h = 10))
        val first = start { room.history(limit = 1) }
        val second = start { room.history(limit = 1) }
        val named = start { room.history(limit = 1, before = 4) }
        val third = start { room.history(limit = 1) }

        // Only the first is sent, and the one that names its position, which does not wait in that line.
        pass(500)
        val (firstRequest, namedRequest) = sent("sys/history")
        assertEquals(2, sent("sys/history").size)
        assertEquals(JsonPrimitive(11) to JsonPrimitive(4), firstRequest.before to namedRequest.before)
        page(firstRequest, listOf(10), next = 10)
        assertEquals(listOf<Long>(10), first.value.positions)
        val secondRequest = untilSent("sys/history", 3)
        assertEquals(JsonPrimitive(10), secondRequest.before)
        page(secondRequest, listOf(9), next = 9)
        assertEquals(listOf<Long>(9), second.value.positions)
        page(namedRequest, listOf(3), next = 3)
        assertEquals(listOf<Long>(3), named.value.positions)
        val thirdRequest = untilSent("sys/history", 4)
        assertEquals(JsonPrimitive(9), thirdRequest.before)
        page(thirdRequest, listOf(8))
        assertEquals(listOf<Long>(8), third.value.positions)
    }

    @Test
    fun `pages go on when one fails or is cancelled, from where they stood`() = scripted {
        val room = join(connected(), snapshot(h = 10))
        val refused = start { room.history(limit = 1) }
        val cancelled = start { room.history(limit = 1) }
        val waiting = start { room.history(limit = 1) }
        val last = start { room.history(limit = 1) }
        reply(untilSent("sys/history", 1), json("status" to "rejected", "code" to "bad-payload"))
        refused.failedWith<RejectedException>()

        // One that waits in line is taken out of it, and one that is under way makes way for the next.
        untilSent("sys/history", 2)
        waiting.cancel()
        settle()
        assertEquals(2, sent("sys/history").size)
        cancelled.cancel()
        settle()
        val request = untilSent("sys/history", 3)
        assertEquals(JsonPrimitive(11), request.before)
        page(request, listOf(10), next = 10)
        assertEquals(listOf<Long>(10), last.value.positions)
        assertEquals(3, sent("sys/history").size)
    }

    @Test
    fun `pages do not move back when one arrives after a gap set the starting point anew`() = scripted {
        val room = join(connected(), snapshot(h = 10))
        val early = start { room.history(limit = 2) }
        val earlyRequest = untilSent("sys/history", 1)

        // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
        val syncing = start { room.sync() }
        val sync = untilSent("sys/sync", 1)
        val missed = listOf(Missed(499, 1), Missed(500, 2))
        deliver(snapshot(at = 300, value = 300, h = 500, after = 10, missed = missed, gap = true))
        reply(sync, resynced)
        syncing.value
        page(earlyRequest, listOf(9, 10), next = 9)
        assertEquals(listOf<Long>(9, 10), early.value.positions)
        val late = start { room.history(limit = 2) }
        val lateRequest = untilSent("sys/history", 2)
        assertEquals(JsonPrimitive(499), lateRequest.before)
        page(lateRequest, listOf(497, 498), next = 497)
        assertEquals(listOf<Long>(497, 498), late.value.positions)
    }
    @Test
    fun `a thousand pages that wait fail together, on a thread with little stack`() {
        var failure: Throwable? = null
        val thread = Thread(null, {
            scripted {
                val client = connected()
                val room = join(client)
                val pages = List(1_000) { start { room.history() } }
                start { room.history() }.failedWith<NotSentException>()
                client.close()
                settle()
                // One page is asked for at a time: only the first had been sent.
                pages.first().failedWith<OutcomeUnknownException>()
                pages.drop(1).forEach { it.failedWith<NotConnectedException>() }
            }
        }, "little stack", 256 * 1024)
        thread.setUncaughtExceptionHandler { _, error -> failure = error }
        thread.start()
        thread.join()
        failure?.let { throw it }
    }
}
