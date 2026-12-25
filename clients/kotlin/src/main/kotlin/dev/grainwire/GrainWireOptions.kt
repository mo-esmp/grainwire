package dev.grainwire

import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.serialization.json.Json
import kotlin.time.Duration
import kotlin.time.Duration.Companion.milliseconds
import kotlin.time.Duration.Companion.seconds

/** How a client connects and behaves. See [GrainWireClient.connect]. A client that is connected keeps what it was given. */
public class GrainWireOptions {
    internal var token: (suspend () -> String?)? = null
        private set
    internal var userChannel: (UserChannel.() -> Unit)? = null
        private set
    internal var handlerError: (Throwable) -> Unit = { error ->
        val thread = Thread.currentThread()
        thread.uncaughtExceptionHandler.uncaughtException(thread, error)
    }
        private set

    /** The MQTT user name. What it means is up to the server's authenticator. */
    public var username: String = "token"

    /** The MQTT client id. A random one when it is null. */
    public var clientId: String? = null

    /** A room that has been silent this long is checked against the server. */
    public var syncInterval: Duration = 15.seconds

    /** How long to wait for a missing event before asking for a snapshot. */
    public var gapWait: Duration = 250.milliseconds

    /**
     * How long `request()` waits for a reply before it fails with [OutcomeUnknownException]: 5 minutes at most, since it is
     * sent again until then, and the server remembers a command for 10 minutes only.
     */
    public var requestTimeout: Duration = 15.seconds

    /** How often a request without a reply is sent again, with the same command id. */
    public var retryInterval: Duration = 3.seconds

    /**
     * The wait before the first try to reconnect. It doubles with every try, up to [maxReconnectDelay], and starts again
     * once a connection has lasted as long as [maxReconnectDelay], or when the server closed it because its token expired.
     */
    public var reconnectDelay: Duration = 500.milliseconds

    /** The longest wait between two tries to reconnect. */
    public var maxReconnectDelay: Duration = 15.seconds

    /** How long one attempt to connect may take, the [token] included. */
    public var connectTimeout: Duration = 10.seconds

    /**
     * The MQTT quality of service requests are published with, 1 or 2. A level holds inside one connection only: a higher
     * one costs more packets and adds no guarantee across reconnects, which come from command ids and sequence numbers.
     */
    public var commandQos: Int = 1

    /** The highest MQTT quality of service the server may deliver at, 0 to 2. See [commandQos]. */
    public var inboxQos: Int = 0

    /**
     * The largest MQTT packet the client accepts, which bounds the largest snapshot, event or reply: 4,096 to 268,435,460
     * bytes. The server is told the limit. A larger packet ends the connection, and the client reconnects. The messages that
     * wait for a slow app have 16 times as many bytes at most, and so have the events of a room that wait for a missing one.
     */
    public var maxIncomingMessageBytes: Int = 1_048_576

    /**
     * Where the app's handlers run, one at a time and in order: `Dispatchers.Main` in an Android app that changes its
     * screen in them. An `Executor` becomes a dispatcher with `asCoroutineDispatcher()`. A dispatcher that would run them at
     * once, on the thread that hands them over, does not hold up the client: they run on background threads then.
     */
    public var handlerDispatcher: CoroutineDispatcher = Dispatchers.Default

    /**
     * How many handler calls may wait for the app. Once this many wait, a room skips ahead: it calls no handlers for its
     * events until the app has caught up, and then carries on from a fresh snapshot, as after a reconnect. Events the room
     * keeps are not lost: they are replayed before that snapshot.
     */
    public var maxPendingHandlerCalls: Int = 1000

    /** How the data of events, views and requests is converted. Fields the app's classes do not have are ignored. */
    public var json: Json = Json { ignoreUnknownKeys = true }

    /**
     * Sets what returns the access token, which is sent as the MQTT password. It is called again before every reconnect,
     * on a thread that may be blocked. What it throws ends `connect`; before a reconnect, it leads to another try later.
     */
    public fun token(provider: suspend () -> String?) {
        token = provider
    }

    /**
     * Adds the handlers of the [user channel][GrainWireClient.user] before the client connects. [handlers] is called once,
     * whether or not the server offers the channel. The notices of the channel's first join, those kept for the user while
     * nothing was open, reach only handlers added here.
     */
    public fun onUserChannel(handlers: UserChannel.() -> Unit) {
        userChannel = handlers
    }

    /**
     * Sets what is called when a handler throws, or when an event's data does not fit the type a handler asks for. The
     * client carries on with the next handler. Without this, the exception goes to the thread's uncaught exception
     * handler: Android ends the app, and elsewhere it is printed.
     */
    public fun onHandlerError(handler: (Throwable) -> Unit) {
        handlerError = handler
    }
}
