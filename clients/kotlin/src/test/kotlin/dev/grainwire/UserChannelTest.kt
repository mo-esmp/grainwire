package dev.grainwire

import dev.grainwire.support.Outcome
import dev.grainwire.support.Published
import dev.grainwire.support.ScriptedConnection
import dev.grainwire.support.ScriptedGateway
import dev.grainwire.support.joinedReply
import dev.grainwire.support.json
import dev.grainwire.support.scripted
import dev.grainwire.support.unavailable
import kotlinx.coroutines.CancellationException
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertSame
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import kotlin.time.Duration.Companion.seconds

/** The user channel, against a gateway the test scripts. */
class UserChannelTest {
    private val offer = ScriptedConnection.PLAYER + ("gw-user-channel" to "1")

    private fun channelSnapshot(
        ri: String = "i1",
        se: String = "e1",
        h: Int = 0,
        after: Int? = null,
        missed: List<Pair<Int, String>>? = null,
        gap: Boolean = false,
    ) = json(
        "t" to "\$snapshot",
        "room" to CHANNEL,
        "ri" to ri,
        "se" to se,
        "at" to 0,
        "h" to h,
        "d" to JsonNull,
        "members" to emptyList<Any>(),
        "you" to json("player" to "alice", "status" to "online"),
        "after" to after,
        "missed" to missed?.map { (h, game) -> json("t" to "invite", "h" to h, "d" to json("game" to game)) },
        "gap" to true.takeIf { gap },
    )

    private fun invite(seq: Int, game: String, h: Int? = null, ri: String = "i1", se: String = "e1") = json(
        "t" to "invite",
        "room" to CHANNEL,
        "ri" to ri,
        "se" to se,
        "seq" to seq,
        "h" to h,
        "d" to json("game" to game),
    )

    /**
     * Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a snapshot
     * that tells of a gap.
     */
    private fun UserChannel.watch(seen: MutableList<String> = mutableListOf()): MutableList<String> {
        onSnapshot { info -> seen.add(if (info.historyGap) "S!" else "S") }
        on<Map<String, String>>("invite") { data, meta ->
            seen.add(data.getValue("game") + if (meta.replayed) "r" else "#${meta.seq}")
        }
        return seen
    }

    /** Waits for join number [count] of the channel and answers it with a snapshot and a reply. */
    private fun ScriptedGateway.answerJoin(count: Int, first: JsonObject = channelSnapshot()): Published {
        val join = untilSent("me/sys/join", count)
        deliver(first)
        reply(join, joinedReply, room = CHANNEL)
        return join
    }

    /** A client whose gateway offers the channel, with its first join answered. */
    private fun ScriptedGateway.offered(): GrainWireClient {
        val connecting = connecting()
        connection.accept(offer)
        answerJoin(1)
        return connecting.value
    }

    @Test
    fun `the channel is not there when the gateway offers none`() = scripted {
        var given: UserChannel? = null
        val client = connected { onUserChannel { given = this } }
        assertNotNull(given)
        assertNull(client.user)
        pass(500)
        assertEquals(0, published.size)
    }

    @Test
    fun `C38 a page of the channel's history fails at once when the gateway offers no channel`() = scripted {
        var given: UserChannel? = null
        connected { onUserChannel { given = this } }
        val pages = List(2) { start { given!!.history(limit = 1, before = 5L.takeIf { _ -> it == 1 }) } }
        for (page in pages) page.failedWith<NotConnectedException>()
        assertEquals(0, published.size)
    }

    @Test
    fun `C38 a page fails at once too when a later gateway offers no channel, and works again with one that does`() =
        scripted {
            val user = offered().user!!
            reconnected()
            start { user.history() }.failedWith<NotConnectedException>()
            assertEquals(0, sent("sys/history").size)
            reconnected(offer)
            answerJoin(2)
            val page = start { user.history() }
            reply(untilSent("sys/history", 1), json("status" to "ok", "code" to "history", "ri" to "i1"), room = CHANNEL)
            assertEquals(emptyList<HistoryEvent>(), page.value.events)
        }

    @Test
    fun `the channel is joined as part of connecting, and early handlers get what was kept`() = scripted {
        val seen = mutableListOf<String>()
        var given: UserChannel? = null
        val connecting = connecting {
            onUserChannel {
                given = this
                watch(seen)
            }
        }
        connection.accept(offer)

        // A new client names the start of the channel's history: every notice it still keeps.
        val join = untilSent("me/sys/join", 1)
        assertEquals(json("cmd" to join.cmd, "create" to false, "h" to 0), join.body)
        pass(1000)
        assertTrue(connecting.isPending)

        // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
        deliver(channelSnapshot(h = 2, after = 0, missed = listOf(1 to "g1", 2 to "g2")))
        reply(join, joinedReply, room = CHANNEL)
        assertSame(given, connecting.value.user)
        deliver(invite(1, "g3", h = 3))
        assertEquals(listOf("g1r", "g2r", "S", "g3#1"), seen)
        assertEquals(1, sent("me/sys/join").size)
    }

    @Test
    fun `a channel whose join is refused does not hold up connecting, and tries again`() = scripted {
        val connecting = connecting()
        connection.accept(offer)
        reply(untilSent("me/sys/join", 1), unavailable, room = CHANNEL)
        assertEquals(ClientState.CONNECTED, connecting.value.state)
        answerJoin(2)
    }

    @Test
    fun `connecting fails when the channel's join gets no answer in time`() = scripted {
        val connecting = connecting { connectTimeout = 2.seconds }
        connection.accept(offer)
        untilSent("me/sys/join", 1)
        pass(2000)
        connecting.failedWith<ConnectException>()
        assertTrue(connection.closedByClient)
    }

    @Test
    fun `connecting fails when the connection ends before the channel's join is answered`() = scripted {
        val connecting = connecting()
        connection.accept(offer)
        connection.end(0x8b)
        assertEquals(0x8b, connecting.failedWith<ConnectException>().reasonCode)
    }

    @Test
    fun `the channel is joined again with its place after a reconnect`() = scripted {
        val seen = offered().user!!.watch()
        deliver(invite(1, "g1", h = 1))
        reconnected(offer)
        assertEquals(listOf("S", "g1#1"), seen)
        val rejoin = answerJoin(2, channelSnapshot(h = 1))
        assertEquals(json("cmd" to rejoin.cmd, "create" to false, "ri" to "i1", "h" to 1), rejoin.body)
    }

    @Test
    fun `a channel that has seen no kept notice names the start of its history after a reconnect`() = scripted {
        offered()
        reconnected(offer)
        val rejoin = answerJoin(2)
        assertEquals(json("cmd" to rejoin.cmd, "create" to false, "ri" to "i1", "h" to 0), rejoin.body)
    }

    @Test
    fun `a channel that is taken away is joined again from the start, and keeps its handlers`() = scripted {
        val seen = offered().user!!.watch()
        deliver(invite(1, "g1", h = 1))
        // The channel is lost (with its silo, say). Its place was in the channel that is gone.
        deliver(json("t" to "\$closed", "room" to CHANNEL, "ri" to "i1", "d" to json("reason" to "removed")))
        val rejoin = answerJoin(2, channelSnapshot(ri = "i2", se = "e2", h = 1, after = 0, missed = listOf(1 to "g2")))
        assertEquals(json("cmd" to rejoin.cmd, "create" to false, "h" to 0), rejoin.body)
        deliver(invite(1, "g3", ri = "i2", se = "e2", h = 2))
        assertEquals(listOf("S", "g1#1", "g2r", "S", "g3#1"), seen)
    }

    @Test
    fun `the channel pages its history from where its first snapshot starts, however early the app asks`() = scripted {
        // The join's reply comes first; the snapshot is late.
        val connecting = connecting()
        connection.accept(offer)
        reply(untilSent("me/sys/join", 1), joinedReply, room = CHANNEL)
        val user = connecting.value.user!!
        val pages: List<Outcome<HistoryPage>> = List(2) { start { user.history(limit = 1) } }
        pass(200)
        assertEquals(0, sent("sys/history").size)

        // Three invites are kept; the catch-up carries the newest alone.
        deliver(channelSnapshot(h = 3, after = 0, missed = listOf(3 to "g3"), gap = true))
        for ((index, page) in pages.withIndex()) {
            val request = untilSent("sys/history", index + 1)
            assertEquals(json("cmd" to request.cmd, "ri" to "i1", "before" to 3 - index, "limit" to 1), request.body)
            val events = listOf(json("t" to "invite", "h" to 2 - index))
            val next = if (index == 0) 2 else null
            reply(
                request,
                json("status" to "ok", "code" to "history", "ri" to "i1", "events" to events, "next" to next),
                room = CHANNEL,
            )
            assertEquals(2L - index, page.value.events.single().position)
        }
    }

    @Test
    fun `a page that is given up while it waits for the first snapshot leaves nothing behind`() = scripted {
        val connecting = connecting()
        connection.accept(offer)
        reply(untilSent("me/sys/join", 1), joinedReply, room = CHANNEL)
        val user = connecting.value.user!!
        val givenUp = start { user.history() }
        val waiting = start { user.history() }
        givenUp.cancel()
        settle()
        assertTrue(givenUp.error is CancellationException)
        assertEquals(1, user.room.waitingCalls)

        deliver(channelSnapshot())
        val page = untilSent("sys/history", 1)
        reply(page, json("status" to "ok", "code" to "history", "ri" to "i1"), room = CHANNEL)
        assertEquals(0, waiting.value.events.size)
        assertEquals(1, sent("sys/history").size)
    }

    @Test
    fun `C40 a join of the channel that was under way is not sent to a gateway that offers no channel`() = scripted {
        val client = offered()
        val seen = client.user!!.watch()
        deliver(invite(1, "g1", h = 1))
        // The connection ends while the channel is being joined again.
        reconnected(offer)
        assertEquals(2, sent("me/sys/join").size)
        reconnected()
        pass(20_000)
        assertNull(client.user)
        assertEquals(2, sent("me/sys/join").size)

        // The next gateway offers it: the channel catches up from its place.
        reconnected(offer)
        val rejoin = answerJoin(3, channelSnapshot(se = "e2", h = 2, after = 1, missed = listOf(2 to "g2")))
        assertEquals(json("cmd" to rejoin.cmd, "create" to false, "ri" to "i1", "h" to 1), rejoin.body)
        assertEquals(listOf("S", "g1#1", "g2r", "S"), seen)
    }

    @Test
    fun `the channel follows the offer of the current connection, and keeps its handlers while it is not there`() =
        scripted {
            val client = offered()
            val user = client.user!!
            val seen = user.watch()
            deliver(invite(1, "g1", h = 1))
            reconnected()
            assertNull(client.user)
            pass(5000)
            assertEquals(1, sent("me/sys/join").size)

            // The next gateway offers it: the same channel is back, joined with its place, and its handlers get what follows.
            reconnected(offer)
            assertSame(user, client.user)
            val rejoin = answerJoin(2, channelSnapshot(se = "e2", h = 2, after = 1, missed = listOf(2 to "g2")))
            assertEquals(json("cmd" to rejoin.cmd, "create" to false, "ri" to "i1", "h" to 1), rejoin.body)
            assertEquals(listOf("S", "g1#1", "g2r", "S"), seen)
        }

    private companion object {
        const val CHANNEL = "\$user/me"
    }
}
