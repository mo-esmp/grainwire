package dev.grainwire.internal

import com.hivemq.client.mqtt.MqttClient
import com.hivemq.client.mqtt.MqttGlobalPublishFilter
import com.hivemq.client.mqtt.datatypes.MqttQos
import com.hivemq.client.mqtt.lifecycle.MqttClientDisconnectedContext
import com.hivemq.client.mqtt.lifecycle.MqttDisconnectSource
import com.hivemq.client.mqtt.mqtt5.Mqtt5AsyncClient
import com.hivemq.client.mqtt.mqtt5.exceptions.Mqtt5ConnAckException
import com.hivemq.client.mqtt.mqtt5.exceptions.Mqtt5DisconnectException
import com.hivemq.client.mqtt.mqtt5.message.connect.connack.Mqtt5ConnAck
import dev.grainwire.ConnectException
import io.reactivex.schedulers.Schedulers
import kotlinx.coroutines.suspendCancellableCoroutine
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CompletionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Opens connections with the HiveMQ MQTT client. */
internal object HiveMqTransport : Transport {
    override fun create(request: TransportRequest): TransportConnection = HiveMqConnection(request)
}

private class HiveMqConnection(private val request: TransportRequest) : TransportConnection {
    private enum class State { OPENING, OPEN, ENDED }

    private val state = AtomicReference(State.OPENING)
    private val sending = AtomicInteger()
    private var inboxQos = MqttQos.AT_MOST_ONCE
    private var inbox = ""

    private val client: Mqtt5AsyncClient = MqttClient.builder()
        .useMqttVersion5()
        .identifier(request.clientId)
        .transportConfig()
        .serverHost(request.url.host.removeSurrounding("[", "]"))
        .serverPort(if (request.url.port >= 0) request.url.port else if (isSecure) 443 else 80)
        .socketConnectTimeout(request.connectTimeout, TimeUnit.MILLISECONDS)
        .mqttConnectTimeout(request.connectTimeout, TimeUnit.MILLISECONDS)
        .webSocketConfig()
        // The library adds the first slash, and encodes both parts.
        .serverPath(request.url.path.orEmpty().removePrefix("/"))
        .queryString(request.url.query.orEmpty())
        .subprotocol("mqtt")
        .applyWebSocketConfig()
        .run { if (isSecure) sslWithDefaultConfig() else this }
        .applyTransportConfig()
        // Everything arrives on the thread that reads the network, of which one is enough: the client hands it on.
        .executorConfig()
        .nettyThreads(1)
        .applicationScheduler(Schedulers.trampoline())
        .applyExecutorConfig()
        .addDisconnectedListener(::disconnected)
        .buildAsync()

    private val isSecure get() = request.url.scheme.equals("wss", ignoreCase = true)

    override suspend fun open(username: String, password: String?): Accepted {
        client.publishes(MqttGlobalPublishFilter.ALL) { message ->
            if (state.get() != State.ENDED) request.onMessage(this, message.payloadAsBytes)
        }
        val credentials = client.toAsync().connectWith()
            .cleanStart(true)
            .sessionExpiryInterval(0)
            .keepAlive(request.keepAliveSeconds)
            .restrictions()
            .maximumPacketSize(request.largestPacket)
            .applyRestrictions()
            .simpleAuth()
            .username(username)
            .run { if (password == null) this else password(password.encodeToByteArray()) }
            .applySimpleAuth()
        val answer = credentials.send().whenComplete { accepted, _ ->
            // Closed meanwhile: the library cannot give up an attempt, so the connection it made is ended here.
            if (accepted != null && !state.compareAndSet(State.OPENING, State.OPEN)) client.disconnect()
        }.await()
        return Accepted(
            answer.userProperties.asList().groupBy({ it.name.toString() }, { it.value.toString() }),
            answer.restrictions.maximumQos.code,
        )
    }

    override suspend fun subscribe(topic: String, qos: Int) {
        inbox = topic
        inboxQos = MqttQos.fromCode(qos)!!
        askForInbox()
    }

    override fun publish(topic: String, payload: ByteArray, qos: Int) {
        // Its future fails when the connection has ended: the client finds out from onClosed.
        sending.incrementAndGet()
        client.publishWith().topic(topic).qos(MqttQos.fromCode(qos)!!).payload(payload).send()
            .whenComplete { _, _ -> sending.decrementAndGet() }
    }

    override val unacknowledged: Int get() = sending.get()

    /** The library sends its keep-alive pings by itself only. Asking for the inbox again changes nothing and is answered. */
    override suspend fun probe() = askForInbox()

    private suspend fun askForInbox() {
        client.subscribeWith().topicFilter(inbox).qos(inboxQos).send().await()
    }

    override fun close() {
        // While the connection is being opened, open() ends it.
        if (state.getAndSet(State.ENDED) == State.OPEN) client.disconnect()
    }

    private fun disconnected(context: MqttClientDisconnectedContext) {
        if (!state.compareAndSet(State.OPEN, State.ENDED)) return
        val reason = (context.cause as? Mqtt5DisconnectException)?.takeIf { context.source == MqttDisconnectSource.SERVER }
        request.onClosed(this, reason?.mqttMessage?.reasonCode?.code)
    }
}

/**
 * Waits for the library's answer. A caller that is cancelled leaves the future alone: the library reports what happens to a
 * cancelled one as an uncaught exception, which ends an Android app.
 */
private suspend fun <T> CompletableFuture<T>.await(): T = suspendCancellableCoroutine { continuation ->
    whenComplete { value, error ->
        if (error == null) continuation.resume(value) else continuation.resumeWithException(connectException(error))
    }
}

private fun connectException(error: Throwable): ConnectException {
    val cause = if (error is CompletionException) error.cause ?: error else error
    val refusal = (cause as? Mqtt5ConnAckException)?.mqttMessage
        ?: return ConnectException("Could not connect: ${cause.message ?: cause}", cause = cause)
    val reason = refusal.reasonString.map { ": $it" }.orElse("")
    return ConnectException("The server refused the connection (${refusal.reasonCode})$reason.", refusal.reasonCode.code, cause)
}
