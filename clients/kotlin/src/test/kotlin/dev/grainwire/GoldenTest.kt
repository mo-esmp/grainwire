package dev.grainwire

import dev.grainwire.internal.ApplyEvent
import dev.grainwire.internal.ApplySnapshot
import dev.grainwire.internal.ClosedMessage
import dev.grainwire.internal.EventMessage
import dev.grainwire.internal.InboxMessage
import dev.grainwire.internal.OrderingEngine
import dev.grainwire.internal.OrderingOptions
import dev.grainwire.internal.ReplyMessage
import dev.grainwire.internal.SnapshotMessage
import dev.grainwire.internal.StreamPosition
import dev.grainwire.internal.memberOf
import dev.grainwire.internal.readMessage
import dev.grainwire.support.Published
import dev.grainwire.support.json
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.io.File

/** The same example messages the server's tests are checked against (docs/protocol-golden). */
class GoldenTest {
    private fun text(name: String) = File("../../docs/protocol-golden/$name.json").readText()

    private inline fun <reified T : InboxMessage> golden(name: String) = readMessage(text(name).encodeToByteArray()) as T

    private fun written(name: String) = Json.parseToJsonElement(text(name)).jsonObject

    @Test
    fun `C34 the messages of a stream flow through the ordering engine`() {
        val engine = OrderingEngine(OrderingOptions(), 0)
        val first = golden<SnapshotMessage>("snapshot")
        assertTrue(engine.receiveSnapshot(first, 0).single() is ApplySnapshot)
        assertEquals(Member("alice", "white", PresenceStatus.ONLINE), first.you)
        assertEquals(2, first.members.size)
        for (name in listOf("event", "event-no-data", "presence")) {
            assertTrue(engine.receiveEvent(golden(name), 1).single() is ApplyEvent, name)
        }

        assertEquals(StreamPosition("c1a0", "7f30", 44, null), engine.current)
        val dropped = Member("bob", "black", PresenceStatus.RECONNECTING)
        assertEquals(dropped, memberOf(golden<EventMessage>("presence").data))
    }

    @Test
    fun `C34 the replies carry the fields the client relies on`() {
        golden<ReplyMessage>("reply-ok").run {
            assertEquals(listOf("0b6e", "ok"), listOf(cmd, status))
            assertEquals(json("accepted" to true), data)
        }
        golden<ReplyMessage>("reply-rejected").run {
            assertEquals(listOf("rejected", "rejected", "illegal move"), listOf(status, code, reason))
        }
        golden<ReplyMessage>("reply-error").run { assertEquals(listOf("error", "room-not-found"), listOf(status, code)) }
        golden<ReplyMessage>("reply-resynced").run {
            assertEquals(listOf("ok", "resynced", "c1a0", "7f30", 41L), listOf(status, code, ri, se, at))
        }
        golden<ClosedMessage>("closed").info.run {
            assertEquals(listOf(ClosedReason.KICKED, "bye"), listOf(reason, message))
        }
    }

    @Test
    fun `C34 a kept event's position, a snapshot's catch-up and a page of history are read`() {
        val engine = OrderingEngine(OrderingOptions(), 0)
        val snapshot = golden<SnapshotMessage>("snapshot-missed")
        val action = engine.receiveSnapshot(snapshot, 0).single() as ApplySnapshot
        assertTrue(action.historyGap)
        assertEquals(listOf("said" to 1005L, "cleared" to 1009L), action.replayed.map { it.name to it.h })
        assertEquals(json("text" to "a"), action.replayed.first().data)
        assertEquals(listOf(0L, 1010L, 1004L), snapshot.run { listOf(at, h, after) })
        assertEquals(StreamPosition("c1a0", "9b21", 0, 1010), engine.current)

        golden<EventMessage>("event-kept").run {
            assertEquals(listOf("said", 42L, 1007L), listOf(name, seq, h))
            assertEquals(json("text" to "hi"), data)
        }
        golden<ReplyMessage>("reply-history").run {
            assertEquals(listOf("ok", "c1a0", 998L), listOf(status, ri, next))
            assertEquals(listOf("said" to 998L, "cleared" to 1001L), events.map { it.name to it.h })
        }
    }

    @Test
    fun `C34 a notice of the user channel is read`() = golden<EventMessage>("event-user").run {
        assertEquals(listOf("invite", "\$user/me", 3L, 12L), listOf(name, room, seq, h))
    }

    /** The body the client wrote, with the command id of the example in place of its random one. */
    private fun shown(published: Published) = JsonObject(published.body + json("cmd" to "0b6e"))

    @Test
    fun `C34 the client writes a join, a command, a sync and a request for history as the examples show`() = scripted {
        val client = connected()
        val joining = start {
            client.join("chess", "r1", create = true, json("minutes" to 10), json("role" to "player"))
        }
        val join = untilSent("sys/join", 1)
        assertEquals(written("client-join"), shown(join))
        deliver(JsonObject(snapshot(at = 42, se = "7f30") + json("room" to "chess/r1", "ri" to "c1a0")))
        reply(join, json("status" to "ok", "code" to "created"), room = "chess/r1")
        val room = joining.value

        start { room.request("move", json("from" to "e2", "to" to "e4")) }
        assertEquals(written("client-command"), shown(untilSent("cmd/move", 1)))
        start { room.sync() }
        assertEquals(written("client-sync"), shown(untilSent("sys/sync", 1)))
        start { room.history(before = 1005, limit = 50) }
        assertEquals(written("client-history"), shown(untilSent("sys/history", 1)))

        // It has seen the event at 1004 when it joins again.
        deliver(json("t" to "said", "room" to "chess/r1", "ri" to "c1a0", "se" to "7f30", "seq" to 43, "h" to 1004))
        reconnected()
        assertEquals(written("client-rejoin"), shown(untilSent("sys/join", 2)))
    }
}
