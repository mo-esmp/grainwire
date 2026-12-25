package dev.grainwire

import dev.grainwire.support.TestHost
import dev.grainwire.support.json
import dev.grainwire.support.value
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import org.junit.jupiter.api.AfterEach
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertSame
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assertions.fail
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.CsvSource
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlin.time.Duration
import kotlin.time.Duration.Companion.milliseconds
import kotlin.time.Duration.Companion.minutes
import kotlin.time.Duration.Companion.seconds
import kotlin.time.TimeSource

/**
 * The real client against a real GrainWire server (tests/GrainWire.TestHost), which also loses messages and cuts
 * connections on purpose.
 */
class LiveTest {
    private val opened = CopyOnWriteArrayList<GrainWireClient>()

    @AfterEach
    fun closeClients() = opened.forEach { it.close() }

    /** A test takes a minute at most: every wait in it ends. */
    private fun live(body: suspend CoroutineScope.() -> Unit) = runBlocking { withTimeout(1.minutes) { body() } }

    private fun newId() = UUID.randomUUID().toString().replace("-", "")

    private suspend fun open(player: String, configure: GrainWireOptions.() -> Unit = {}): GrainWireClient =
        GrainWireClient.connect(TestHost.url) {
            username = player
            reconnectDelay = 100.milliseconds
            maxReconnectDelay = 500.milliseconds
            configure()
        }.also(opened::add)

    /**
     * A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half a
     * second of grace after the room hears of the lost connection, which it does at once or, when that call is lost, when the
     * gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
     */
    private suspend fun openAwayForLong(player: String) = open(player) {
        reconnectDelay = 3.seconds
        maxReconnectDelay = 4.seconds
    }

    private suspend fun until(what: String, within: Duration = 10.seconds, condition: () -> Boolean) {
        withTimeoutOrNull(within) {
            while (!condition()) delay(20)
        } ?: fail<Unit>("Timed out waiting for: $what")
    }

    private suspend inline fun <reified E : Throwable> fails(crossinline call: suspend () -> Any?): E {
        val result = runCatching { call() }
        return result.exceptionOrNull() as? E ?: fail("expected ${E::class.simpleName}, and the call came to $result")
    }

    @Serializable
    private data class Said(val text: String)

    /** What a room of the test server shows the app. */
    private class Seen(room: Room) {
        val values = CopyOnWriteArrayList<Int>()
        val seqs = CopyOnWriteArrayList<Long>()
        val snapshots = CopyOnWriteArrayList<Int>()
        val said = CopyOnWriteArrayList<String>()
        val positions = CopyOnWriteArrayList<Long>()
        val presence = CopyOnWriteArrayList<Member>()

        init {
            room.onSnapshot<JsonElement> { view, _ ->
                snapshots.add(view.value)
                values.add(view.value)
            }
            room.on<JsonElement>("changed") { data, meta ->
                values.add(data.value)
                seqs.add(meta.seq)
            }
            room.on<Said>("said") { data, meta ->
                positions.add(meta.historyPosition ?: 0)
                said.add(if (meta.replayed) "${data.text} (replayed)" else data.text)
            }
            room.onPresence { presence.add(it) }
        }

        fun count(player: String, status: PresenceStatus) = presence.count { it.player == player && it.status == status }

        fun saw(player: String, status: PresenceStatus) = count(player, status) > 0
    }

    private suspend fun Room.add(amount: Int = 1): Int = request<_, Int>("add", json("amount" to amount))

    private suspend fun Room.say(text: String) = request<_, Unit>("say", Said(text))

    // Some of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both at QoS
    // 2, which the gateway honours in both directions.

    @ParameterizedTest
    @CsvSource("1, 0", "2, 2")
    fun `C01 joins, sends commands and receives events in order`(commandQos: Int, inboxQos: Int) = live {
        val id = newId()
        val (alice, bob) = listOf("alice", "bob").map { player -> open(player) { qos(commandQos, inboxQos) } }
        assertEquals("alice", alice.playerId)

        val aliceRoom = alice.join("counter", id, create = true, options = json("start" to 10))
        assertEquals(10, aliceRoom.view.value)
        assertEquals(JsonPrimitive("alice"), aliceRoom.view.jsonObject["viewer"])
        assertEquals(Member("alice", "owner", PresenceStatus.ONLINE), aliceRoom.you)
        val bobRoom = bob.join("counter", id, data = json("role" to "spectator"))
        assertEquals("spectator", bobRoom.you?.role)
        assertEquals(setOf("alice", "bob"), bobRoom.members.map { it.player }.toSet())
        until("alice sees bob join") { aliceRoom.members.size == 2 }

        val seen = Seen(bobRoom)
        for (i in 1..20) assertEquals(10 + i, aliceRoom.add())
        until("bob receives 20 events") { seen.seqs.size == 20 }
        assertEquals((1L..20L).toList(), seen.seqs)
        assertEquals((10..30).toList(), seen.values)

        // Joining again returns the same room object.
        assertSame(bobRoom, bob.join("counter", id))
    }

    @ParameterizedTest
    @CsvSource("1, 0", "2, 2")
    fun `C05 reconnects by itself, gets the state back, and goes on without duplicates`(commandQos: Int, inboxQos: Int) =
        live {
            val id = newId()
            val (alice, bob) = listOf("alice", "bob").map { player -> open(player) { qos(commandQos, inboxQos) } }
            val aliceRoom = alice.join("counter", id, create = true)
            val bobRoom = bob.join("counter", id)
            val bobSees = Seen(bobRoom)
            val aliceSees = Seen(aliceRoom)
            val states = CopyOnWriteArrayList<ClientState>()
            bob.onStateChange(states::add)

            aliceRoom.add()
            TestHost.disconnect(bob)
            until("bob notices the drop") { ClientState.RECONNECTING in states }
            aliceRoom.add() // bob misses this one, or gets it right after he is back
            until("bob reconnects") { states.last() == ClientState.CONNECTED }
            until("bob gets a new snapshot") { bobSees.snapshots.size >= 2 }
            until("bob has the missed change") { bobSees.values.last() == 2 }
            until("alice sees bob back") { aliceSees.saw("bob", PresenceStatus.ONLINE) }
            aliceRoom.add()
            until("bob receives the next event") { bobSees.values.last() == 3 }

            // What the app saw never went backwards and never repeated an event.
            assertEquals(bobSees.values.sorted(), bobSees.values)
            assertEquals(bobSees.seqs.distinct(), bobSees.seqs)
            assertFalse(aliceSees.saw("bob", PresenceStatus.LEFT))
        }

    @ParameterizedTest
    @CsvSource("1, 0", "2, 2")
    fun `C08 sends a request again whose reply was lost, and the command still runs once`(commandQos: Int, inboxQos: Int) =
        live {
            val alice = open("alice") {
                qos(commandQos, inboxQos)
                retryInterval = 300.milliseconds
            }
            val room = alice.join("pcounter", newId(), create = true)
            TestHost.drop(alice, "\$reply", 1)
            assertEquals(5, room.add(5))
            assertEquals(5, room.add(0))
        }

    private fun GrainWireOptions.qos(command: Int, inbox: Int) {
        commandQos = command
        inboxQos = inbox
    }

    @Test
    fun `C02 completes a join only once the room has its first snapshot, even when that snapshot is lost`() = live {
        val id = newId()
        val alice = open("alice")
        TestHost.drop(alice, "\$snapshot", 1)

        // Two callers at once share the join and get the same, ready room.
        val (room, other) = List(2) {
            async { alice.join("counter", id, create = true, options = json("start" to 4)) }
        }.awaitAll()
        assertSame(room, other)
        assertEquals(4, room.view.value)
        assertEquals("owner", room.you?.role)
        assertEquals(5, room.add())
    }

    @Test
    fun `C03 reports refusals and failures as different errors`() = live {
        val alice = open("alice")
        assertEquals("room-not-found", fails<RoomException> { alice.join("counter", newId()) }.code)
        fails<RoomException> { alice.join("no-such-type", newId(), create = true) }
        val denied = json("deny" to true)
        assertEquals(
            "create-denied",
            fails<RejectedException> { alice.join("counter", newId(), create = true, options = denied) }.code,
        )

        val room = alice.join("counter", newId(), create = true)
        val five = json("amount" to 5)
        val rejection = fails<RejectedException> { room.request("add-then-reject", five) }
        assertEquals("custom-code" to "nope", rejection.code to rejection.reason)
        assertEquals("handler-error", fails<RoomException> { room.request("add-then-throw", five) }.code)
        fails<GrainWireException> { room.request("no-such-command") }
        assertEquals(1, room.add()) // none of the above changed anything

        assertEquals(0x85, fails<ConnectException> { open("x") { clientId = "short" } }.reasonCode)
    }

    @Test
    fun `fails to connect with an error of its own when nobody answers`() = live {
        assertNull(fails<ConnectException> { GrainWireClient.connect("ws://127.0.0.1:1/mqtt") }.reasonCode)
    }

    @Test
    fun `C04 follows presence, reconnecting and leaving`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("short-grace", id, create = true)
        val seen = Seen(aliceRoom)
        bob.join("short-grace", id)
        until("bob online") { seen.saw("bob", PresenceStatus.ONLINE) }

        bob.close()
        until("bob reconnecting") { seen.saw("bob", PresenceStatus.RECONNECTING) }
        assertEquals(PresenceStatus.RECONNECTING, aliceRoom.members.first { it.player == "bob" }.status)
        until("bob left") { seen.saw("bob", PresenceStatus.LEFT) }
        assertEquals(listOf("alice"), aliceRoom.members.map { it.player })
    }

    @Test
    fun `C06 converges when the last event is lost and the room goes quiet`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob") { syncInterval = 800.milliseconds }
        val aliceRoom = alice.join("counter", id, create = true)
        val seen = Seen(bob.join("counter", id))
        TestHost.drop(bob, "changed", 1)
        aliceRoom.add(7)
        until("bob catches up through a sync", 6.seconds) { 7 in seen.snapshots }
        assertEquals(0, seen.seqs.size) // the event itself was never delivered; its effect arrived with the snapshot
        aliceRoom.add()
        until("events continue after the snapshot") { seen.values.last() == 8 }
    }

    @Test
    fun `C07 repairs a gap in the middle of the stream`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("counter", id, create = true)
        val seen = Seen(bob.join("counter", id))
        aliceRoom.add()
        TestHost.drop(bob, "changed", 1)
        aliceRoom.add() // lost
        aliceRoom.add() // arrives, but cannot be placed yet
        until("bob ends on the right value") { seen.values.lastOrNull() == 3 }
        assertEquals(seen.values.sorted(), seen.values)
        assertTrue(seen.snapshots.size >= 2) // the first one, and the one that closed the gap
        aliceRoom.add()
        until("and keeps following") { seen.values.last() == 4 }
    }

    @Test
    fun `C09 reports an unknown outcome, not a rejection, when no reply ever arrives`() = live {
        val alice = open("alice") {
            retryInterval = 200.milliseconds
            requestTimeout = 1.seconds
        }
        val room = alice.join("counter", newId(), create = true)
        TestHost.drop(alice, "\$reply", 1000)
        fails<OutcomeUnknownException> { room.add(5) }
        TestHost.drop(alice, "\$reply", 0)
        assertEquals(5, room.add(0)) // it was applied, exactly once
    }

    @Test
    fun `C10 finishes a request that was in flight when the connection dropped`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val room = alice.join("counter", id, create = true)
        val bobSees = Seen(bob.join("counter", id))

        // The command is applied, but its reply is lost and then the connection goes too.
        TestHost.drop(alice, "\$reply", 1)
        val inFlight = async { room.request<_, Int>("add-async", json("amount" to 3)) }
        until("the command to be applied") { bobSees.values.lastOrNull() == 3 }
        TestHost.disconnect(alice)

        // After the reconnect it is sent again under the same command id, and the room answers from its memory.
        assertEquals(3, inFlight.await())
        assertEquals(3, room.add(0))
    }

    @Test
    fun `C11 fails fast instead of queueing while there is no connection`() = live {
        val alice = open("alice") {
            reconnectDelay = 2.seconds
            maxReconnectDelay = 2.seconds
        }
        val room = alice.join("counter", newId(), create = true)
        TestHost.disconnect(alice)
        until("alice notices the drop") { alice.state == ClientState.RECONNECTING }
        fails<NotConnectedException> { room.add() }
        fails<NotConnectedException> { room.send("add", json("amount" to 1)) }
        until("alice reconnects", 8.seconds) { alice.state == ClientState.CONNECTED }
        assertEquals(1, room.add())
    }

    @Test
    fun `C12 keeps a player with two clients online while both reconnect`() = live {
        val id = newId()
        val watcherRoom = open("watcher").join("seconds-grace", id, create = true)
        val watcherSees = Seen(watcherRoom)
        val clients = List(2) { open("alice") }
        val sees = clients.map { Seen(it.join("seconds-grace", id)) }
        val drops = clients.map { client ->
            AtomicInteger().also { drops -> client.onStateChange { if (it == ClientState.RECONNECTING) drops.incrementAndGet() } }
        }
        clients.forEach(TestHost::disconnect)
        until("both reconnect") { drops.all { it.get() == 1 } && clients.all { it.state == ClientState.CONNECTED } }
        delay(3500) // longer than this room type's grace period

        watcherRoom.add(4)
        // The sequence number is what the handler records last.
        until("both receive the event") { sees.all { it.seqs.size == 1 } }
        assertEquals(listOf(4, 4), sees.map { it.values.last() })
        assertEquals(sees[0].seqs.last(), sees[1].seqs.last())
        assertFalse(watcherSees.saw("alice", PresenceStatus.LEFT))
        assertEquals(PresenceStatus.ONLINE, watcherRoom.members.first { it.player == "alice" }.status)
    }

    @Test
    fun `C13 reconnects with a new token when the server closes for an expired one, and keeps its seat`() = live {
        val id = newId()
        val tokens = AtomicInteger()
        val bob = open("bob")
        val alice = open("alice") {
            // Longer than a connection lasts here, so that lasting does not start the back-off again.
            maxReconnectDelay = 10.seconds
            token { "expires-in-ms:${if (tokens.incrementAndGet() <= 2) 1500 else 60_000}" }
        }
        val states = CopyOnWriteArrayList<ClientState>()
        alice.onStateChange(states::add)
        val aliceRoom = alice.join("counter", id, create = true)
        val bobRoom = bob.join("counter", id)
        val aliceSees = Seen(aliceRoom)
        val bobSees = Seen(bobRoom)

        until("alice's token expires twice") { tokens.get() == 3 && states.size == 4 }
        assertEquals(List(2) { listOf(ClientState.RECONNECTING, ClientState.CONNECTED) }.flatten(), states)
        until("alice joins her room again") { aliceSees.snapshots.size >= 2 }
        assertEquals(1, aliceRoom.add())
        until("bob receives alice's change") { bobSees.values.last() == 1 }
        assertEquals("owner", aliceRoom.you?.role)
        assertFalse(bobSees.saw("alice", PresenceStatus.LEFT))
    }

    @Test
    fun `C14 closes a room whose rejoin cannot be read, and does not try again`() = live {
        val alice = open("alice")
        val room = alice.join("strict-return", newId(), create = true, data = JsonPrimitive("nonsense"))
        val closed = CopyOnWriteArrayList<ClosedInfo>()
        room.onClosed(closed::add)
        TestHost.disconnect(alice)
        until("the room closes because its rejoin cannot be read") { closed.isNotEmpty() }
        assertEquals(ClosedReason.REMOVED, closed.single().reason)
        assertTrue(closed.single().message!!.startsWith("The payload could not be read"), closed.single().message)
        assertEquals(ClientState.CONNECTED, alice.state)
        delay(300) // a rejoin tried again would come within a few reconnect delays
        assertEquals(1, closed.size)
        assertEquals(ClientState.CONNECTED, alice.state)
    }

    @Test
    fun `C15 tells the app when it is kicked, when the room closes, and when the room is lost`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("counter", id, create = true)
        val bobRoom = bob.join("counter", id)
        val closed = CopyOnWriteArrayList<String>()
        aliceRoom.onClosed { closed.add("alice ${it.reason} ${it.message}") }
        bobRoom.onClosed { closed.add("bob ${it.reason} ${it.message}") }
        aliceRoom.request("kick", json("player" to "bob"))
        until("bob is told") { closed.size == 1 }
        fails<RoomClosedException> { bobRoom.add() }
        aliceRoom.request("close")
        until("alice is told") { closed.size == 2 }
        assertEquals(listOf("bob KICKED bye", "alice CLOSED done"), closed)

        // An in-memory room whose server-side state disappears.
        val lost = alice.join("counter", newId(), create = true)
        lost.request("deactivate")
        until("alice learns the room is lost") { lost.isClosed }
        assertEquals(ClosedReason.LOST, lost.closedReason)
    }

    @Test
    fun `C16 follows a room with storage that restarted, without the app doing anything`() = live {
        val room = open("alice").join("pcounter", newId(), create = true)
        val seen = Seen(room)
        room.add(9)
        room.request("deactivate")
        until("a snapshot from the restarted room") { 9 in seen.snapshots }
        assertEquals(10, room.add())
        until("events flow in the new epoch") { seen.values.last() == 10 }
        assertFalse(room.isClosed)
    }

    @Test
    fun `C17 stops following a room after leaving it`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("counter", id, create = true)
        val bobRoom = bob.join("counter", id)
        val seen = Seen(bobRoom)
        bobRoom.leave()
        aliceRoom.add()
        delay(300)
        assertEquals(0, seen.seqs.size)
        assertEquals(ClosedReason.LEFT, bobRoom.closedReason)
        fails<RoomClosedException> { bobRoom.add() }
    }

    @Test
    fun `C18 gets every kept event once and in order across a reconnect, and pages back to older ones`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("counter", id, create = true)
        aliceRoom.say("before bob")
        val bobRoom = bob.join("counter", id)
        val seen = Seen(bobRoom)
        aliceRoom.say("one")
        until("bob receives the first kept event") { seen.said.size == 1 }
        TestHost.disconnect(bob)
        until("bob notices the drop") { bob.state == ClientState.RECONNECTING }
        aliceRoom.say("two") // bob misses these, or gets them right after joining again
        aliceRoom.request("typing")
        aliceRoom.say("three")
        until("bob has the kept events he missed") { seen.said.size == 3 }
        aliceRoom.say("four")
        until("bob has every kept event") { seen.said.size == 4 }

        // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
        assertEquals(listOf("one", "two", "three", "four"), seen.said.map { it.removeSuffix(" (replayed)") })
        assertEquals(listOf<Long>(2, 3, 4, 5), seen.positions)

        // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
        val page = bobRoom.history()
        val kept = page.events.single()
        assertEquals("said" to 1L, kept.name to kept.position)
        assertEquals(JsonPrimitive("before bob"), kept.data.jsonObject["text"])
        assertFalse(page.more)
        assertEquals(0, bobRoom.history().events.size)

        // A named position reads from there, however often.
        val named = bobRoom.history(limit = 2, before = 5)
        assertEquals(listOf<Long>(3, 4), named.events.map { it.position })
        assertTrue(named.more)
    }

    @Test
    fun `C19 replays kept events that were lost on the way before the snapshot that repairs the gap`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob")
        val aliceRoom = alice.join("counter", id, create = true)
        val bobRoom = bob.join("counter", id)
        val seen = CopyOnWriteArrayList<String>()
        bobRoom.onSnapshot<Unit> { _, info -> seen.add(if (info.historyGap) "snapshot with a gap" else "snapshot") }
        bobRoom.on<Said>("said") { data, meta -> seen.add(data.text + if (meta.replayed) " (replayed)" else "") }

        // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's
        // answer to bob's place brings the two that were lost, and the third again, which is not given twice.
        TestHost.drop(bob, "said", 2)
        for (text in listOf("one", "two", "three")) aliceRoom.say(text)
        until("bob has the kept events that were lost") { seen.size == 5 }
        aliceRoom.say("four")
        until("bob receives the next kept event") { "four" in seen }
        assertEquals(listOf("snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"), seen)
    }

    @Test
    fun `C20 gets what was kept while it was out, after it was removed before anything was kept`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = openAwayForLong("bob")

        // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
        val aliceRoom = alice.join("quiet", id, create = true)
        val aliceSees = Seen(aliceRoom)
        val seen = Seen(bob.join("quiet", id))
        aliceRoom.add()
        until("bob receives an event") { seen.values.lastOrNull() == 1 }
        TestHost.disconnect(bob)
        until("bob is removed") { aliceSees.saw("bob", PresenceStatus.LEFT) }
        aliceRoom.say("one")
        aliceRoom.say("two")
        until("bob has what was kept while he was out", 15.seconds) { seen.said.size == 2 }
        assertEquals(listOf("one (replayed)", "two (replayed)"), seen.said)
        aliceRoom.say("three")
        until("bob receives the next kept event") { seen.said.size == 3 }
        assertEquals("three", seen.said.last())
    }

    @Test
    fun `C21 follows the room again after it was removed while away`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = openAwayForLong("bob")
        val aliceRoom = alice.join("quick", id, create = true)
        val aliceSees = Seen(aliceRoom)
        val bobRoom = bob.join("quick", id)
        val seen = Seen(bobRoom)
        repeat(3) { aliceRoom.add() }
        until("bob receives three events") { seen.values.lastOrNull() == 3 }
        TestHost.disconnect(bob)
        until("bob is removed") { aliceSees.saw("bob", PresenceStatus.LEFT) }
        aliceRoom.add(10)
        aliceRoom.say("while bob was out")

        // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
        until("bob is back", 15.seconds) { aliceSees.count("bob", PresenceStatus.ONLINE) == 2 }
        until("bob has the state as it is now") { seen.snapshots.last() == 13 }
        assertEquals(listOf("while bob was out (replayed)"), seen.said)

        // and the events after it, none of them dropped as one he already has.
        aliceRoom.add()
        until("bob receives the next event") { seen.values.last() == 14 }
        assertFalse(bobRoom.isClosed)
    }

    @Serializable
    private data class Invite(val game: String)

    @Test
    fun `C22 gets notices from server code on every client of its user from the moment it is connected`() = live {
        val player = "user-${newId()}"
        val seen = List(2) { CopyOnWriteArrayList<String>() }
        suspend fun next(seen: MutableList<String>) =
            open(player) { onUserChannel { on<Invite>("invite") { invite, _ -> seen.add(invite.game) } } }
        val first = next(seen[0])

        // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
        assertEquals("Sent", TestHost.notify(player, "g1", keep = false))
        val second = next(seen[1])
        assertEquals("Sent", TestHost.notify(player, "g2", keep = true))
        until("both get the notices") { seen[0].size == 2 && seen[1].size == 1 }
        assertEquals(listOf(listOf("g1", "g2"), listOf("g2")), seen)
        assertNotNull(first.user)
        assertNotNull(second.user)
    }

    @Test
    fun `C42 reconnects and goes on after a message larger than it accepts`() = live {
        val player = "user-${newId()}"
        val client = open(player) { maxIncomingMessageBytes = 4_096 }
        val room = client.join("counter", newId(), create = true)
        val states = CopyOnWriteArrayList<ClientState>()
        client.onStateChange(states::add)

        // The server does not keep it. One that it keeps would come again with every snapshot.
        assertEquals("Sent", TestHost.notify(player, "g1", keep = false, pad = 5_000))
        until("a new connection") { states.size == 2 }
        assertEquals(listOf(ClientState.RECONNECTING, ClientState.CONNECTED), states)
        assertEquals(1, room.add())
    }

    @Test
    fun `C23 gives a new client the notices kept while the user had nothing open, before live ones`() = live {
        val player = "user-${newId()}"
        assertEquals("Kept", TestHost.notify(player, "g1", keep = true))
        assertEquals("Dropped", TestHost.notify(player, "lost", keep = false))
        val seen = CopyOnWriteArrayList<String>()
        open(player) {
            onUserChannel {
                on<Invite>("invite") { invite, meta -> seen.add(invite.game + if (meta.replayed) " (replayed)" else "") }
            }
        }
        until("the kept notice") { seen.size == 1 }
        assertEquals("Sent", TestHost.notify(player, "g2", keep = false))
        until("the live notice") { seen.size == 2 }
        assertEquals(listOf("g1 (replayed)", "g2"), seen)
    }

    @Test
    fun `C24 pages the history of a new client on from its catch-up, however early the app asks`() = live {
        val player = "user-${newId()}"

        // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
        for (game in listOf("g1", "g2", "g3")) assertEquals("Kept", TestHost.notify(player, game, keep = true, pad = 20_000))

        val user = open(player).user!!
        assertEquals(2, user.history(limit = 1).events.single().position)
        val second = user.history(limit = 1).events.single()
        assertEquals(1L to JsonPrimitive("g1"), second.position to (second.data as JsonObject)["game"])
    }

    @Test
    fun `comes back with its rooms after pause and resume, and keeps its seat`() = live {
        val id = newId()
        val alice = open("alice")
        val bob = open("bob") {
            reconnectDelay = 5.seconds
            maxReconnectDelay = 5.seconds
        }
        val aliceRoom = alice.join("counter", id, create = true)
        val aliceSees = Seen(aliceRoom)
        val bobRoom = bob.join("counter", id)
        val seen = Seen(bobRoom)
        bob.pause()
        until("bob is paused") { bob.state == ClientState.PAUSED }
        until("alice sees bob away") { aliceSees.saw("bob", PresenceStatus.RECONNECTING) }
        aliceRoom.add()
        aliceRoom.say("hello")
        fails<NotConnectedException> { bobRoom.add() }

        val resumed = TimeSource.Monotonic.markNow()
        bob.resume()
        until("bob has caught up") { seen.said.isNotEmpty() && seen.snapshots.last() == 1 }
        assertTrue(resumed.elapsedNow() < 3.seconds) // not after the back-off of 5 s
        assertEquals(listOf("hello (replayed)"), seen.said)
        assertEquals(2, bobRoom.add())
        assertFalse(aliceSees.saw("bob", PresenceStatus.LEFT))

        // On a connection that is there, resume() only looks.
        val states = CopyOnWriteArrayList<ClientState>()
        bob.onStateChange(states::add)
        bob.resume()
        delay(500)
        assertEquals(0, states.size)
        assertEquals(3, bobRoom.add())
    }

    @Test
    fun `sends and reads text and numbers as they are`() = live {
        val room = open("alice").join("counter", newId(), create = true)
        val seen = Seen(room)
        val text = "Zürich 🎲 \u0000 \"quoted\""
        room.say(text)
        until("the text comes back") { seen.said.isNotEmpty() }
        assertEquals(listOf(text), seen.said)
        assertEquals(9007199254740993, room.request<_, Long>("stamp", json("at" to 9007199254740993)))
    }
}
