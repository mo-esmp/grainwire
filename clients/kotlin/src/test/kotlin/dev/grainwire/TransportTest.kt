package dev.grainwire

import dev.grainwire.internal.HiveMqTransport
import dev.grainwire.internal.TransportRequest
import dev.grainwire.support.Network
import dev.grainwire.support.PlayedConnection
import dev.grainwire.support.PlayedServer
import dev.grainwire.support.TestHost
import dev.grainwire.support.json
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assertions.fail
import org.junit.jupiter.api.Test
import java.net.URI
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlin.time.Duration.Companion.milliseconds
import kotlin.time.Duration.Companion.seconds
import kotlin.time.TimeSource

/** The MQTT library behind the client, against tests/GrainWire.TestHost: what the scripted tests take for granted. */
class TransportTest {
    private fun live(body: suspend CoroutineScope.() -> Unit) =
        runBlocking { withTimeout(30.seconds) { body() } }

    @Test
    fun `a network that went silent is found by resume, and its socket is closed`() = live {
        Network().use { network ->
            GrainWireClient.connect("ws://127.0.0.1:${network.port}/mqtt") {
                username = "alice"
                reconnectDelay = 100.milliseconds
            }.use { client ->
                val room = client.join("counter", "silent-${UUID.randomUUID()}", create = true)
                val one = json("amount" to 1)
                assertEquals(1, room.request<_, Int>("add", one))

                network.loseConnections()
                val states = CopyOnWriteArrayList<ClientState>()
                val back = CompletableDeferred<Unit>()
                client.onStateChange {
                    states.add(it)
                    if (it == ClientState.CONNECTED) back.complete(Unit)
                }
                val waited = TimeSource.Monotonic.markNow()
                client.resume()
                val inFlight = async { room.request<_, Int>("add", one) }
                back.await()
                assertTrue(waited.elapsedNow() in 2900.milliseconds..5.seconds, "${waited.elapsedNow()}")
                assertEquals(listOf(ClientState.RECONNECTING, ClientState.CONNECTED), states)
                assertEquals(2, inFlight.await())
                assertEquals(2, network.opened.get())
                while (network.closed.get() < 1) delay(20)
            }
        }
    }

    private fun request(
        url: String = TestHost.url,
        onMessage: (ByteArray) -> Unit = {},
        onClosed: (Int?) -> Unit = {},
    ) = TransportRequest(
        URI(url),
        clientId = UUID.randomUUID().toString().replace("-", ""),
        keepAliveSeconds = 60,
        connectTimeout = 5_000,
        largestPacket = 1_048_576,
        onMessage = { _, payload -> onMessage(payload) },
        onClosed = { _, reason -> onClosed(reason) },
    )

    private suspend fun until(what: String, condition: () -> Boolean) {
        withTimeoutOrNull(10.seconds) {
            while (!condition()) delay(5)
        } ?: fail<Unit>("Timed out waiting for: $what")
    }

    /** The connection with this number, once it has sent its CONNECT. */
    private suspend fun PlayedServer.arrived(number: Int): PlayedConnection {
        until("connection $number") { connections.getOrNull(number - 1)?.packets?.isNotEmpty() == true }
        return connections[number - 1]
    }

    /** Accepts a connection and its subscription to the inbox. */
    private suspend fun PlayedConnection.accept() {
        send(0x20, 3, 0, 0, 0)
        until("the subscription") { packets.size > 1 }
        send(0x90, 4, packets[1][2].toInt(), packets[1][3].toInt(), 0, 0)
    }

    /** A message of this many bytes in all, for a topic "a", at QoS 1 with packet id 9. */
    private fun message(size: Int): ByteArray {
        val length = size - 4
        val start = listOf(0x32, length and 0x7f or 0x80, (length shr 7) and 0x7f or 0x80, length shr 14, 0, 1, 0x61, 0, 9, 0)
        return start.map(Int::toByte).toByteArray().copyOf(size)
    }

    private fun ByteArray.holds(vararg bytes: Int) =
        toList().windowed(bytes.size).any { it == bytes.map(Int::toByte) }

    @Test
    fun `C42 the largest message is announced, and a larger one ends the connection as soon as its length is there`() =
        live {
            PlayedServer().use { server ->
                val connecting = async {
                    GrainWireClient.connect(server.url) {
                        reconnectDelay = 10.milliseconds
                        maxIncomingMessageBytes = 20_000
                    }
                }
                val first = server.arrived(1)
                // The Maximum Packet Size property of the CONNECT.
                assertTrue(first.packets[0].holds(0x27, 0, 0, 0x4e, 0x20))
                first.accept()
                connecting.await().use { client ->
                    val states = CopyOnWriteArrayList<ClientState>()
                    client.onStateChange(states::add)

                    // One of exactly that size, in two parts, which the client acknowledges.
                    val exact = message(20_000)
                    first.send(exact.copyOf(7_000))
                    first.send(exact.copyOfRange(7_000, 20_000))
                    until("the acknowledgement") { first.packets.any { it[0].toInt() == 0x40 && it[3].toInt() == 9 } }

                    // Of a larger one only the start arrives.
                    first.send(message(20_001).copyOf(10))
                    server.arrived(2).accept()
                    until("the new connection") { states.size == 2 }
                    assertEquals(listOf(ClientState.RECONNECTING, ClientState.CONNECTED), states)
                    until("the end of the first connection") { first.ended }
                }
            }
        }

    @Test
    fun `C42 a server that goes over the largest message at once cannot be connected to`() = live {
        PlayedServer().use { server ->
            val connecting = async {
                runCatching { GrainWireClient.connect(server.url) { maxIncomingMessageBytes = 20_000 } }
            }
            server.arrived(1).send(message(20_001).copyOf(10))
            val error = connecting.await().exceptionOrNull()
            assertTrue(error is ConnectException, "$error")
            assertTrue("maximum packet size" in error!!.message!!, error.message)
        }
    }

    @Test
    fun `messages count as waiting for the network until the server acknowledges them`() = live {
        PlayedServer().use { server ->
            val connection = HiveMqTransport.create(request(server.url))
            val opening = async { connection.open("alice", null) }
            val played = server.arrived(1)
            played.send(0x20, 3, 0, 0, 0)
            opening.await()
            repeat(2) { connection.publish("a", "{}".toByteArray(), 1) }
            until("both messages") { played.packets.size == 3 }
            assertEquals(2, connection.unacknowledged)
            val sent = played.packets[1]
            played.send(0x40, 2, sent[5].toInt(), sent[6].toInt())
            until("the acknowledgement of one") { connection.unacknowledged == 1 }
            connection.close()
        }
    }

    @Test
    fun `the reason the server gives for closing arrives, once`() = live {
        val closed = CopyOnWriteArrayList<Int?>()
        val request = request(onClosed = closed::add)
        val connection = HiveMqTransport.create(request)
        val accepted = connection.open("alice", "expires-in-ms:700")
        assertEquals(listOf("1"), accepted.properties["gw-protocol"])
        assertEquals(listOf("alice"), accepted.properties["gw-player"])
        assertEquals(2, accepted.maximumQos)
        connection.subscribe("clients/${request.clientId}/inbox", 0)
        withTimeout(500.milliseconds) { connection.probe() }
        while (closed.isEmpty()) delay(20)
        delay(200)
        assertEquals(listOf<Int?>(0xa0), closed)
    }

    @Test
    fun `a connection that is closed says nothing more, also when it was still being made`() = live {
        val closed = AtomicInteger()
        val connection = HiveMqTransport.create(request(onClosed = { closed.incrementAndGet() }))
        connection.open("alice", null)
        connection.close()
        connection.publish("rooms/counter/x/cmd/add", ByteArray(0), 1) // goes nowhere, and does no harm

        val attempts = List(20) { index ->
            HiveMqTransport.create(request(onClosed = { closed.incrementAndGet() })).also { attempt ->
                launch { runCatching { attempt.open("alice", null) } }
                delay(index.milliseconds)
                attempt.close()
            }
        }
        assertEquals(20, attempts.size)
        delay(500)
        assertEquals(0, closed.get())
    }

    @Test
    fun `the query of the address reaches the server, and a subscription the server refuses fails`() = live {
        // Asked for in the address, as a client of a later protocol version would.
        val connection = HiveMqTransport.create(request("${TestHost.url}?gw-format=msgpack"))
        val accepted = connection.open("alice", null)
        assertEquals(listOf("msgpack"), accepted.properties["gw-format"])
        val refused = runCatching { connection.subscribe("clients/somebody-else/inbox", 0) }.exceptionOrNull()
        assertTrue(refused is ConnectException, "$refused")
        connection.close()
    }
}
