package dev.grainwire

import dev.grainwire.support.Missed
import dev.grainwire.support.changed
import dev.grainwire.support.json
import dev.grainwire.support.ok
import dev.grainwire.support.resynced
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import dev.grainwire.support.value
import dev.grainwire.support.watch
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.ValueSource
import java.util.Collections
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executor
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlin.coroutines.CoroutineContext

/** An app whose handlers cannot keep up with a room, against a gateway the test scripts. */
class SlowHandlerTest {
    /** Where an app's handlers run that is busy with something else: nothing runs until the test says so. */
    private class BusyThread : CoroutineDispatcher() {
        private val waiting = ArrayDeque<Runnable>()

        /** How many times work of others would have had a turn. */
        var turns = 0
            private set

        override fun dispatch(context: CoroutineContext, block: Runnable) {
            waiting.addLast(block)
        }

        fun runAll() {
            while (true) {
                (waiting.removeFirstOrNull() ?: return).run()
                turns++
            }
        }
    }

    @Test
    fun `calls that wait for a busy app are limited, and the room carries on from a snapshot`() = scripted {
        val app = BusyThread()
        val room = join(
            connected {
                handlerDispatcher = app
                maxPendingHandlerCalls = 10
            },
        )
        val seen = room.watch()

        // Fifty events arrive while the app is busy. The client keeps reading its connection all the while, and the room's
        // own properties stay current: a request sent after the events is answered.
        for (seq in 1..50) deliver(changed(seq, seq))
        val probing = start { room.request("add") }
        reply(untilSent("cmd/add", 1), ok(50))
        assertEquals(JsonPrimitive(50), probing.value)

        // The room asks the server for nothing as long as the app has not caught up.
        pass(14_000)
        assertEquals(0, sent("sys/sync").size)
        assertEquals(emptyList<String>(), seen)

        // The app works off what waited: the first snapshot and nine events, not fifty. Then the room asks for the state as
        // it is now.
        app.runAll()
        settle()
        val sync = sent("sys/sync").single()
        assertEquals(JsonPrimitive(-1), sync.body["seq"])
        deliver(snapshot(at = 50, value = 50))
        reply(sync, resynced)
        deliver(changed(51, 51))
        app.runAll()

        // What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed, and the
        // events after it.
        assertEquals(listOf("S0") + (1..9).map { "E$it#$it" } + listOf("S50", "E51#51"), seen)
        assertEquals(value(50), room.view)
    }

    @Test
    fun `calls that wait for a busy app are limited by the size of their messages too`() = scripted {
        val app = BusyThread()
        val room = join(
            connected {
                handlerDispatcher = app
                maxIncomingMessageBytes = 4_096
            },
        )
        val seen = room.watch()
        // A message counts once, however many handlers it is for.
        room.on<JsonElement>("changed") { _, _ -> }
        room.onAny { _, _: JsonElement, _ -> }
        app.runAll()

        // 16 times 4,096 bytes may wait: 16 of these events, and not 17.
        for (seq in 1..30) deliverSized(changed(seq, seq), 4_000)
        app.runAll()
        settle()
        assertEquals(listOf("S0") + (1..16).map { "E$it#$it" }, seen)
        val sync = sent("sys/sync").single()
        assertEquals(JsonPrimitive(-1), sync.body["seq"])
        deliver(snapshot(at = 30, value = 30))
        reply(sync, resynced)

        // What was called makes room again.
        for (seq in 31..60) {
            deliverSized(changed(seq, seq), 4_000)
            app.runAll()
        }
        assertEquals(listOf("S30") + (31..60).map { "E$it#$it" }, seen.drop(17))
    }

    @Test
    fun `a snapshot counts for what waits too, and the room goes on only once half of it is worked off`() = scripted {
        val app = BusyThread()
        val room = join(
            connected {
                handlerDispatcher = app
                maxIncomingMessageBytes = 4_096
            },
        )
        val seen = room.watch()
        repeat(2) { room.onSnapshot<JsonElement> { _, _ -> } }
        app.runAll()
        for (at in 1..20) deliverSized(snapshot(at = at, value = at), 4_000)
        app.runAll()
        settle()
        assertEquals((0..16).map { "S$it" }, seen)
        assertEquals(1, sent("sys/sync").size)
    }

    @Test
    fun `kept events whose handler calls were skipped are replayed with the snapshot the room carries on from`() =
        scripted {
            val app = BusyThread()
            val room = join(
                connected {
                    handlerDispatcher = app
                    maxPendingHandlerCalls = 10
                },
                snapshot(h = 0),
            )
            val seen = room.watch()
            for (seq in 1..50) deliver(changed(seq, seq, h = seq.toLong()))

            // The room names the last kept event the app was given, not the last one that arrived.
            app.runAll()
            settle()
            val sync = sent("sys/sync").single()
            assertEquals(json("cmd" to sync.cmd, "ri" to "i1", "se" to "e1", "seq" to -1, "h" to 9), sync.body)

            // The server answers with the newest of what was missed and tells of the rest.
            val missed = listOf(Missed(49, 49), Missed(50, 50))
            deliver(snapshot(at = 50, value = 50, h = 50, after = 9, missed = missed, gap = true))
            reply(sync, resynced)
            deliver(changed(51, 51, h = 51))
            app.runAll()
            val expected = listOf("S0") + (1..9).map { "E$it#${it}h$it" } + listOf("E49h49r", "E50h50r", "S50!", "E51#51h51")
            assertEquals(expected, seen)
        }

    @Test
    fun `a room that is skipping asks again when its snapshot does not come, and names its place after a reconnect`() =
        scripted {
            val app = BusyThread()
            val room = join(
                connected {
                    handlerDispatcher = app
                    maxPendingHandlerCalls = 10
                },
                snapshot(h = 0),
            )
            val seen = room.watch()
            for (seq in 1..20) deliver(changed(seq, seq, h = seq.toLong()))
            app.runAll()
            settle()
            val first = sent("sys/sync").single()
            reply(first, resynced) // and its snapshot is lost
            val second = untilSent("sys/sync", 2)
            assertTrue(second.at - first.at in 2000..2100, "asked again after ${second.at - first.at} ms")
            assertEquals(first.body["h"], second.body["h"])

            reconnected()
            val rejoin = untilSent("sys/join", 2)
            assertEquals(JsonPrimitive(9), rejoin.body["h"])
            deliver(snapshot(at = 20, value = 20, h = 20, after = 9, missed = (10..20).map { Missed(it.toLong(), it) }))
            app.runAll()
            assertEquals((10..20).map { "E${it}h${it}r" } + "S20", seen.drop(10))
        }

    @Test
    fun `a late snapshot does not make the room forget the kept events the app was not given`() = scripted {
        val app = BusyThread()
        val room = join(
            connected {
                handlerDispatcher = app
                maxPendingHandlerCalls = 2
            },
            snapshot(se = "e2", h = 4),
        )
        val seen = room.watch()
        // The snapshot and event 5 wait for the app. There is no room for event 6.
        deliver(changed(1, 5, se = "e2", h = 5))
        deliver(changed(2, 6, se = "e2", h = 6))
        app.runAll()

        // A snapshot of an epoch the client never saw was on its way for a long time. It ends before event 6 and says nothing
        // of it.
        deliver(snapshot(at = 3, value = 4, h = 4))
        app.runAll()
        assertEquals(listOf("S4", "E5#1h5", "S4"), seen.toList().map { it.replace("S0", "S4") })

        // The room is asked with the place before event 6, whichever sync gets there, and its answer brings the event.
        val syncs = sent("sys/sync")
        assertEquals(listOf(JsonPrimitive(5)), syncs.map { it.body["h"] }.distinct())
        deliver(snapshot(at = 2, value = 6, se = "e2", h = 6, after = 5, missed = listOf(Missed(6, 6))))
        reply(syncs.last(), JsonObject(resynced + json("ri" to "i1", "se" to "e2", "at" to 2)))
        app.runAll()
        assertEquals(listOf("E6h6r", "S6"), seen.takeLast(2))
        deliver(changed(3, 7, se = "e2", h = 7))
        app.runAll()
        assertEquals("E7#3h7", seen.last())
    }

    @ParameterizedTest
    @ValueSource(strings = ["an executor that runs what it is given at once", "Dispatchers.Unconfined"])
    fun `a handler that blocks does not hold up the client where it would run on the client's own thread`(which: String) =
        scripted {
            val room = join(
                connected {
                    handlerDispatcher =
                        if (which.startsWith("an")) Executor(Runnable::run).asCoroutineDispatcher() else Dispatchers.Unconfined
                },
            )
            val called = CountDownLatch(1)
            val released = CountDownLatch(1)
            val seen = Collections.synchronizedList(mutableListOf<Int>())
            room.on<JsonElement>("changed") { data, _ ->
                called.countDown()
                val inTime = released.await(5, TimeUnit.SECONDS)
                seen.add(if (inTime) data.value else -1)
            }
            try {
                deliver(changed(1, 1))
                assertTrue(called.await(10, TimeUnit.SECONDS), "the handler is called")
                assertEquals(emptyList<Int>(), seen)

                // The client reads on, and gives a caller its reply.
                val adding = start { room.request("add") }
                reply(sent("cmd/add").single(), ok(5))
                assertEquals(JsonPrimitive(5), adding.value)
                for (seq in 2..5000) deliver(changed(seq, seq))
                assertEquals(emptyList<Int>(), seen)
            } finally {
                released.countDown()
            }

            // More calls than one turn has, one at a time and in order.
            settleUntil("a thousand calls") { seen.size >= 1000 }
            assertEquals((1..1000).toList(), seen.toList().take(1000))
        }

    @Test
    fun `a client whose app stays behind does not wake over and over`() = scripted {
        val app = BusyThread()
        val client = connected {
            handlerDispatcher = app
            maxPendingHandlerCalls = 2
        }
        join(client).watch()
        for (seq in 1..3) deliver(changed(seq, seq))
        // It has caught up for a moment, and the server does not answer the sync that follows.
        app.runAll()
        settle()
        untilSent("sys/sync", 1)
        pass(2500)
        val before = clockReads
        pass(2000)
        // All there is to do is to send the sync again.
        assertTrue(clockReads - before < 20, "${clockReads - before}")
    }

    @Test
    fun `the news that a room is closed or the connection lost reaches an app that is behind`() = scripted {
        val app = BusyThread()
        val client = connected {
            handlerDispatcher = app
            maxPendingHandlerCalls = 2
        }
        val room = join(client)
        val seen = room.watch()
        room.onClosed { seen.add("closed ${it.reason}") }
        client.onStateChange { seen.add("state $it") }
        for (seq in 1..5) deliver(changed(seq, seq))
        deliver(json("t" to "\$closed", "room" to "counter/r1", "ri" to "i1", "d" to json("reason" to "kicked")))
        connection.end()
        client.close()
        settle()
        app.runAll()
        val expected = listOf("S0", "E1#1", "closed KICKED", "state RECONNECTING", "state DISCONNECTED")
        assertEquals(expected, seen)
    }

    @Test
    fun `other work of the app's thread gets a turn between many handler calls`() = scripted {
        val app = BusyThread()
        val room = join(connected { handlerDispatcher = app })
        val seen = room.watch()
        for (seq in 1..200) deliver(changed(seq, seq))
        app.runAll()
        assertEquals(201, seen.size)
        assertTrue(app.turns in 6..8, "${app.turns} turns")
    }

    @Test
    fun `an app that stays slower than the room gets snapshots, and what it is given never goes backwards`() {
        val thread = Executors.newSingleThreadExecutor()
        try {
            scripted {
                val room = join(
                    connected {
                        handlerDispatcher = thread.asCoroutineDispatcher()
                        maxPendingHandlerCalls = 5
                    },
                )
                val seen = Collections.synchronizedList(mutableListOf<Pair<Boolean, Int>>())
                room.onSnapshot<JsonElement> { view, _ -> seen.add(true to view.value) }
                room.on<JsonElement>("changed") { data, _ ->
                    seen.add(false to data.value)
                    Thread.sleep(3)
                }
                settle()

                // The room produces events about three times as fast as the app takes them. Every sync is answered with a
                // snapshot of where the room is.
                var answered = 0
                fun answerSyncs(position: Int) {
                    settle()
                    for (sync in sent("sys/sync").drop(answered)) {
                        answered++
                        deliver(snapshot(at = position, value = position))
                        reply(sync, resynced)
                    }
                }
                for (seq in 1..300) {
                    deliver(changed(seq, seq))
                    answerSyncs(seq)
                    Thread.sleep(1)
                }

                // Then the room goes quiet, and the app ends up where the room is.
                val deadline = System.nanoTime() + 10_000_000_000
                while (seen.last().second != 300) {
                    assertTrue(System.nanoTime() < deadline, "The app did not catch up. It saw: $seen")
                    pass(10)
                    answerSyncs(300)
                    Thread.sleep(1)
                }

                // The app missed events, and was told so with a snapshot each time: an event always follows the event or
                // the snapshot right before it.
                val all = seen.toList()
                assertTrue(all.first().first)
                assertTrue(all.drop(1).any { it.first }, "there were snapshots")
                assertTrue(all.count { !it.first } in 1..299, "some events were skipped")
                for ((before, after) in all.zipWithNext()) {
                    val (isSnapshot, position) = after
                    val fits = if (isSnapshot) position >= before.second else position == before.second + 1
                    assertTrue(fits, "$after came after $before in $all")
                }
            }
        } finally {
            thread.shutdown()
        }
    }
}
