package dev.grainwire.internal

import dev.grainwire.GrainWireOptions
import kotlinx.coroutines.CoroutineDispatcher
import java.net.URI
import kotlin.time.Duration
import kotlin.time.Duration.Companion.minutes

/** The options of a client, checked. Times are in milliseconds. */
internal class Settings(url: String, options: GrainWireOptions) {
    val url: URI = URI(url)
    val token: (suspend () -> String?)? = options.token
    val username: String = options.username
    val clientId: String = options.clientId ?: newId()
    val syncInterval = positive(options.syncInterval, "syncInterval")
    val gapWait = positive(options.gapWait, "gapWait")
    val requestTimeout = patience(options.requestTimeout, "requestTimeout")
    val retryInterval = positive(options.retryInterval, "retryInterval")
    val reconnectDelay = positive(options.reconnectDelay, "reconnectDelay")
    val maxReconnectDelay = positive(options.maxReconnectDelay, "maxReconnectDelay")
    val connectTimeout = positive(options.connectTimeout, "connectTimeout")
    val maxIncomingMessageBytes = options.maxIncomingMessageBytes

    /**
     * The most bytes that may wait for the app, and in each room for a missing event: a few of the largest messages, so that
     * one of them never fills it alone.
     */
    val maxWaitingBytes = 16L * maxIncomingMessageBytes
    val commandQos = options.commandQos
    val inboxQos = options.inboxQos
    val handlerDispatcher: CoroutineDispatcher = AppDispatcher(options.handlerDispatcher)
    val maxPendingHandlerCalls = options.maxPendingHandlerCalls
    val handlerError = options.handlerError
    val json = options.json

    init {
        val scheme = this.url.scheme?.lowercase()
        require((scheme == "ws" || scheme == "wss") && !this.url.host.isNullOrEmpty()) {
            "url must be a ws:// or wss:// address, not $url"
        }
        require(maxIncomingMessageBytes in 4_096..268_435_460) {
            "maxIncomingMessageBytes must be 4096 to 268435460, not $maxIncomingMessageBytes"
        }
        require(commandQos in 1..2) { "commandQos must be 1 or 2, not $commandQos" }
        require(inboxQos in 0..2) { "inboxQos must be 0, 1 or 2, not $inboxQos" }
        require(maxPendingHandlerCalls > 0) { "maxPendingHandlerCalls must be positive, not $maxPendingHandlerCalls" }
    }
}

/**
 * How long a request may wait for its reply. It is sent again until then, and the server remembers a command id for 10
 * minutes: a command that is sent again later than that would run a second time.
 */
internal fun patience(value: Duration, name: String): Long {
    require(value <= 5.minutes) { "$name must be 5 minutes or less, not $value" }
    return positive(value, name)
}

internal fun positive(value: Duration, name: String): Long {
    require(value.inWholeMilliseconds > 0) { "$name must be a millisecond or more, not $value" }
    return value.inWholeMilliseconds
}
