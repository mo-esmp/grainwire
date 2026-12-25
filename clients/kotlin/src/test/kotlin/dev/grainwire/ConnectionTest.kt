package dev.grainwire

import dev.grainwire.support.Outcome
import dev.grainwire.support.ROOM
import dev.grainwire.support.ScriptedGateway
import dev.grainwire.support.changed
import dev.grainwire.support.joinedReply
import dev.grainwire.support.json
import dev.grainwire.support.ok
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import dev.grainwire.support.unavailable
import dev.grainwire.support.value
import dev.grainwire.support.watch
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assertions.fail
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.ValueSource
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.time.Duration.Companion.milliseconds
import kotlin.time.Duration.Companion.seconds
import kotlin.time.TimeSource

/** Connecting, reconnecting, and what happens to requests meanwhile, against a gateway the test scripts. */
class ConnectionTest {
    // ---------------------------------------------------------------- the reconnect back-off

    /** The connection ends, or an attempt fails. Returns how long the client waits before it tries again. */
    private fun ScriptedGateway.waitAfterEnd(reasonCode: Int? = null): Long {
        val attempts = connections.size
        val endedAt = now
        connection.end(reasonCode)
        while (connections.size == attempts) {
            if (now - endedAt > 60_000) fail<Unit>("The client did not try to reconnect within 60 s.")
            pass(25)
        }
        return connection.at - endedAt
    }

    private fun GrainWireOptions.shortDelays() {
        reconnectDelay = 100.milliseconds
        maxReconnectDelay = 2.seconds
    }

    @Test
    fun `C28 the back-off is kept when every connection ends soon after it was made`() = scripted {
        connected { shortDelays() }
        val waits = List(6) { waitAfterEnd().also { connection.accept() } }
        assertEquals(listOf<Long>(100, 200, 400, 800, 1600, 2000), waits)
    }

    @Test
    fun `C28 the back-off starts again once a connection has lasted as long as the longest wait`() = scripted {
        connected { shortDelays() }
        assertEquals(100, waitAfterEnd())
        connection.accept()
        assertEquals(200, waitAfterEnd())
        connection.accept()
        pass(2000)
        assertEquals(100, waitAfterEnd())
    }

    @Test
    fun `the back-off starts again, and a new token is asked for, when the token expired`() = scripted {
        var tokens = 0
        connected {
            shortDelays()
            token { "t${++tokens}" }
        }
        assertEquals(100, waitAfterEnd())
        connection.accept()
        assertEquals(200, waitAfterEnd())
        connection.accept()
        assertEquals(100, waitAfterEnd(0xa0))
        assertEquals("token" to "t4", connection.username to connection.password)
    }

    @Test
    fun `the back-off is kept when the server closed the connection for another reason`() = scripted {
        connected { shortDelays() }
        assertEquals(100, waitAfterEnd(0xa0))
        connection.accept()
        assertEquals(200, waitAfterEnd())
        connection.accept()
        assertEquals(400, waitAfterEnd(0x8b))
    }

    @Test
    fun `the back-off goes on while the server cannot be reached or the token provider fails`() = scripted {
        var tokens = 0
        connected {
            shortDelays()
            token { if (++tokens == 4) error("no token") else "t$tokens" }
        }
        pass(5000)

        // The first wait is short, because the connection had lasted. No attempt after it connects. The attempt after 400 ms
        // had no token, so it opened no connection: 400 and 800 make one wait of 1,200.
        assertEquals(100, waitAfterEnd())
        for (expected in listOf<Long>(200, 1200, 1600, 2000)) {
            val failedAt = now
            connection.refuse(ConnectException("Nobody there."))
            pass(expected)
            assertEquals(expected, connection.at - failedAt)
        }
    }

    @Test
    fun `a connection that ends the moment it is made is an attempt that failed`() = scripted {
        val client = connected()
        val room = join(client)
        endsOnceSubscribed = true
        reconnected()
        assertEquals(ClientState.RECONNECTING, client.state)

        endsOnceSubscribed = false
        pass(1000)
        assertEquals(3, connections.size)
        connection.accept()
        reply(untilSent("sys/join", 2), joinedReply)
        assertEquals(ClientState.CONNECTED, client.state)
        assertFalse(room.isClosed)
    }

    @Test
    fun `an attempt that takes too long is given up`() = scripted {
        val client = connected()
        connection.end()
        pass(500)
        val hanging = connection
        pass(10_000)
        assertTrue(hanging.closedByClient)
        pass(1000)
        connection.accept()
        assertEquals(3, connections.size)
        assertEquals(ClientState.CONNECTED, client.state)
    }

    @Test
    fun `a token that does not come is given up, and another is asked for`() = scripted {
        val tokens = mutableListOf<CompletableDeferred<String>>()
        val client = connected {
            token {
                tokens.add(CompletableDeferred())
                if (tokens.size == 1) "t1" else tokens.last().await()
            }
        }
        connection.end()
        pass(500 + 10_000 + 1000)
        assertEquals(3, tokens.size)
        tokens[1].complete("t2")
        settle()
        assertEquals(1, connections.size)
        tokens[2].complete("t3")
        settle()
        assertEquals("t3", connection.password)
        connection.accept()
        assertEquals(ClientState.CONNECTED, client.state)
    }

    // ---------------------------------------------------------------- a command that waits for its reply across a reconnect

    @Test
    fun `C29 a command goes out again once its room is joined again`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        val first = untilSent("cmd/add", 1)
        reconnected()
        val rejoin = untilSent("sys/join", 2)
        assertEquals(1, sent("cmd/add").size)
        deliver(snapshot())
        reply(rejoin, joinedReply)
        assertEquals(listOf(first.cmd, first.cmd), sent("cmd/add").map { it.cmd })
        reply(sent("cmd/add")[1], ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `C30 a command waits for a room that could not be joined again yet`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        val first = untilSent("cmd/add", 1)

        // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
        reconnected()
        reply(untilSent("sys/join", 2), unavailable)
        val rejoin = untilSent("sys/join", 3)
        assertEquals(1, sent("cmd/add").size)
        deliver(snapshot())
        reply(rejoin, joinedReply)
        assertEquals(listOf(first.cmd, first.cmd), sent("cmd/add").map { it.cmd })
        reply(sent("cmd/add")[1], ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `C30 a new command waits too while its room could not be joined again yet`() = scripted {
        val room = join(connected())
        reconnected()
        reply(untilSent("sys/join", 2), unavailable)

        // The room waits to join again. A command made now would only be answered with "not-joined", so it stays back.
        val adding = start { room.request("add", json("amount" to 5)) }
        val impatient = start { room.request("add", timeout = 400.milliseconds) }
        pass(400)
        impatient.failedWith<OutcomeUnknownException>()
        reply(untilSent("sys/join", 3), unavailable)
        val rejoin = untilSent("sys/join", 4)
        assertEquals(0, sent("cmd/add").size)
        assertTrue(adding.isPending)

        // It goes out once, as soon as the room is back. The one whose time was up does not.
        deliver(snapshot())
        reply(rejoin, joinedReply)
        reply(sent("cmd/add").single(), ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `a command that waits for its room fails when the room turns out to be gone`() = scripted {
        val room = join(connected())
        reconnected()
        reply(untilSent("sys/join", 2), unavailable)
        val adding = start { room.request("add") }
        reply(untilSent("sys/join", 3), json("status" to "error", "code" to "room-not-found"))
        assertEquals(ClosedReason.LOST, adding.failedWith<RoomClosedException>().reason)
        pass(20_000)
        assertEquals(0, sent("cmd/add").size)
    }

    @Test
    fun `a command made in a handler of the snapshot that shows the room is joined again is sent at once`() = scripted {
        val room = join(connected())
        reconnected()
        val adding = mutableListOf<Outcome<JsonElement>>()
        room.onSnapshot { view: JsonElement, _ ->
            if (view == value(1)) adding.add(start { room.request("add") })
        }
        deliver(snapshot(at = 1, value = 1))
        val command = sent("cmd/add").single()
        reply(untilSent("sys/join", 2), joinedReply)
        assertEquals(1, sent("cmd/add").size)
        reply(command, ok(5))
        assertEquals(JsonPrimitive(5), adding.single().value)
    }

    @Test
    fun `the commands of a room do not wait for the other rooms`() = scripted {
        val other = "counter/r2"
        val client = connected()
        val room = join(client)
        val joining = start { client.join("counter", "r2") }
        deliver(JsonObject(snapshot() + json("room" to other)))
        reply(untilSent("sys/join", 2), joinedReply, room = other)
        joining.value
        val adding = start { room.request("add") }
        reconnected()

        // The other room does not answer. This one is back, and its command goes out, once.
        untilSent("sys/join", 4)
        val rejoin = sent("sys/join").drop(2).single { it.topic == "rooms/$ROOM/sys/join" }
        deliver(snapshot())
        reply(rejoin, joinedReply)
        assertEquals(2, sent("cmd/add").size)
        val second = sent("sys/join").drop(2).single { it.topic == "rooms/$other/sys/join" }
        reply(second, joinedReply, room = other)
        assertEquals(2, sent("cmd/add").size)
        reply(sent("cmd/add")[1], ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `C35 a command is not sent again when its time ran out while the device slept`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        untilSent("cmd/add", 1)
        pass(1000)
        connection.end()

        // The timers stand still meanwhile. The one for the reconnect is the first to go on.
        sleep(660_000)
        pass(500)
        connection.accept()
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        adding.failedWith<OutcomeUnknownException>()
        pass(20_000)
        assertEquals(1, sent("cmd/add").size)
    }

    @Test
    fun `C37 a command without a reply fails the moment the client is connected again, and works once the room is`() =
        scripted {
            val client = connected()
            val room = join(client)
            connection.end()
            pass(1000)
            connection.accept()
            assertEquals(ClientState.CONNECTED, client.state)
            start { room.send("add") }.failedWith<NotConnectedException>()
            assertEquals(0, sent("cmd/add").size)

            // The snapshot of the join comes before its reply: a handler that is given it can send.
            val rejoin = untilSent("sys/join", 2)
            var fromHandler: Outcome<Unit>? = null
            room.onSnapshot { view: JsonElement, _ ->
                if (view == value(1)) fromHandler = start { room.send("add") }
            }
            deliver(snapshot(at = 1, value = 1))
            fromHandler!!.value
            assertEquals(JsonPrimitive(true), sent("cmd/add").single().body["noreply"])
            reply(rejoin, joinedReply)
            start { room.send("add") }.value
            assertEquals(2, sent("cmd/add").size)
        }

    @Test
    fun `C37 a command without a reply fails while its room could not be joined again yet`() = scripted {
        val client = connected()
        val room = join(client)
        reconnected()
        reply(untilSent("sys/join", 2), unavailable)
        pass(100)
        assertEquals(ClientState.CONNECTED, client.state)
        start { room.send("add") }.failedWith<NotConnectedException>()
        reply(untilSent("sys/join", 3), joinedReply)
        deliver(snapshot())
        start { room.send("add") }.value
        assertEquals(1, sent("cmd/add").size)
    }

    @Test
    fun `a command goes out again when the server could not reach the room`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add", json("amount" to 5)) }
        val first = untilSent("cmd/add", 1)
        reply(first, unavailable)
        val second = untilSent("cmd/add", 2)
        assertEquals(first.cmd, second.cmd)
        assertTrue(second.at - first.at in 3000..3100)
        reply(second, ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `a command reports an unknown outcome at its own deadline, with or without a connection`() = scripted {
        val room = join(connected())
        val short = start { room.request("add", timeout = 1.seconds) }
        val long = start { room.request("add") }
        pass(500)
        connection.end()
        pass(600)
        assertEquals(sent("cmd/add")[0].cmd, short.failedWith<OutcomeUnknownException>().commandId)
        assertTrue(long.isPending)
        pass(14_000)
        long.failedWith<OutcomeUnknownException>()
    }

    @Test
    fun `a join that is under way when the connection ends goes on with the next one`() = scripted {
        val client = connected()
        val joining = start { client.join("counter", "r1", create = true) }
        val first = untilSent("sys/join", 1)
        reconnected()
        val second = untilSent("sys/join", 2)
        assertEquals(first.body, second.body)
        deliver(snapshot())
        reply(second, joinedReply)
        assertEquals("counter/r1", joining.value.key)
        assertEquals(2, sent("sys/join").size)
    }

    // ---------------------------------------------------------------- the MQTT quality of service

    @Test
    fun `the QoS is 1 for requests and 0 for the inbox unless the app chooses otherwise`() = scripted {
        val client = connected()
        assertEquals(listOf("clients/c1/inbox" to 0), connection.subscribed)
        val room = join(client)
        start { room.request("add") }
        got { room.send("add") }
        untilSent("cmd/add", 2)
        assertEquals(listOf(1, 1, 1), published.map { it.qos })
        assertEquals(JsonPrimitive(true), published.last().body["noreply"])
    }

    @Test
    fun `the QoS is what commandQos and inboxQos say, for every request and for the inbox`() = scripted {
        val client = connected {
            commandQos = 2
            inboxQos = 2
        }
        assertEquals(2, connection.subscribed.single().second)
        val room = join(client)
        start { room.request("add") }
        got { room.send("add") }
        assertEquals(listOf(2, 2, 2), published.map { it.qos })
    }

    @Test
    fun `a request fails at once, and nothing is sent, when the server takes no message at commandQos`() = scripted {
        val client = connected(maximumQos = 1) { commandQos = 2 }
        start { client.join("counter", "r1") }.failedWith<NotSentException>()
        assertEquals(0, published.size)
    }

    @Test
    fun `a request that an earlier connection may have delivered keeps waiting`() = scripted {
        val client = connected {
            commandQos = 2
            requestTimeout = 5.seconds
        }
        val room = join(client)
        val adding = start { room.request("add") }
        untilSent("cmd/add", 1)
        reconnected(maximumQos = 1)
        pass(3000)
        assertTrue(adding.isPending)
        pass(3000)
        adding.failedWith<OutcomeUnknownException>()
        assertEquals(1, sent("cmd/add").size)
        start { room.send("add") }.failedWith<NotSentException>()
        start { room.request("add") }.failedWith<NotSentException>()

        // The room is not joined again and again on this connection; the next one takes the join.
        pass(30_000)
        assertEquals(1, sent("sys/join").size)
        reconnected()
        untilSent("sys/join", 2)
    }

    @Test
    fun `the options are checked before anything is sent`() = scripted {
        val wrong = listOf<GrainWireOptions.() -> Unit>(
            { commandQos = 0 },
            { requestTimeout = 301.seconds },
            { commandQos = 3 },
            { inboxQos = 3 },
            { inboxQos = -1 },
            { gapWait = 0.seconds },
            { requestTimeout = 1.milliseconds / 2 },
            { maxPendingHandlerCalls = 0 },
            { maxIncomingMessageBytes = 4_095 },
            { maxIncomingMessageBytes = 268_435_461 },
        )
        for (configure in wrong) connecting(configure).failedWith<IllegalArgumentException>()
        for (url in listOf("https://example.com", "ws:///mqtt", "example.com/mqtt")) {
            start { GrainWireClient.connect(url) }.failedWith<IllegalArgumentException>()
        }
        assertEquals(0, connections.size)
    }

    // ---------------------------------------------------------------- the protocol version

    @ParameterizedTest
    @ValueSource(strings = ["", "1", "1 1"])
    fun `C25 a server that names version 1, or none, is connected to`(versions: String) = scripted {
        val connecting = connecting()
        connection.accept(versions = versions.split(" ").filter { it.isNotEmpty() })
        val client = connecting.value
        assertEquals(ClientState.CONNECTED, client.state)
        assertEquals("alice", client.playerId)
        assertEquals(1, connection.subscribed.size)
    }

    @ParameterizedTest
    @ValueSource(strings = ["2", "1 2", "2 1"])
    fun `C26 a first connection to a server of another version fails, and names both versions`(versions: String) =
        scripted {
            val connecting = connecting()
            connection.accept(versions = versions.split(" "))
            val error = connecting.failedWith<ConnectException>()
            assertNull(error.reasonCode)
            assertEquals(
                "The server speaks version 2 of the GrainWire protocol, and this client speaks version 1.",
                error.message,
            )
            assertEquals(0, connection.subscribed.size)
            assertTrue(connection.closedByClient)
            pass(60_000)
            assertEquals(1, connections.size)
        }

    @Test
    fun `C27 after a reconnect the client keeps trying until a server speaks its own version`() = scripted {
        val client = connected()
        join(client)
        connection.end()

        // Servers are being updated: the next few connections reach one that speaks version 2 only.
        for (wait in listOf<Long>(500, 1000, 2000)) {
            val endedAt = now
            pass(wait)
            assertEquals(wait, connection.at - endedAt)
            connection.accept(versions = listOf("2"))
            assertTrue(connection.closedByClient)
            assertEquals(0, connection.subscribed.size)
            assertEquals(ClientState.RECONNECTING, client.state)
        }

        assertEquals(1, sent("sys/join").size)
        pass(4000)
        connection.accept(versions = listOf("1"))
        assertEquals(ClientState.CONNECTED, client.state)
        untilSent("sys/join", 2)
    }

    // ---------------------------------------------------------------- a first connection

    @Test
    fun `a first connection that is refused fails with the reason of the server`() = scripted {
        val connecting = connecting()
        connection.refuse(ConnectException("Not authorized.", 0x87))
        assertEquals(0x87, connecting.failedWith<ConnectException>().reasonCode)
    }

    @Test
    fun `a first connection that takes too long fails, and is not tried again`() = scripted {
        val connecting = connecting { connectTimeout = 2.seconds }
        pass(2000)
        connecting.failedWith<ConnectException>()
        assertTrue(connection.closedByClient)
        pass(60_000)
        assertEquals(1, connections.size)
    }

    @Test
    fun `a first connection waits for its token no longer than for the rest`() = scripted {
        val token = CompletableDeferred<String>()
        val connecting = connecting {
            connectTimeout = 2.seconds
            token { token.await() }
        }
        pass(2000)
        connecting.failedWith<ConnectException>()
        token.complete("late")
        pass(1000)
        assertEquals(0, connections.size)
    }

    @Test
    fun `a token provider that blocks its thread does not hold up the timeout`() {
        val release = CountDownLatch(1)
        try {
            val waited = TimeSource.Monotonic.markNow()
            assertThrows(ConnectException::class.java) {
                runBlocking {
                    GrainWireClient.connect("ws://127.0.0.1:1/mqtt") {
                        connectTimeout = 200.milliseconds
                        token { "late".also { release.await(10, TimeUnit.SECONDS) } }
                    }
                }
            }
            assertTrue(waited.elapsedNow() < 5.seconds)
        } finally {
            release.countDown()
        }
    }

    @Test
    fun `a first connection fails with the token provider's own error`() = scripted {
        val connecting = connecting { token { throw IllegalStateException("signed out") } }
        assertEquals("signed out", connecting.failedWith<IllegalStateException>().message)
        assertEquals(0, connections.size)
    }

    @Test
    fun `a first connection whose caller is cancelled is closed`() = scripted {
        val connecting = connecting()
        connecting.cancel()
        settle()
        assertTrue(connection.closedByClient)
        assertTrue(hasNoTimers())
    }

    // ---------------------------------------------------------------- closing

    @Test
    fun `C41 a request that was sent has an unknown outcome when the client is closed`() = scripted {
        val client = connected()
        val room = join(client)
        val wasSent = start { room.request("add") }
        untilSent("cmd/add", 1)
        reconnected()
        val heldBack = start { room.request("add") }
        client.close()
        settle()
        assertEquals(sent("cmd/add").single().cmd, wasSent.failedWith<OutcomeUnknownException>().commandId)
        heldBack.failedWith<NotConnectedException>()
    }

    @Test
    fun `closing fails what is under way, and what arrives afterwards is not shown`() = scripted {
        val client = connected()
        val states = mutableListOf<ClientState>()
        client.onStateChange(states::add)
        val room = join(client)
        val seen = room.watch()
        val adding = start { room.request("add") }
        val joining = start { client.join("counter", "r2") }
        val syncing = start { room.sync() }
        client.close()
        client.close()
        settle()
        assertTrue(connection.closedByClient)
        assertEquals(listOf(ClientState.DISCONNECTED), states)
        adding.failedWith<OutcomeUnknownException>()
        joining.failedWith<NotConnectedException>()
        syncing.value
        deliver(changed(1, 1))
        assertEquals(listOf("S0"), seen)
        start { room.request("add") }.failedWith<NotConnectedException>()
        start { client.join("counter", "r3") }.failedWith<NotConnectedException>()
    }
}
