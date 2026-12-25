package dev.grainwire

import dev.grainwire.internal.AppDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.future.future
import kotlinx.coroutines.runInterruptible
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import java.util.concurrent.Callable
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executor
import java.util.function.Consumer
import kotlin.time.Duration.Companion.milliseconds

/**
 * The client for apps written in Java: a [GrainWireClient] whose calls return futures. Get one with [connect] or [builder].
 *
 * ```java
 * GrainWireAsyncClient.builder("wss://example.com/mqtt")
 *     .token(() -> fetchToken())
 *     .converter(new GsonConverter())
 *     .connect()
 *     .thenCompose(client -> client.join("chess", gameId, new JoinRequest().create(true)))
 *     .thenAccept(room -> room.on("moved", Move.class, (move, meta) -> apply(move)));
 * ```
 *
 * Every member may be used from any thread. All of the app's code runs where [Builder.handlerExecutor] says: listeners are
 * called there one at a time, and futures are completed there. So do not wait for a future there, with `get()`: it would
 * never be completed. Cancelling a future stops waiting for its request; the server may still process it.
 *
 * Futures fail with the exceptions of [GrainWireException], as [GrainWireClient] and [Room] describe them.
 */
public class GrainWireAsyncClient private constructor(
    private val client: GrainWireClient,
    internal val codec: Codec,
) : AutoCloseable {
    /** The MQTT client id. */
    public val clientId: String get() = client.clientId

    /** Whether the client has a connection. */
    public val state: ClientState get() = client.state

    /** The player id the server took from the credentials. */
    public val playerId: String? get() = client.playerId

    /** This user's channel; null when the server of the current connection does not offer one. See [UserChannel]. */
    public val user: AsyncUserChannel? get() = client.user?.let { AsyncUserChannel(it, codec) }

    /** Calls [listener] whenever [state] changes. Close the result to remove it. */
    public fun onStateChange(listener: Consumer<ClientState>): Registration =
        registration(client.onStateChange(listener::accept))

    /**
     * Joins a room that exists. The future is completed once the first snapshot has been processed. Joining a room this
     * client is already in gives the same room.
     */
    public fun join(type: String, id: String): CompletableFuture<AsyncRoom> = join(type, id, JoinRequest())

    /** Joins a room, and creates it when [request] says so. See [GrainWireClient.join]. */
    public fun join(type: String, id: String, request: JoinRequest): CompletableFuture<AsyncRoom> {
        val create = request.create
        val options = request.options
        val data = request.data
        val listeners = request.listeners
        return codec.scope.future {
            val room = client.join(type, id, create, options?.invoke(codec), data?.invoke(codec)) {
                listeners?.accept(AsyncRoom(this, codec))
            }
            AsyncRoom(room, codec)
        }
    }

    /** Closes the connection and stops all timers until [resume]. See [GrainWireClient.pause]. */
    public fun pause(): Unit = client.pause()

    /** Connects again after [pause], or checks the connection that is there. See [GrainWireClient.resume]. */
    public fun resume(): Unit = client.resume()

    /** Closes the connection for good. It does not wait: [state] changes a moment later. See [GrainWireClient.close]. */
    override fun close(): Unit = client.close()

    /**
     * How a client connects and behaves. The defaults are those of [GrainWireOptions], where each option is described.
     */
    public class Builder internal constructor(private val url: String) {
        private val options = GrainWireOptions()
        private var converter: JsonConverter? = null
        private var userChannel: Consumer<AsyncUserChannel>? = null

        /**
         * What returns the access token, which is sent as the MQTT password; it may return null. It is called again before
         * every reconnect, on a thread that it may block, and which is interrupted when the token is no longer wanted.
         */
        public fun token(provider: Callable<String?>): Builder =
            apply { options.token { runInterruptible { provider.call() } } }

        /** The MQTT user name. What it means is up to the server's authenticator. */
        public fun username(username: String): Builder = apply { options.username = username }

        /** The MQTT client id. A random one when it is not set. */
        public fun clientId(clientId: String): Builder = apply { options.clientId = clientId }

        /** Converts between the app's classes and JSON. Without it, the methods for JSON text can be used. */
        public fun converter(converter: JsonConverter): Builder = apply { this.converter = converter }

        /**
         * Where listeners are called and futures are completed: on Android `context.getMainExecutor()` (from API level 28),
         * or `new Handler(Looper.getMainLooper())::post`. Listeners are called one at a time and in order. An executor that
         * runs what it is given at once, such as `Runnable::run`, does not hold up the client: its work runs on background
         * threads.
         */
        public fun handlerExecutor(executor: Executor): Builder =
            apply { options.handlerDispatcher = executor.asCoroutineDispatcher() }

        /** See [GrainWireOptions.onUserChannel]: [listeners] is given the user channel before the client connects. */
        public fun onUserChannel(listeners: Consumer<AsyncUserChannel>): Builder = apply { userChannel = listeners }

        /** See [GrainWireOptions.onHandlerError]. */
        public fun onHandlerError(listener: Consumer<Throwable>): Builder =
            apply { options.onHandlerError(listener::accept) }

        /** See [GrainWireOptions.syncInterval]. */
        public fun syncIntervalMillis(millis: Long): Builder = apply { options.syncInterval = millis.milliseconds }

        /** See [GrainWireOptions.gapWait]. */
        public fun gapWaitMillis(millis: Long): Builder = apply { options.gapWait = millis.milliseconds }

        /** See [GrainWireOptions.requestTimeout]. */
        public fun requestTimeoutMillis(millis: Long): Builder = apply { options.requestTimeout = millis.milliseconds }

        /** See [GrainWireOptions.retryInterval]. */
        public fun retryIntervalMillis(millis: Long): Builder = apply { options.retryInterval = millis.milliseconds }

        /** See [GrainWireOptions.reconnectDelay]. */
        public fun reconnectDelayMillis(millis: Long): Builder = apply { options.reconnectDelay = millis.milliseconds }

        /** See [GrainWireOptions.maxReconnectDelay]. */
        public fun maxReconnectDelayMillis(millis: Long): Builder =
            apply { options.maxReconnectDelay = millis.milliseconds }

        /** See [GrainWireOptions.connectTimeout]. */
        public fun connectTimeoutMillis(millis: Long): Builder = apply { options.connectTimeout = millis.milliseconds }

        /** See [GrainWireOptions.maxIncomingMessageBytes]. */
        public fun maxIncomingMessageBytes(bytes: Int): Builder = apply { options.maxIncomingMessageBytes = bytes }

        /** See [GrainWireOptions.commandQos]. */
        public fun commandQos(qos: Int): Builder = apply { options.commandQos = qos }

        /** See [GrainWireOptions.inboxQos]. */
        public fun inboxQos(qos: Int): Builder = apply { options.inboxQos = qos }

        /** See [GrainWireOptions.maxPendingHandlerCalls]. */
        public fun maxPendingHandlerCalls(calls: Int): Builder = apply { options.maxPendingHandlerCalls = calls }

        /** Connects. See [GrainWireClient.connect] for when the future is completed and what it fails with. */
        public fun connect(): CompletableFuture<GrainWireAsyncClient> {
            // A call that fails ends its own future only.
            val codec = Codec(converter, CoroutineScope(SupervisorJob() + AppDispatcher(options.handlerDispatcher)))
            userChannel?.let { listeners -> options.onUserChannel { listeners.accept(AsyncUserChannel(this, codec)) } }
            return codec.scope.future { GrainWireAsyncClient(GrainWireClient.connect(url, options), codec) }
        }
    }

    public companion object {
        /** Connects with the defaults of every option. [builder] is for the others. */
        @JvmStatic
        public fun connect(url: String): CompletableFuture<GrainWireAsyncClient> = builder(url).connect()

        /** Starts to configure a client for a gateway, for example `wss://example.com/mqtt`. */
        @JvmStatic
        public fun builder(url: String): Builder = Builder(url)
    }
}

/** How to join a room; see [GrainWireClient.join]. */
public class JoinRequest {
    internal var create = false
        private set
    internal var options: ((Codec) -> JsonElement)? = null
        private set
    internal var data: ((Codec) -> JsonElement)? = null
        private set
    internal var listeners: Consumer<AsyncRoom>? = null
        private set

    /** Whether to create the room when it does not exist. */
    public fun create(create: Boolean): JoinRequest = apply { this.create = create }

    /** The room's settings, used only when the room is created. The client's [JsonConverter] converts them. */
    public fun options(options: Any): JoinRequest = apply { this.options = { it.write(options) } }

    /** Like [options], as JSON text. */
    public fun optionsJson(json: String): JoinRequest = apply { options = { Json.parseToJsonElement(json) } }

    /**
     * What the app sends with the join, such as a role or an invite code. It is sent again when the client joins again after
     * a reconnect. The client's [JsonConverter] converts it.
     */
    public fun data(data: Any): JoinRequest = apply { this.data = { it.write(data) } }

    /** Like [data], as JSON text. */
    public fun dataJson(json: String): JoinRequest = apply { data = { Json.parseToJsonElement(json) } }

    /**
     * Adds the room's listeners before the join is sent. Listeners that are added later, to the room the future gives, miss
     * the events that arrive in between.
     */
    public fun listeners(listeners: Consumer<AsyncRoom>): JoinRequest = apply { this.listeners = listeners }
}

/** What the parts of the Java client share: how values are converted, and where its futures are completed. */
internal class Codec(private val converter: JsonConverter?, val scope: CoroutineScope) {
    fun requireConverter(): JsonConverter = checkNotNull(converter) {
        "Set a converter with GrainWireAsyncClient.builder(url).converter(...), or use the methods for JSON text."
    }

    fun write(value: Any): JsonElement = Json.parseToJsonElement(requireConverter().toJson(value))

    fun <T : Any> read(data: JsonElement, type: Class<T>): T? = requireConverter().fromJson(data.toString(), type)

    /** A future for a call whose result says nothing. */
    fun done(call: suspend () -> Unit): CompletableFuture<Void?> = scope.future {
        call()
        null
    }
}

internal fun registration(added: AutoCloseable) = Registration { added.close() }
