package dev.grainwire.internal

import java.net.URI

/** Makes connections. The only way the client reaches an MQTT library, so that the library can be replaced. */
internal fun interface Transport {
    /** A connection that is not open yet. */
    fun create(request: TransportRequest): TransportConnection
}

/**
 * What a connection needs to know.
 *
 * @property connectTimeout How long the network and the server may take to accept the connection, in milliseconds.
 * @property largestPacket The size of the largest MQTT packet to accept. The server is told, and a larger one ends the
 * connection.
 * @property onMessage Called with the payload of every message, one at a time and in order, on any thread. While it does
 * not return, nothing more is read from the network.
 * @property onClosed Called once when an open connection has ended without [TransportConnection.close], on any thread,
 * after the last message; with the reason code of the server's DISCONNECT, if it sent one.
 */
internal class TransportRequest(
    val url: URI,
    val clientId: String,
    val keepAliveSeconds: Int,
    val connectTimeout: Long,
    val largestPacket: Int,
    val onMessage: (TransportConnection, ByteArray) -> Unit,
    val onClosed: (TransportConnection, Int?) -> Unit,
)

/**
 * What the server said when it accepted a connection.
 *
 * @property properties The user properties. A name can come more than once.
 * @property maximumQos The highest QoS the server takes messages at.
 */
internal class Accepted(val properties: Map<String, List<String>>, val maximumQos: Int)

/** One connection to the server: never opened a second time. */
internal interface TransportConnection {
    /** Connects and logs in. Throws [dev.grainwire.ConnectException] when that fails, or when [close] is called. */
    suspend fun open(username: String, password: String?): Accepted

    /** Subscribes to a topic. Throws [dev.grainwire.ConnectException] when the server refuses. */
    suspend fun subscribe(topic: String, qos: Int)

    /** Sends a message. It is lost when the connection has ended. */
    fun publish(topic: String, payload: ByteArray, qos: Int)

    /** How many messages were sent that the server has not acknowledged yet. */
    val unacknowledged: Int

    /** Asks the server for a sign of life. Returns when it has answered; may never return when it does not. */
    suspend fun probe()

    /** Ends the connection. Nothing of it reaches the client afterwards. */
    fun close()
}
