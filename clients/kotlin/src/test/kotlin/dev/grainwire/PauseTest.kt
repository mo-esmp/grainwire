package dev.grainwire

import dev.grainwire.support.changed
import dev.grainwire.support.joinedReply
import dev.grainwire.support.json
import dev.grainwire.support.ok
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import dev.grainwire.support.watch
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import kotlin.time.Duration.Companion.minutes

/** A phone: the app leaves the screen, the device sleeps, the network changes. */
class PauseTest {
    // ---------------------------------------------------------------- pause()

    @Test
    fun `pause closes the connection, stops every timer and tells the app`() = scripted {
        val client = connected()
        join(client)
        val states = mutableListOf<ClientState>()
        client.onStateChange(states::add)
        client.pause()
        settle()
        assertTrue(connection.closedByClient)
        assertEquals(listOf(ClientState.PAUSED), states)
        assertTrue(hasNoTimers())
        pass(3_600_000)
        assertEquals(1, connections.size)
        client.pause()
        settle()
        assertEquals(1, states.size)
    }

    @Test
    fun `pause fails new requests, and keeps the ones that wait`() = scripted {
        val client = connected()
        val room = join(client)
        val adding = start { room.request("add", json("amount" to 1)) }
        val first = untilSent("cmd/add", 1)
        client.pause()
        start { room.request("add") }.failedWith<NotConnectedException>()
        start { client.join("counter", "r2") }.failedWith<NotConnectedException>()
        pass(2000)
        assertTrue(adding.isPending)

        // It goes out again under its own id once the room is back.
        client.resume()
        settle()
        connection.accept()
        val rejoin = untilSent("sys/join", 2)
        assertEquals(1, sent("cmd/add").size)
        deliver(snapshot())
        reply(rejoin, joinedReply)
        assertEquals(first.cmd, sent("cmd/add").last().cmd)
        reply(sent("cmd/add").last(), ok(1))
        assertEquals(JsonPrimitive(1), adding.value)
    }

    @Test
    fun `pause stops an attempt to reconnect`() = scripted {
        val client = connected()
        join(client)
        connection.end()
        client.pause()
        pass(60_000)
        assertEquals(1, connections.size)
        client.resume()
        settle()
        assertEquals(2, connections.size)
        pass(100)
        client.pause()
        settle()
        assertTrue(connection.closedByClient)
        pass(60_000)
        assertEquals(2, connections.size)
        assertEquals(ClientState.PAUSED, client.state)
    }

    // ---------------------------------------------------------------- resume()

    @Test
    fun `resume connects at once with a new token, and the rooms catch up`() = scripted {
        var tokens = 0
        val client = connected { token { "t${++tokens}" } }
        val room = join(client)
        val seen = room.watch()
        client.pause()
        pass(20_000)
        client.resume()
        settle()
        assertEquals(ClientState.RECONNECTING, client.state)
        assertEquals("t2", connection.password)
        connection.accept()
        assertEquals(ClientState.CONNECTED, client.state)
        val rejoin = untilSent("sys/join", 2)
        deliver(snapshot(at = 7, value = 7))
        reply(rejoin, joinedReply)
        deliver(changed(8, 8))
        assertEquals(listOf("S0", "S7", "E8#8"), seen)
        assertFalse(room.isClosed)
    }

    @Test
    fun `C35 resume reports an unknown outcome for a request whose time ran out, and never sends it again`() = scripted {
        val client = connected()
        val room = join(client)
        val adding = start { room.request("add") }
        untilSent("cmd/add", 1)
        client.pause()
        pass(60_000)
        assertTrue(adding.isPending)
        client.resume()
        settle()
        adding.failedWith<OutcomeUnknownException>()

        // The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again,
        // the command could run twice.
        connection.accept()
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        pass(20_000)
        assertEquals(1, sent("cmd/add").size)
    }

    @Test
    fun `C35 the longest wait an app can ask for ends before the server forgets the command`() = scripted {
        val client = connected()
        val room = join(client)
        start { room.request("add", timeout = 15.minutes) }.failedWith<IllegalArgumentException>()
        val adding = start { room.request("add", timeout = 5.minutes) }
        untilSent("cmd/add", 1)
        client.pause()
        pass(660_000)
        client.resume()
        settle()
        connection.accept()
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        pass(20_000)
        adding.failedWith<OutcomeUnknownException>()
        assertEquals(1, sent("cmd/add").size)
    }

    @Test
    fun `resume does not wait for the back-off`() = scripted {
        val client = connected()
        join(client)
        connection.end()
        client.resume()
        settle()
        assertEquals(2, connections.size)

        // Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
        client.resume()
        settle()
        assertEquals(2, connections.size)
        val hanging = connection
        pass(3000)
        client.resume()
        settle()
        assertTrue(hanging.closedByClient)
        assertEquals(3, connections.size)
        connection.accept()
        assertEquals(ClientState.CONNECTED, client.state)
    }

    @Test
    fun `resume goes on with the back-off when it cannot connect`() = scripted {
        val client = connected()
        client.pause()
        client.resume()
        settle()
        connection.refuse(ConnectException("No network."))
        pass(500)
        assertEquals(3, connections.size)
        assertEquals(ClientState.RECONNECTING, client.state)
    }

    @Test
    fun `resume checks a connection that is there, and keeps it when the server answers`() = scripted {
        val client = connected()
        join(client)
        client.resume()
        settle()
        assertEquals(1, connection.probes)
        reply(sent("sys/sync").single(), json("status" to "ok", "code" to "in-sync"))
        pass(10_000)
        assertEquals(1, connections.size)
        assertEquals(ClientState.CONNECTED, client.state)
    }

    @Test
    fun `resume replaces a connection on which no answer comes within 3 seconds`() = scripted {
        val client = connected()
        join(client)
        val states = mutableListOf<ClientState>()
        client.onStateChange(states::add)
        answersProbes = false
        val dead = connection
        client.resume()
        client.resume()
        settle()
        assertEquals(1, dead.probes)
        pass(2900)
        assertEquals(1, connections.size)
        pass(100)
        assertTrue(dead.closedByClient)
        assertEquals(2, connections.size)
        connection.accept()
        untilSent("sys/join", 2)
        assertEquals(listOf(ClientState.RECONNECTING, ClientState.CONNECTED), states)
    }

    @Test
    fun `resume and pause do nothing on a closed client`() = scripted {
        val client = connected()
        val room = join(client)
        val adding = start { room.request("add") }
        client.close()
        client.resume()
        client.pause()
        client.close()
        pass(60_000)
        assertEquals(ClientState.DISCONNECTED, client.state)
        adding.failedWith<OutcomeUnknownException>()
        assertEquals(1, connections.size)
    }

    // ---------------------------------------------------------------- a device that slept without the app saying so

    @Test
    fun `after a sleep the connection is checked when the client's timer comes late`() = scripted {
        join(connected())
        answersProbes = false
        pass(4000)
        sleep(600_000)
        assertEquals(0, connection.probes)
        pass(11_000) // the time of the next sync
        assertEquals(1, connections.first().probes)
        pass(3000)
        assertEquals(2, connections.size)
    }

    @Test
    fun `after a sleep the connection is checked as soon as the app does something`() = scripted {
        val room = join(connected())
        pass(1000)
        sleep(600_000)
        start { room.request("add") }
        pass(10)
        assertEquals(1, connection.probes)
        assertEquals(1, sent("sys/sync").size)
    }

    @Test
    fun `after a short sleep the connection is not checked`() = scripted {
        join(connected())
        pass(1000)
        sleep(3000)
        pass(20_000)
        assertEquals(0, connection.probes)
    }

    // ---------------------------------------------------------------- a quiet client

    @Test
    fun `a quiet client wakes once per sync interval for all of its rooms`() = scripted {
        val client = connected()
        for (i in 1..20) {
            val joining = start { client.join("counter", "q$i") }
            deliver(JsonObject(snapshot() + json("room" to "counter/q$i")))
            reply(untilSent("sys/join", i), joinedReply, room = "counter/q$i")
            joining.value
        }

        val wakes = mutableSetOf<Long>()
        var answered = 0
        repeat(6000) {
            pass(10)
            for (sync in sent("sys/sync").drop(answered)) {
                answered++
                wakes.add(sync.at)
                val room = sync.topic.removePrefix("rooms/").removeSuffix("/sys/sync")
                reply(sync, json("status" to "ok", "code" to "in-sync"), room)
            }
        }
        assertTrue(answered in 60..80, "$answered syncs")
        assertTrue(wakes.size <= 4, "$wakes")
    }
}
