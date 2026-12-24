package dev.grainwire

import dev.grainwire.internal.HiveMqTransport
import dev.grainwire.internal.TransportRequest
import dev.grainwire.support.Network
import dev.grainwire.support.TestHost
import dev.grainwire.support.json
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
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
        onMessage = { _, payload -> onMessage(payload) },
        onClosed = { _, reason -> onClosed(reason) },
    )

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
