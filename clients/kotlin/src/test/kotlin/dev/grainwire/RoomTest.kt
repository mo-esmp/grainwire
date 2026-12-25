package dev.grainwire

import dev.grainwire.support.Outcome
import dev.grainwire.support.ROOM
import dev.grainwire.support.changed
import dev.grainwire.support.json
import dev.grainwire.support.joinedReply
import dev.grainwire.support.ok
import dev.grainwire.support.resynced
import dev.grainwire.support.scripted
import dev.grainwire.support.sized
import dev.grainwire.support.snapshot
import dev.grainwire.support.unavailable
import dev.grainwire.support.value
import dev.grainwire.support.watch
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertSame
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.CsvSource
import java.util.Collections
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import kotlin.time.Duration.Companion.seconds

/**
 * A room against a gateway the test scripts, in time the test controls. What needs a real server is in [LiveTest].
 */
class RoomTest {
    // ---------------------------------------------------------------- a room whose server restarted

    @Test
    fun `a late snapshot of an epoch the room has left is not shown to the app`() = scripted {
        val room = join(connected())
        val seen = room.watch()
        deliver(changed(1, 1))
        // The room restarted on the server, and the client follows the new epoch.
        deliver(snapshot(at = 0, value = 10, se = "e2"))
        deliver(changed(1, 11, se = "e2"))
        // What was still on its way from the old epoch: its snapshot, and an event the app already has.
        deliver(snapshot())
        deliver(changed(1, 1))
        deliver(changed(2, 12, se = "e2"))
        assertEquals(listOf("S0", "E1#1", "S10", "E11#1", "E12#2"), seen)
        assertEquals(value(10), room.view)
    }

    @Test
    fun `a room returns from a late snapshot of an older epoch when the server answers its sync`() = scripted {
        // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
        val room = join(connected(), snapshot(at = 4, value = 4, se = "e2"))
        val seen = room.watch()
        deliver(snapshot(at = 7, value = 70))

        // The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which snapshot
        // that was. The room follows e2 again.
        val syncing = start { room.sync() }
        val sync = untilSent("sys/sync", 1)
        deliver(snapshot(at = 5, value = 5, se = "e2"))
        reply(sync, json("status" to "ok", "code" to "resynced", "ri" to "i1", "se" to "e2", "at" to 5))
        syncing.value
        deliver(changed(6, 6, se = "e2"))
        assertEquals(listOf("S4", "S70", "S5", "E6#6"), seen)
    }

    @Test
    fun `C32 a room stays on its epoch when a sync's own snapshot is lost and a late one of an older epoch comes`() =
        scripted {
            val room = join(connected())
            val seen = room.watch()
            deliver(changed(1, 1))
            deliver(snapshot(at = 0, value = 10, se = "e2"))
            deliver(changed(1, 11, se = "e2"))

            // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the
            // reply is a snapshot of e1 that was still on its way.
            val syncing = start { room.sync() }
            val sync = untilSent("sys/sync", 1)
            deliver(snapshot())
            reply(sync, json("status" to "ok", "code" to "resynced", "ri" to "i1", "se" to "e2", "at" to 3))
            syncing.value
            // The room is still on e2: nothing of e1 is shown a second time.
            deliver(changed(1, 1))
            assertEquals(listOf("S0", "E1#1", "S10", "E11#1"), seen)
            assertEquals(value(10), room.view)
        }

    @Test
    fun `a sync that one caller gives up goes on for the others`() = scripted {
        val room = join(connected())
        val givenUp = start { room.sync() }
        val waiting = start { room.sync() }
        givenUp.cancel()
        settle()
        assertTrue(givenUp.error is CancellationException)
        assertEquals(1, room.waitingCalls)

        reply(untilSent("sys/sync", 1), json("status" to "ok", "code" to "in-sync"))
        waiting.value
        assertEquals(1, sent("sys/sync").size)
    }

    @Test
    fun `C39 a sync of an earlier connection is not sent on the next one, and does not end the sync made there`() = scripted {
        val room = join(connected())
        val first = start { room.sync() }
        untilSent("sys/sync", 1)
        reconnected()
        first.value
        deliver(snapshot(se = "e2"))
        reply(untilSent("sys/join", 2), json("status" to "ok", "code" to "joined"))

        val second = start { room.sync() }
        val sync = untilSent("sys/sync", 2)
        // Past the first one's time, and not past the second one's.
        pass(4500)
        assertTrue(second.isPending)
        assertTrue(sent("sys/sync").drop(1).all { it.cmd == sync.cmd })
        reply(sync, json("status" to "ok", "code" to "in-sync"))
        second.value
    }

    @Test
    fun `a snapshot is asked for once a missing event has had its time`() = scripted {
        val room = join(connected())
        val seen = room.watch()
        deliver(changed(2, 2))
        pass(200)
        assertEquals(0, sent("sys/sync").size)
        pass(200)
        assertEquals(JsonPrimitive(0), sent("sys/sync").single().body["seq"])

        // The event comes after all.
        deliver(changed(1, 1))
        assertEquals(listOf("S0", "E1#1", "E2#2"), seen)
    }

    // ---------------------------------------------------------------- a room the server put the player out of

    @ParameterizedTest
    @CsvSource("KICKED, bye, not-member", "CLOSED, done, room-not-found")
    fun `a room keeps the reason it was given when the reply to a request comes behind the notice`(
        reason: ClosedReason,
        message: String,
        code: String,
    ) = scripted {
        val room = join(connected())
        val closed = mutableListOf<ClosedInfo>()
        room.onClosed(closed::add)
        val adding = start { room.request("add", json("amount" to 1)) }
        val command = untilSent("cmd/add", 1)

        // The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
        val info = json("reason" to reason.name.lowercase(), "message" to message)
        deliver(json("t" to "\$closed", "room" to ROOM, "ri" to "i1", "d" to info))
        reply(command, json("status" to "error", "code" to code))

        assertEquals(code, adding.failedWith<RoomException>().code)
        assertEquals(reason to message, closed.single().run { this.reason to this.message })
        assertTrue(room.isClosed)
        assertEquals(reason, start { room.send("add") }.failedWith<RoomClosedException>().reason)
    }

    // ---------------------------------------------------------------- joining

    @Test
    fun `handlers given to join get what arrives before the caller goes on`() = scripted {
        val client = connected()
        val seen = mutableListOf<String>()
        val joining = start { client.join("counter", "r1") { watch(seen) } }
        deliver(snapshot())
        deliver(changed(1, 1))
        reply(untilSent("sys/join", 1), joinedReply)
        deliver(changed(2, 2))
        assertEquals(listOf("S0", "E1#1", "E2#2"), seen)
        assertEquals(value(0), joining.value.view)
    }

    @Test
    fun `two callers at once share a join and get the same room, and so does a later one`() = scripted {
        val client = connected()
        val seen = mutableListOf<String>()
        val first = start { client.join("counter", "r1") }
        val second = start { client.join("counter", "r1") { watch(seen) } }
        deliver(snapshot())
        reply(untilSent("sys/join", 1), joinedReply)
        assertSame(first.value, second.value)
        assertSame(first.value, got { client.join("counter", "r1") { watch(seen) } })
        assertEquals(1, sent("sys/join").size)
        assertEquals(listOf("S0", "S0"), seen)
    }

    @Test
    fun `callers that ask for a room with different arguments get the join of the first, with all of its handlers`() =
        scripted {
            val client = connected()
            val app = Executors.newSingleThreadExecutor()
            val adding = CountDownLatch(1)
            val added = CountDownLatch(1)
            val seen = Collections.synchronizedList(mutableListOf<String>())
            try {
                // The first caller takes long to add its handlers. Another one asks for the room meanwhile, and is quicker.
                val first = start {
                    withContext(app.asCoroutineDispatcher()) {
                        client.join("counter", "r1", create = true, options = value(1), data = value(2)) {
                            adding.countDown()
                            check(added.await(10, TimeUnit.SECONDS))
                            watch(seen)
                        }
                    }
                }
                settleUntil("the first caller adds its handlers") { adding.count == 0L }
                val second = start { client.join("counter", "r1", create = false, options = value(3), data = value(4)) }
                pass(100)
                assertEquals(0, sent("sys/join").size)

                // What goes out is what the first caller asked for, and nothing of the second.
                added.countDown()
                settleUntil("the join is sent") { sent("sys/join").isNotEmpty() }
                val join = sent("sys/join").single()
                val asked = json("cmd" to join.cmd, "create" to true, "options" to value(1), "data" to value(2))
                assertEquals(asked, join.body)
                deliver(snapshot())
                reply(join, joinedReply)
                assertEquals(listOf("S0"), seen)
                settleUntil("the first caller has its room") { !first.isPending }
                assertSame(first.value, second.value)
            } finally {
                added.countDown()
                app.shutdown()
            }
        }

    @Test
    fun `a join goes on for the others when the caller it is made for fails to add its handlers`() = scripted {
        val client = connected()
        var second: Outcome<Room>? = null
        val first = start {
            client.join("counter", "r1", create = true) {
                second = start { client.join("counter", "r1") }
                error("no handlers")
            }
        }
        first.failedWith<IllegalStateException>()
        val join = sent("sys/join").single()
        assertEquals(json("cmd" to join.cmd, "create" to true), join.body)
        deliver(snapshot())
        reply(join, joinedReply)
        assertEquals(value(0), second!!.value.view)
    }

    @Test
    fun `C31 a join is followed by a leave when the server accepted it and only the reply was lost`() = scripted {
        val client = connected { requestTimeout = 1.seconds }
        val joining = start { client.join("counter", "r1") }
        untilSent("sys/join", 1)
        // The snapshot shows that the server has this connection in the room. The reply never comes.
        deliver(snapshot())
        pass(1100)
        joining.failedWith<OutcomeUnknownException>()
        assertEquals(1, sent("sys/leave").size)
    }

    @Test
    fun `C36 a leave is not sent again once the app has joined the room anew`() = scripted {
        val client = connected()
        val room = join(client)

        // The server let the player go, but its reply is lost. The app joins again at once.
        val leaving = start { room.leave() }
        assertEquals(1, sent("sys/leave").size)
        val again = join(client)
        leaving.value
        val seen = again.watch()

        // A second copy of the leave would take the new membership with it. None is sent, and the room goes on.
        pass(6000)
        deliver(changed(1, 1))
        assertEquals(1, sent("sys/leave").size)
        assertEquals(listOf("S0", "E1#1"), seen)
    }

    @Test
    fun `C31 a join is followed by a leave when no snapshot follows the reply`() = scripted {
        val client = connected { requestTimeout = 1.seconds }
        val joining = start { client.join("counter", "r1") }
        val join = untilSent("sys/join", 1)
        reply(join, joinedReply)
        pass(1100)
        assertEquals(join.cmd, joining.failedWith<OutcomeUnknownException>().commandId)
        assertEquals(1, sent("sys/leave").size)
    }

    @Test
    fun `the leave after a failed join is sent again while no reply to it arrives`() = scripted {
        val client = connected { requestTimeout = 1.seconds }
        val joining = start { client.join("counter", "r1") }
        pass(1100)
        joining.failedWith<OutcomeUnknownException>()
        assertEquals(untilSent("sys/leave", 1).cmd, untilSent("sys/leave", 2).cmd)
    }

    @Test
    fun `the leave after a failed join is not sent again once the app has joined the room anew`() = scripted {
        val client = connected { requestTimeout = 1.seconds }
        val failed = start { client.join("counter", "r1") }
        pass(1100)
        failed.failedWith<OutcomeUnknownException>()
        assertEquals(1, sent("sys/leave").size)

        // The server did the cleanup, but its reply is lost too. The app joins again at once, and this time it works.
        val seen = join(client).watch()

        // A second copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
        pass(6000)
        deliver(changed(1, 1))
        assertEquals(1, sent("sys/leave").size)
        assertEquals(listOf("S0", "E1#1"), seen)
    }

    @Test
    fun `a join the server refused leaves nothing to clean up`() = scripted {
        val client = connected()
        val joining = start { client.join("counter", "r1") }
        reply(untilSent("sys/join", 1), json("status" to "rejected", "code" to "room-full"))
        pass(1000)
        assertEquals("room-full", joining.failedWith<RejectedException>().code)
        assertEquals(0, sent("sys/leave").size)
    }

    @Test
    fun `a join whose caller is cancelled is given up, unless somebody else waits for it too`() = scripted {
        val client = connected()
        val first = start { client.join("counter", "r1") }
        val second = start { client.join("counter", "r1") }
        val join = untilSent("sys/join", 1)
        first.cancel()
        settle()
        assertTrue(first.error is CancellationException)
        assertEquals(0, sent("sys/leave").size)
        deliver(snapshot())
        reply(join, joinedReply)
        assertEquals(value(0), second.value.view)

        val alone = start { client.join("counter", "r2") }
        untilSent("sys/join", 2)
        alone.cancel()
        settle()
        assertEquals("rooms/counter/r2/sys/leave", sent("sys/leave").single().topic)
    }

    @Test
    fun `a name the server does not take is refused before anything is sent`() = scripted {
        val client = connected()
        val names = listOf("" to "r1", "counter" to "a/b", "counter" to "a\n", "counter" to "x".repeat(129), "\$user" to "me")
        for ((type, id) in names) start { client.join(type, id) }.failedWith<IllegalArgumentException>()
        assertEquals(0, published.size)
        val room = join(client)
        start { room.request("a b") }.failedWith<IllegalArgumentException>()
        start { room.send("") }.failedWith<IllegalArgumentException>()
        assertEquals(1, published.size)
    }

    // ---------------------------------------------------------------- a command answered with not-joined

    @Test
    fun `a command waits while the join it needs cannot be done yet, and goes out again once the room is back`() =
        scripted {
            val room = join(connected())
            val adding = start { room.request("add", json("amount" to 5)) }
            val first = untilSent("cmd/add", 1)
            reply(first, notJoined)
            // The join the command needs fails for a passing reason, twice.
            reply(untilSent("sys/join", 2), unavailable)
            assertEquals(1, sent("cmd/add").size)
            reply(untilSent("sys/join", 3), unavailable)

            // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
            val last = untilSent("sys/join", 4)
            assertEquals(1, sent("cmd/add").size)
            assertTrue(adding.isPending)
            val joins = sent("sys/join").map { it.at }
            assertTrue(joins[2] - joins[1] in 500..600)
            assertTrue(joins[3] - joins[2] in 1000..1100)

            // Back in the room: the command goes out again at once, and not when its retry comes round, under its own id.
            deliver(snapshot())
            reply(last, joinedReply)
            assertEquals(listOf(first.cmd, first.cmd), sent("cmd/add").map { it.cmd })
            reply(sent("cmd/add")[1], ok(5))
            assertEquals(JsonPrimitive(5), adding.value)
            assertEquals(4, sent("sys/join").size)
        }

    @Test
    fun `no join is started before the one that is already waiting for its next try`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        reply(untilSent("cmd/add", 1), notJoined)
        reply(untilSent("sys/join", 2), unavailable)

        // A second command, made while the room waits to join again, waits for that join.
        val subtracting = start { room.request("subtract", json("amount" to 1)) }
        assertEquals(2, sent("sys/join").size)

        // Both commands go out once the room is back, each once.
        val rejoin = untilSent("sys/join", 3)
        deliver(snapshot())
        reply(rejoin, joinedReply)
        assertEquals(2, sent("cmd/add").size)
        reply(sent("cmd/add")[1], ok(5))
        reply(sent("cmd/subtract").single(), ok(4))
        assertEquals(JsonPrimitive(5) to JsonPrimitive(4), adding.value to subtracting.value)
        assertEquals(3, sent("sys/join").size)
    }

    @Test
    fun `a command is not sent again by its retry while the room is still waiting to join`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        val first = untilSent("cmd/add", 1)
        reply(first, notJoined)

        // The join keeps failing for longer than the retry interval (3 s): 0.5 s, 1 s, 2 s, then 4 s.
        for (attempt in 2..5) reply(untilSent("sys/join", attempt), unavailable)
        val last = untilSent("sys/join", 6)
        assertTrue(last.at - first.at > 3000)
        assertEquals(1, sent("cmd/add").size)
        deliver(snapshot())
        reply(last, joinedReply)
        assertEquals(2, sent("cmd/add").size)
        reply(sent("cmd/add")[1], ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    // ---------------------------------------------------------------- a rejoin

    @Test
    fun `a rejoin that the room cannot read ends the room as removed and is not tried again`() = scripted {
        val room = join(connected())
        val closed = mutableListOf<ClosedInfo>()
        room.onClosed(closed::add)
        reconnected()
        val reason = "The payload could not be read."
        reply(untilSent("sys/join", 2), json("status" to "rejected", "code" to "bad-payload", "reason" to reason))
        assertEquals(ClosedReason.REMOVED, room.closedReason)
        assertEquals(reason, closed.single().message)
        pass(60_000)
        assertEquals(2, sent("sys/join").size)
    }

    @Test
    fun `a rejoin of a room that is gone ends it as lost`() = scripted {
        val room = join(connected())
        reconnected()
        reply(untilSent("sys/join", 2), json("status" to "error", "code" to "room-not-found"))
        pass(30_000)
        assertEquals(ClosedReason.LOST, room.closedReason)
        assertEquals(2, sent("sys/join").size)
    }

    @Test
    fun `a rejoin is tried less and less often while the room cannot be reached`() = scripted {
        val room = join(connected())
        reconnected()
        for (attempt in 2..9) reply(untilSent("sys/join", attempt), unavailable)
        assertFalse(room.isClosed)
        val joins = sent("sys/join").drop(1).map { it.at }
        assertEquals(listOf(500L, 1000L, 2000L, 4000L, 8000L, 15000L, 15000L), joins.zipWithNext { a, b -> b - a })
    }

    // ---------------------------------------------------------------- messages

    @Test
    fun `a message that cannot be read is dropped, and the next one is not`() = scripted {
        val room = join(connected())
        val seen = room.watch()
        val messages = listOf(
            "",
            "{",
            "null",
            "[]",
            """{"t":"changed"}""",
            """{"t":"changed","room":"$ROOM"}""",
            """{"t":1,"room":"$ROOM"}""",
            """{"t":"${'$'}snapshot","room":"$ROOM","ri":"i1","se":"e1","at":3}""",
            """{"t":"${'$'}presence","room":"$ROOM","ri":"i1","se":"e1","seq":1,"d":null}""",
            """{"t":"changed","room":"counter/other","ri":"i1","se":"e1","seq":1}""",
            """{"t":"changed","room":"$ROOM","ri":"i1","se":"e1","seq":99999999999999999999}""",
            "[".repeat(100_000),
        )
        for (message in messages) connection.deliver(message.encodeToByteArray())

        // The presence event names no player: it is not shown, and the stream goes on behind it.
        connection.deliver(byteArrayOf(0xff.toByte(), 0xfe.toByte()))
        deliver(changed(2, 2))
        assertEquals(listOf("S0", "E2#2"), seen)
    }

    @Test
    fun `a request whose data has no form in JSON fails, and sends nothing`() = scripted {
        val room = join(connected())
        val before = published.size
        start { room.request<Double, Unit>("add", Double.NaN) }.failedWith<SerializationException>()
        start { room.send("add", Double.NaN) }.failedWith<SerializationException>()
        assertEquals(before, published.size)
    }

    @Test
    fun `a request is not sent when 1,000 are waiting already`() = scripted {
        val room = join(connected())
        val waiting = List(1000) { start { room.request("add") } }
        start { room.request("add") }.failedWith<NotSentException>()
        reply(sent("cmd/add").first(), json("status" to "ok"))
        assertEquals(JsonNull, waiting.first().value)
        start { room.request("last") }
        untilSent("cmd/last", 1)
    }

    @Test
    fun `a command is not sent when 1,000 messages wait for the network already`() = scripted {
        val room = join(connected())
        val waiting = start { room.request("add") }
        connection.end()
        pass(500)
        unacknowledged = 1000
        connection.accept()

        // The client's own messages have places of their own: the room is joined again.
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        start { room.send("add") }.failedWith<NotSentException>()
        start { room.request("add") }.failedWith<NotSentException>()

        // One that may have arrived already keeps waiting, and goes out when there is room again.
        assertTrue(waiting.isPending)
        assertEquals(1, sent("cmd/add").size)
        unacknowledged = 0
        assertEquals(sent("cmd/add").first().cmd, untilSent("cmd/add", 2).cmd)
    }

    @Test
    fun `a room is joined again later when the network has no place for the join either`() = scripted {
        val room = join(connected())
        connection.end()
        pass(500)
        unacknowledged = 2000
        connection.accept()
        pass(400)
        assertEquals(1, sent("sys/join").size)
        unacknowledged = 0
        untilSent("sys/join", 2)
        assertFalse(room.isClosed)
    }

    @Test
    fun `events that wait for a missing one are limited by their size too`() = scripted {
        val seen = join(connected { maxIncomingMessageBytes = 4_096 }).watch()

        // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
        for (seq in 2..18) deliverSized(changed(seq, seq), 4_000)
        deliver(changed(1, 1))
        val sync = untilSent("sys/sync", 1)
        assertEquals(JsonPrimitive(1), sync.body["seq"])
        deliver(snapshot(at = 2, value = 2))
        reply(sync, resynced)
        assertEquals(listOf("S0", "E1#1", "S2") + (3..18).map { "E$it#$it" }, seen)
    }

    @Test
    fun `C43 no more members are kept than a snapshot could list`() = scripted {
        val room = join(connected { maxIncomingMessageBytes = 4_096 })
        var told = 0
        room.onPresence { told++ }
        var seq = 0
        fun player(number: Int) = "p" + number.toString().padStart(2, '0') + "x".repeat(97)
        fun present(number: Int, status: String = "online") = deliver(
            json(
                "t" to "\$presence",
                "room" to ROOM,
                "ri" to "i1",
                "se" to "e1",
                "seq" to ++seq,
                "d" to json("player" to player(number), "status" to status, "role" to "abcdefgh"),
            ),
        )
        fun names() = room.members.map { it.player.take(3) }

        // Each takes 128 bytes at least, so 32 of them fill a message.
        for (number in 0 until 40) present(number)
        assertEquals(40, told)
        assertEquals((0 until 32).map { player(it).take(3) }, names())

        // One that is there changes, one leaves, and another one takes the place.
        present(5, "reconnecting")
        present(0, "left")
        present(50)
        present(51)
        assertEquals(44, told)
        assertEquals(32, room.members.size)
        assertEquals(listOf("p05", "p50"), names().takeLast(2))

        // A snapshot counts anew.
        seq = 50
        val member = json("player" to player(1), "role" to "abcdefgh", "status" to "online")
        deliver(JsonObject(snapshot(at = 50) + json("members" to listOf(member))))
        for (number in 2 until 40) present(number)
        assertEquals((1..32).map { player(it).take(3) }, names())
    }

    @Test
    fun `messages that have arrived are limited by their size while the client has no time for them`() = scripted {
        connected { maxIncomingMessageBytes = 4_096 }
        val arrived = AtomicInteger()
        val network = thread {
            for (seq in 1..30) {
                val message = sized(changed(seq, seq), 4_000).toString().encodeToByteArray()
                connection.request.onMessage(connection, message)
                arrived.incrementAndGet()
            }
        }

        // The client's own thread does nothing until the test says so.
        val deadline = System.nanoTime() + 10_000_000_000
        while (network.state != Thread.State.WAITING && System.nanoTime() < deadline) Thread.sleep(1)
        assertEquals(16, arrived.get())
        settleUntil("every message") { arrived.get() == 30 }
        network.join(10_000)
    }

    @Test
    fun `a request whose caller is cancelled is not sent again, and its late reply changes nothing`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        val first = untilSent("cmd/add", 1)
        adding.cancel()
        pass(10_000)
        assertEquals(1, sent("cmd/add").size)
        reply(first, json("status" to "error", "code" to "not-member"))
        assertFalse(room.isClosed)
    }

    // ---------------------------------------------------------------- types

    @Serializable
    private data class Add(val amount: Int)

    @Serializable
    private data class Counter(val value: Int, val note: String = "none")

    @Test
    fun `views, events, requests and results are converted to the app's own types`() = scripted {
        val room = join(connected())
        val seen = mutableListOf<Any>()
        room.onSnapshot<Counter> { view, _ -> seen.add(view) }
        room.on<Counter>("changed") { data, _ -> seen.add(data) }
        room.on<Unit>("changed") { data, _ -> seen.add(data) }
        deliver(changed(1, 1))
        assertEquals(listOf(Counter(0), Counter(1), Unit), seen)
        assertEquals(Counter(0), room.view<Counter>())

        val adding = start { room.request<Add, Int>("add", Add(5)) }
        assertEquals(json("amount" to 5), untilSent("cmd/add", 1).body["d"])
        reply(sent("cmd/add")[0], ok(6))
        assertEquals(6, adding.value)

        // Whoever asks for nothing gets nothing, whatever the handler on the server returns.
        val inferred = start { room.request<Unit>("add") }
        reply(untilSent("cmd/add", 2), ok(7))
        assertEquals(Unit, inferred.value)
        val nothing = start { room.request<Int?>("add") }
        reply(untilSent("cmd/add", 3), json("status" to "ok"))
        assertNull(nothing.value)

        // A field the app's class does not have does no harm.
        deliver(json("t" to "changed", "room" to ROOM, "ri" to "i1", "se" to "e1", "seq" to 2, "d" to json("value" to 2, "new" to true)))
        assertEquals(Counter(2), seen[3])
    }

    // ---------------------------------------------------------------- handlers

    @Test
    fun `a handler that throws stops neither the others nor the client, and the app is told`() = scripted {
        val errors = mutableListOf<Throwable>()
        val room = join(connected { onHandlerError(errors::add) })
        room.on<JsonElement>("changed") { _, _ -> error("app bug") }
        room.on<Add>("changed") { _, _ -> error("not reached: the data has no amount") }
        val seen = room.watch()
        deliver(changed(1, 1))
        deliver(changed(2, 2))
        assertEquals(listOf("S0", "E1#1", "E2#2"), seen)
        assertEquals(4, errors.size)
        assertEquals("app bug", errors[0].message)
        assertTrue(errors[1] is SerializationException)
    }

    /** Runs [body], and returns what reaches the uncaught exception handler of the thread meanwhile. */
    private fun uncaught(body: () -> Unit): List<Throwable> {
        val errors = mutableListOf<Throwable>()
        val thread = Thread.currentThread()
        val before = thread.uncaughtExceptionHandler
        thread.setUncaughtExceptionHandler { _, error -> errors.add(error) }
        try {
            body()
        } finally {
            thread.uncaughtExceptionHandler = before
        }
        return errors
    }

    @Test
    fun `an exception of a handler goes to the thread's uncaught exception handler when the app sets nothing else`() =
        scripted {
            val room = join(connected())
            room.on<JsonElement>("changed") { _, _ -> error("app bug") }
            val seen = room.watch()
            assertEquals(listOf("app bug"), uncaught { deliver(changed(1, 1)) }.map { it.message })
            assertEquals(listOf("S0", "E1#1"), seen)
        }

    @Test
    fun `handlers go on when the app's own handler of errors throws`() = scripted {
        val room = join(connected { onHandlerError { error("a second bug") } })
        room.on<JsonElement>("changed") { _, _ -> error("app bug") }
        val seen = room.watch()
        val errors = uncaught {
            deliver(changed(1, 1))
            deliver(changed(2, 2))
        }
        assertEquals(listOf("a second bug", "a second bug"), errors.map { it.message })
        assertEquals(listOf("S0", "E1#1", "E2#2"), seen)
    }

    @Test
    fun `a handler is not called any more once it is removed, also while handlers are being called`() = scripted {
        val room = join(connected())
        var calls = 0
        lateinit var added: AutoCloseable
        added = room.on<JsonElement>("changed") { _, _ ->
            calls++
            added.close()
        }
        deliver(changed(1, 1))
        deliver(changed(2, 2))
        assertEquals(1, calls)
    }

    @Test
    fun `a handler for every event gets their names, and not the protocol's own events`() = scripted {
        val room = join(connected())
        val seen = mutableListOf<String>()
        val added = room.onAny { name, data, meta -> seen.add("$name ${data.value} ${meta.seq}") }
        deliver(presence(1, "bob", "online"))
        deliver(changed(2, 7))
        added.close()
        deliver(changed(3, 8))
        assertEquals(listOf("changed 7 2"), seen)
    }

    @Test
    fun `presence tells of joins, drops, returns and leaves, and members follow`() = scripted {
        val room = join(connected())
        val seen = mutableListOf<String>()
        room.onPresence { seen.add("$it of ${room.members.size}") }
        for ((index, status) in listOf("online", "reconnecting", "online", "left").withIndex()) {
            deliver(presence(index + 1, "bob", status, role = "black"))
        }
        assertEquals(
            listOf(
                "Member(bob, black, ONLINE) of 1",
                "Member(bob, black, RECONNECTING) of 1",
                "Member(bob, black, ONLINE) of 1",
                "Member(bob, black, LEFT) of 0",
            ),
            seen,
        )
        deliver(presence(5, "alice", "online", role = "white"))
        assertEquals("white", room.you?.role)
    }

    // ---------------------------------------------------------------- leaving

    @Test
    fun `leave tells the server, ends the room for the app, and calls no handler`() = scripted {
        val room = join(connected())
        val closed = mutableListOf<ClosedInfo>()
        room.onClosed(closed::add)
        val seen = room.watch()
        val leaving = start { room.leave() }
        assertEquals(ClosedReason.LEFT, room.closedReason)
        deliver(changed(1, 1))
        reply(untilSent("sys/leave", 1), json("status" to "ok", "code" to "left"))
        leaving.value
        got { room.leave() }
        assertEquals(1, sent("sys/leave").size)
        assertEquals(listOf("S0"), seen)
        assertEquals(0, closed.size)
    }

    private companion object {
        val notJoined = json("status" to "error", "code" to "not-joined")

        fun presence(seq: Int, player: String, status: String, role: String? = null) = json(
            "t" to "\$presence",
            "room" to ROOM,
            "ri" to "i1",
            "se" to "e1",
            "seq" to seq,
            "d" to json("player" to player, "status" to status, "role" to role),
        )
    }
}
