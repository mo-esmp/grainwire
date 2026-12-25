package dev.grainwire

import dev.grainwire.internal.Accepted
import dev.grainwire.internal.Clock
import dev.grainwire.internal.Handler
import dev.grainwire.internal.HandlerQueue
import dev.grainwire.internal.HiveMqTransport
import dev.grainwire.internal.JoinOperation
import dev.grainwire.internal.Lane
import dev.grainwire.internal.MAX_PENDING
import dev.grainwire.internal.MAX_UNSENT
import dev.grainwire.internal.PLAYER_PROPERTY
import dev.grainwire.internal.PROTOCOL_PROPERTY
import dev.grainwire.internal.PROTOCOL_VERSION
import dev.grainwire.internal.PendingRequest
import dev.grainwire.internal.ReplyMessage
import dev.grainwire.internal.RequestKind
import dev.grainwire.internal.Settings
import dev.grainwire.internal.SystemClock
import dev.grainwire.internal.Transport
import dev.grainwire.internal.TransportConnection
import dev.grainwire.internal.TransportRequest
import dev.grainwire.internal.USER_CHANNEL_ID
import dev.grainwire.internal.USER_CHANNEL_PROPERTY
import dev.grainwire.internal.USER_CHANNEL_TYPE
import dev.grainwire.internal.inboxTopic
import dev.grainwire.internal.newId
import dev.grainwire.internal.readMessage
import dev.grainwire.internal.requireName
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObjectBuilder
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import java.util.concurrent.Semaphore
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToLong
import kotlin.random.Random

/**
 * A client with a connection to a GrainWire gateway. Get one with [connect].
 *
 * Every member may be used from any thread. The app's handlers are called one at a time, where
 * [GrainWireOptions.handlerDispatcher] says.
 */
public class GrainWireClient internal constructor(
    internal val settings: Settings,
    private val transport: Transport,
    laneDispatcher: CoroutineDispatcher,
    private val tokenDispatcher: CoroutineDispatcher,
    internal val clock: Clock,
    private val jitter: () -> Double,
) : AutoCloseable {
    /** The MQTT client id. */
    public val clientId: String = settings.clientId

    /** Whether the client has a connection. */
    @Volatile
    public var state: ClientState = ClientState.DISCONNECTED
        private set

    /** The player id the server took from the credentials. */
    @Volatile
    public var playerId: String? = null
        private set

    /**
     * This user's channel: notices the server sends the user outside any room. Null when the server of the current
     * connection does not offer one; the channel and its handlers stay, and come back with a connection to a server that
     * offers it. The client joins it as part of every such connection. Handlers added here miss the notices of the first
     * join; add them in [GrainWireOptions.onUserChannel] to get those too.
     */
    public val user: UserChannel? get() = userChannel.takeIf { userChannelOffered }

    internal val lane = Lane(laneDispatcher)
    internal val handlers = HandlerQueue(
        settings.maxPendingHandlerCalls,
        settings.maxWaitingBytes,
        settings.handlerDispatcher,
        settings.handlerError,
        onCaughtUp = { lane.post { rooms.values.toList().forEach(Room::handlersCaughtUp) } },
    )

    /** Whether the server of the current connection offers a user channel. */
    @Volatile
    internal var userChannelOffered = false
        private set

    /**
     * The messages that have arrived and wait for the lane. When they have taken this many places, nothing more is read from
     * the network until the lane has caught up; none of the app's code runs there, so that is soon. A large message takes
     * more than one place, so that all of them together have [Settings.maxWaitingBytes] at most.
     */
    private val arriving = Semaphore(MAX_ARRIVING)

    // Everything below belongs to the lane, and so do the internal and private functions unless they say otherwise.
    private val rooms = LinkedHashMap<String, Room>()
    private val joining = HashMap<String, JoinOperation>()
    private val pending = LinkedHashMap<String, PendingRequest>()
    private val stateHandlers = ArrayList<Handler<(ClientState) -> Unit>>()
    private var pendingCommands = 0
    private var connection: TransportConnection? = null

    /** Completed when the first connection is ready, or cannot be made. Null once that is over. */
    private var starting: CompletableDeferred<Unit>? = null

    /** The attempt to connect that is under way; null when there is none. */
    private var attempt: Job? = null
    private var attemptStartedAt = 0L

    /** The wait before the next attempt; null when there is none. */
    private var reconnectTimer: Job? = null
    private var reconnectDelay = settings.reconnectDelay

    /** When the current connection was made; null while there is none. */
    private var connectedAt: Long? = null
    private var checking = false

    /** The one timer for everything that waits (requests, rooms), and the moment it is set for. */
    private var wakeTimer: Job? = null
    private var wakeAt = 0L

    /** The highest QoS the server of the current connection takes. */
    private var serverMaxQos = 2

    /**
     * The user channel. It exists from the start, so that the app can add its handlers before the first connection; it is
     * in [rooms] from the first connection whose server offers it.
     */
    private val userRoom = Room(this, USER_CHANNEL_TYPE, USER_CHANNEL_ID, joinData = null, permanent = true)
    internal val userChannel = UserChannel(userRoom)

    /** Calls [handler] whenever [state] changes. Close the result to remove the handler. */
    public fun onStateChange(handler: (state: ClientState) -> Unit): AutoCloseable = addHandler(stateHandlers, handler)

    /**
     * Joins a room, and creates it when [create] is set and it does not exist. Returns once the first snapshot has been
     * processed, so the room has its `view`, `members` and `you`. Joining a room this client is already in returns the same
     * [Room]. A call for a room that another call is joining already waits for that join, which is made with everything the
     * first call asked for.
     *
     * [options] are the room's settings, used only when the room is created. [data] is what the app sends with the join,
     * such as a role or an invite code; it is sent again when the client joins again after a reconnect.
     *
     * [handlers] adds the room's handlers before the join is sent. Handlers that are added later, to the room this returns or
     * by a second call for the same room, may miss the events that arrive in between.
     *
     * Throws [RejectedException] when the room refuses, [RoomException] when it cannot be joined, and
     * [OutcomeUnknownException] when no reply arrived in time or no snapshot followed it: the player may then be a member of
     * the room, and joining again is safe. Throws [NotSentException] when the server does not take requests at the QoS of
     * [GrainWireOptions.commandQos], and [IllegalArgumentException] when [type] or [id] is not 1 to 128 characters of
     * `A-Z a-z 0-9 _ . ~ -`.
     */
    public suspend fun join(
        type: String,
        id: String,
        create: Boolean = false,
        options: JsonElement? = null,
        data: JsonElement? = null,
        handlers: Room.() -> Unit = {},
    ): Room {
        // Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
        requireName(type, "type")
        requireName(id, "id")
        val key = "$type/$id"
        val outcome = CompletableDeferred<Room>()
        try {
            val room = onLane<Room> { found ->
                val existing = rooms[key]
                val inFlight = joining[key]
                if (inFlight == null && existing != null) {
                    outcome.complete(existing)
                    found.complete(existing)
                } else {
                    if (inFlight == null && !isConnected) throw NotConnectedException()
                    inFlight?.waiters?.add(outcome)
                    val operation = inFlight ?: JoinOperation(Room(this, type, id, data), create, options, outcome).also {
                        joining[key] = it
                        rooms[key] = it.room
                    }
                    found.complete(operation.room)
                }
                null
            }

            // The app's code, so not on the lane. What it adds is there before what is posted next. The join waits for the
            // handlers of the call it is made for, however long they take to add, and not for those of the others.
            room.handlers()
            lane.post { joining[key]?.let { if (it.starter === outcome) startJoin(it) } }
            return outcome.await()
        } catch (error: Throwable) {
            lane.post { joining[key]?.let { abandonJoin(it, outcome) } }
            throw error
        }
    }

    /**
     * Closes the connection and stops all timers, for a time in which the app cannot or need not be connected: an Android
     * app that leaves the screen, say. Rooms, their handlers and their positions stay, and other members see this player as
     * reconnecting. Requests that wait for a reply keep waiting. Until [resume], new ones fail with [NotConnectedException].
     *
     * A player who stays away for longer than the room's grace period loses their seat.
     */
    public fun pause() {
        lane.post {
            if (state != ClientState.PAUSED && state != ClientState.DISCONNECTED) {
                dropConnection()
                stopTimers()
                changeState(ClientState.PAUSED)
            }
        }
    }

    /**
     * Connects again at once after [pause], with a new token, and joins every room again. A client that is waiting for its
     * next try to reconnect tries now.
     *
     * On a client with a connection it checks that connection: it compares its rooms with the server, and connects anew when
     * no answer comes within 3 seconds. So it is right to call this whenever the app comes back to the screen or the network
     * has changed, paused or not. The client does the same by itself when it notices that it was suspended.
     */
    public fun resume() {
        lane.post(::resumeNow)
    }

    /**
     * Closes the connection for good. Rooms stop receiving events. A request that was sent and has no reply yet fails with
     * [OutcomeUnknownException], everything else that waits with [NotConnectedException]. It does not wait: [state] changes
     * a moment later.
     */
    override fun close() {
        lane.post { closeNow(NotConnectedException()) }
    }

    // ---------------------------------------------------------------- the way onto the lane, from any thread

    /**
     * Runs [start] on the lane and waits until the deferred it is given is complete. What it throws is thrown here.
     *
     * @param start Returns what to run on the lane when the caller is cancelled before that; null when that is nothing.
     */
    internal suspend fun <T> onLane(start: (CompletableDeferred<T>) -> (() -> Unit)?): T {
        val outcome = CompletableDeferred<T>()
        var cancel: (() -> Unit)? = null
        lane.post {
            try {
                cancel = start(outcome)
            } catch (error: GrainWireException) {
                outcome.completeExceptionally(error)
            }
        }
        try {
            return outcome.await()
        } catch (error: CancellationException) {
            lane.post { cancel?.invoke() }
            throw error
        }
    }

    /**
     * Adds a handler to a list that belongs to the lane. [added] runs on the lane after that.
     *
     * @return Removes the handler when it is closed.
     */
    internal fun <F> addHandler(
        list: MutableList<Handler<F>>,
        function: F,
        added: (Handler<F>) -> Unit = {},
    ): AutoCloseable {
        val handler = Handler(function)
        lane.post {
            list.add(handler)
            added(handler)
        }
        return AutoCloseable {
            handler.removed = true
            lane.post { list.remove(handler) }
        }
    }

    // ---------------------------------------------------------------- used by Room

    internal val isConnected: Boolean get() = state == ClientState.CONNECTED

    internal fun forget(room: Room, reason: ClosedReason) {
        if (rooms[room.key] === room) rooms.remove(room.key)
        // Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to the
        // very command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were still
        // waiting to be sent.
        for (request in pending.values.toList()) {
            if (request.roomKey != room.key || request.kind == RequestKind.LEAVE) continue
            if (request.kind != RequestKind.COMMAND || !request.mayHaveArrived) fail(request, RoomClosedException(reason))
        }
    }

    /** Sends a request, and calls [done] once when it is over; that can be before this returns. */
    internal fun request(
        kind: RequestKind,
        roomKey: String,
        path: String,
        body: JsonObjectBuilder.() -> Unit,
        timeout: Long,
        done: (ReplyMessage?, GrainWireException?) -> Unit,
    ): PendingRequest {
        val cmd = newId()
        val now = clock.now()
        val payload = buildJsonObject {
            body()
            put("cmd", cmd)
        }.toString().encodeToByteArray()
        val request = PendingRequest(cmd, kind, roomKey, "rooms/$roomKey/$path", payload, now + timeout, now, done)
        val refusal = when {
            !isConnected && kind != RequestKind.JOIN -> NotConnectedException()
            kind == RequestKind.COMMAND && pendingCommands >= MAX_PENDING ->
                NotSentException("$MAX_PENDING requests are waiting for a reply already. This one was not sent.")
            else -> null
        }
        if (refusal != null) {
            done(null, refusal)
            return request
        }

        pending[cmd] = request
        if (kind == RequestKind.COMMAND) pendingCommands++
        wakeBy(request.deadline)
        // A command this connection will never take is not kept waiting: publishing it says so.
        if (!waitsForRoom(request) || neverSent() != null) publish(request)
        return request
    }

    /** Stops waiting for a request, which may have reached the server. */
    internal fun abandon(request: PendingRequest) = fail(request, OutcomeUnknownException(request.cmd))

    /** Fire and forget. */
    internal fun send(room: Room, path: String, body: JsonObjectBuilder.() -> Unit) {
        neverSent()?.let { throw it }

        // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
        if (!room.takesCommands) throw NotConnectedException("The room has not been joined again yet.")
        if (unacknowledged >= MAX_UNSENT) throw queueIsFull()
        val payload = buildJsonObject {
            body()
            put("cmd", newId())
            put("noreply", true)
        }.toString().encodeToByteArray()
        connection?.publish("rooms/${room.key}/$path", payload, settings.commandQos)
    }

    /**
     * Sends the commands that wait for a reply and were not sent on this connection yet, under their original command ids: all
     * of them, or only those of one room. Commands of a room that is not joined at the moment stay back (see [waitsForRoom]).
     */
    internal fun sendWaitingCommands(roomKey: String? = null) {
        if (!isConnected) return
        for (request in pending.values.toList()) {
            if (request.kind != RequestKind.COMMAND || request.sentOn === connection) continue
            if ((roomKey == null || request.roomKey == roomKey) && !waitsForRoom(request)) publish(request)
        }
    }

    /**
     * True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would only
     * bring back "not-joined"; it is sent once the room is back (see [Room.joined]). A command of a room that has closed has
     * no room to wait for and is sent, so that its own reply can still arrive.
     */
    private fun waitsForRoom(request: PendingRequest): Boolean =
        request.kind == RequestKind.COMMAND && rooms[request.roomKey]?.takesCommands == false

    // ---------------------------------------------------------------- joining

    private fun startJoin(operation: JoinOperation) {
        if (operation.started) return
        operation.started = true
        val room = operation.room
        if (!isConnected) return finishJoin(operation, NotConnectedException())

        // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
        // earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join
        // would end this membership, while the room here believes it is joined. The copy already sent is ahead of this join
        // and does no harm.
        for (request in pending.values.toList()) {
            if (request.kind == RequestKind.LEAVE && request.roomKey == room.key) abandon(request)
        }

        val body: JsonObjectBuilder.() -> Unit = {
            put("create", operation.create)
            operation.options?.let { put("options", it) }
            room.joinData?.let { put("data", it) }
        }
        request(RequestKind.JOIN, room.key, "sys/join", body, settings.requestTimeout) { reply, error ->
            val failure = if (reply == null) error else reply.result().exceptionOrNull() as GrainWireException?
            if (operation.over) return@request
            if (failure != null) return@request finishJoin(operation, failure)
            room.joined()

            // The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks
            // for one with a sync (see OrderingEngine.expectBaseline); this waits for whichever arrives.
            room.whenReady(reply?.cmd.orEmpty()) { finishJoin(operation, it) }
        }
    }

    private fun finishJoin(operation: JoinOperation, error: GrainWireException?) {
        if (operation.over) return
        operation.over = true
        val room = operation.room
        if (joining[room.key] === operation) joining.remove(room.key)
        if (error == null) {
            operation.waiters.forEach { it.complete(room) }
            return
        }

        if (rooms[room.key] === room) rooms.remove(room.key)
        val outcomeUnknown = error is OutcomeUnknownException && !room.isClosed
        room.close(ClosedInfo(ClosedReason.REMOVED), notify = false)

        // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed it. Stop
        // the room's events from coming here. A gateway that never saw the join answers "left" as well.
        if (outcomeUnknown && isConnected && operation.started) {
            request(RequestKind.LEAVE, room.key, "sys/leave", {}, LEAVE_TIMEOUT) { _, _ -> }
        }

        operation.waiters.forEach { it.completeExceptionally(error) }
    }

    /**
     * One who waited for a join waits no longer. When nobody else does, the join is given up. Otherwise it goes on as it was
     * asked for, also when it was not sent yet because the one who left was still adding handlers.
     */
    private fun abandonJoin(operation: JoinOperation, waiter: CompletableDeferred<Room>) {
        if (!operation.waiters.remove(waiter)) return
        if (operation.waiters.isEmpty()) {
            finishJoin(operation, OutcomeUnknownException(""))
        } else if (waiter === operation.starter) {
            startJoin(operation)
        }
    }

    // ---------------------------------------------------------------- connection

    /** Makes the first connection. Not on the lane. */
    internal suspend fun start() {
        val started = CompletableDeferred<Unit>()
        lane.post {
            starting = started
            attempt = lane.scope.launch {
                try {
                    val deadline = clock.now() + settings.connectTimeout
                    connected(withTimeoutOrNull(settings.connectTimeout) { establish() } ?: throw timedOut())

                    // The first connection is ready once the user channel's join is answered, so that a notice sent from then
                    // on reaches it. A join the server refuses ends the wait too: the channel tries again with its back-off.
                    val joined = CompletableDeferred<Unit>()
                    resumeRooms { joined.complete(Unit) }
                    withTimeoutOrNull(max(1, deadline - clock.now())) { joined.await() } ?: throw timedOut()
                    starting = null
                    started.complete(Unit)
                } catch (error: Throwable) {
                    currentCoroutineContext().ensureActive()
                    failStart(error)
                }
            }
        }
        try {
            started.await()
        } catch (error: Throwable) {
            close()
            throw error
        }
    }

    private fun timedOut() = ConnectException("Timed out while connecting.")

    private fun failStart(error: Throwable) {
        if (starting == null) return
        attempt = null // it is what runs here, and is not to cancel itself
        closeNow(error)
    }

    /**
     * Gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the inbox.
     */
    private suspend fun establish(): Accepted {
        val password = settings.token?.let { askForToken(it) }
        val connection = transport.create(
            TransportRequest(
                settings.url,
                clientId,
                KEEP_ALIVE_SECONDS,
                settings.connectTimeout,
                settings.maxIncomingMessageBytes,
                onMessage = ::messageArrived,
                onClosed = { connection, reasonCode -> lane.post { connectionEnded(connection, reasonCode) } },
            ),
        )
        this.connection = connection
        val accepted = connection.open(settings.username, password)

        // Nothing is sent or read in a protocol this client does not know. After a first connection the client keeps trying,
        // with its back-off: while servers are being updated, the next one may speak this version. A property can come more
        // than once: every value counts, whatever their order.
        val unknown = accepted.properties[PROTOCOL_PROPERTY]?.firstOrNull { it != PROTOCOL_VERSION }
        if (unknown != null) {
            throw ConnectException(
                "The server speaks version $unknown of the GrainWire protocol, and this client speaks version " +
                    "$PROTOCOL_VERSION.",
            )
        }

        connection.subscribe(inboxTopic(clientId), settings.inboxQos)
        return accepted
    }

    /** The app may block its thread for the token. One that is not wanted any more is left to itself, so that nothing waits. */
    private suspend fun askForToken(token: suspend () -> String?): String? {
        val asking = lane.scope.async(tokenDispatcher) { token() }
        try {
            return asking.await()
        } finally {
            asking.cancel()
        }
    }

    private fun connected(accepted: Accepted) {
        attempt = null
        playerId = accepted.properties[PLAYER_PROPERTY]?.first()
        userChannelOffered = USER_CHANNEL_PROPERTY in accepted.properties
        serverMaxQos = accepted.maximumQos

        // The back-off is not started again here: this connection has not shown yet that it lasts.
        connectedAt = clock.now()
        // From the first connection that offers it, the channel is one of the rooms the client follows.
        if (userChannelOffered) rooms[userRoom.key] = userRoom
        changeState(ClientState.CONNECTED)
    }

    /** The connection ended without the client asking for it. */
    private fun connectionEnded(connection: TransportConnection, reasonCode: Int?) {
        if (connection !== this.connection) return
        if (starting != null) return failStart(ConnectException("The connection ended while connecting.", reasonCode))
        if (!isConnected) {
            // Still being made: the attempt fails by itself, or finds that its connection is gone.
            this.connection = null
            return
        }

        lostConnection(startOver = reasonCode == TOKEN_EXPIRED)
        scheduleReconnect()
    }

    /**
     * Starts the back-off again only when the connection that just ended lasted at least `maxReconnectDelay`, or when
     * [startOver] says so: the server closed it because its token expired, a planned end, after which the client reconnects at
     * once with a token from the provider. A connection can be made and still be of no use: the server may end it as soon as a
     * room is joined again. Were the back-off started again on every connect, such a client would reconnect at the shortest
     * delay for ever. An attempt that never connected changes nothing here.
     */
    private fun lostConnection(startOver: Boolean) {
        val lasted = connectedAt?.let { clock.now() - it >= settings.maxReconnectDelay } == true
        val delay = if (startOver || lasted) settings.reconnectDelay else reconnectDelay
        dropConnection()
        reconnectDelay = delay
        changeState(ClientState.RECONNECTING)
    }

    /** Ends the connection and whatever was going to make a new one, and starts the back-off again. */
    private fun dropConnection() {
        val connection = connection
        this.connection = null
        connectedAt = null
        attempt?.cancel()
        attempt = null
        reconnectTimer?.cancel()
        reconnectTimer = null
        reconnectDelay = settings.reconnectDelay
        connection?.close()
    }

    private fun scheduleReconnect() {
        if (state != ClientState.RECONNECTING || reconnectTimer != null) return
        val wait = spread(reconnectDelay)
        reconnectDelay = min(reconnectDelay * 2, settings.maxReconnectDelay)
        reconnectTimer = lane.scope.launch {
            delay(wait)
            reconnectTimer = null
            reconnect()
        }
    }

    private fun reconnect() {
        attemptStartedAt = clock.now()
        attempt = lane.scope.launch {
            // Every attempt is a new connection, so nothing of the one before is sent on it. Commands are sent again by
            // resumeRooms alone, after the rejoin, once each.
            val accepted = try {
                withTimeoutOrNull(settings.connectTimeout) { establish() }
            } catch (_: Exception) {
                // Whatever went wrong, the token provider's own exceptions included: another try, a little later.
                currentCoroutineContext().ensureActive()
                null
            }
            if (accepted != null && connection != null) {
                connected(accepted)
                resumeRooms()
            } else {
                attempt = null
                val delay = reconnectDelay
                dropConnection()
                reconnectDelay = delay
                scheduleReconnect()
            }
        }
    }

    private fun resumeNow() {
        // Before anything is sent again: the time of a request may have run out while no timer ran.
        expire(clock.now())
        when (state) {
            ClientState.DISCONNECTED -> Unit
            ClientState.CONNECTED -> checkConnection()
            ClientState.PAUSED, ClientState.RECONNECTING -> {
                // An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
                if (attempt != null && clock.now() - attemptStartedAt < CHECK_TIMEOUT) return
                dropConnection()
                changeState(ClientState.RECONNECTING)
                reconnect()
                wakeBy(clock.now())
            }
        }
    }

    /**
     * After a (re)connect: joins every room again. Each sends what has no reply yet once it is back, with the original command
     * ids. When all have tried, the commands of rooms that are closed go out too, and [done] is called.
     */
    private fun resumeRooms(done: () -> Unit = {}) {
        // Joins that were on their way when the last connection ended; the others are made anew here. That of the user channel
        // is given up when this server does not offer one.
        for (request in pending.values.toList()) {
            if (request.kind != RequestKind.JOIN) continue
            if (!userChannelOffered && request.roomKey == userRoom.key) abandon(request) else publish(request)
        }

        val rejoining = rooms.values.filter { it.needsRejoin }
        var left = rejoining.size + 1
        val joined = {
            if (--left == 0) {
                sendWaitingCommands()
                done()
            }
        }
        for (room in rejoining) room.rejoin(joined)
        joined()
    }

    /**
     * Compares the rooms with the server, and connects anew when the server does not answer. For a connection that may have
     * died unnoticed.
     */
    private fun checkConnection() {
        val connection = connection
        if (checking || connection == null) return
        checking = true
        for (room in rooms.values.toList()) room.runSync()
        lane.scope.launch {
            val answered = try {
                withTimeoutOrNull(CHECK_TIMEOUT) { connection.probe() } != null
            } catch (_: ConnectException) {
                false
            } finally {
                checking = false
            }
            if (!answered && connection === this@GrainWireClient.connection && isConnected) {
                lostConnection(startOver = true)
                reconnect()
            }
        }
    }

    private fun changeState(state: ClientState) {
        if (this.state == state) return
        this.state = state
        if (state == ClientState.CONNECTED) {
            wakeBy(clock.now())
        } else {
            rooms.values.forEach(Room::disconnected)
            // A sync says nothing about the next connection, and must not end one that is made there.
            for (request in pending.values.toList()) {
                if (request.kind == RequestKind.SYNC) fail(request, NotConnectedException())
            }
        }

        for (handler in stateHandlers) handlers.add(handler) { it(state) }
    }

    /** @param error What the call that waits for the first connection fails with. */
    private fun closeNow(error: Throwable) {
        if (state == ClientState.DISCONNECTED && starting == null) return
        val started = starting
        starting = null
        dropConnection()
        stopTimers()
        for (request in pending.values.toList()) {
            // The server may have the command: "not sent" would invite the app to send it again under another id.
            val mayHaveRun = request.kind == RequestKind.COMMAND && request.mayHaveArrived
            if (mayHaveRun) abandon(request) else fail(request, NotConnectedException())
        }
        changeState(ClientState.DISCONNECTED)
        for (room in rooms.values.toList()) room.finishReadyWaiters(NotConnectedException())
        for (operation in joining.values.toList()) finishJoin(operation, NotConnectedException())
        started?.completeExceptionally(error)
        lane.scope.cancel()
    }

    // ---------------------------------------------------------------- time

    /**
     * Makes sure the client looks at what waits at [at] at the latest. The moment is rounded up to a tenth of a second, so
     * that things that wait for nearly the same moment wake the device once.
     */
    internal fun wakeBy(at: Long) {
        if (state == ClientState.PAUSED || (state == ClientState.DISCONNECTED && starting == null)) return
        val moment = (at + 99) / 100 * 100
        val now = clock.now()
        if (wakeTimer != null) {
            // Timers stand still while the device sleeps: one that is overdue says so when it fires, which may be long after
            // the app is back. This notices it as soon as the app does something.
            val overdue = now - wakeAt > SUSPENDED
            if (wakeAt <= moment && !overdue) return
            if (overdue) return setWakeTimer(0)
        }

        wakeAt = moment
        setWakeTimer(max(0, moment - now))
    }

    private fun setWakeTimer(wait: Long) {
        wakeTimer?.cancel()
        wakeTimer = lane.scope.launch {
            delay(wait)
            wakeTimer = null
            wake()
        }
    }

    private fun wake() {
        // A timer can fire a moment early by this clock.
        val now = max(clock.now(), wakeAt)
        if (now - wakeAt > SUSPENDED) resumeNow()
        tick(now)
        nextDeadline()?.let { wakeBy(max(it, now + 1)) }
    }

    /** Ends the requests whose time is up. */
    private fun expire(now: Long) {
        for (request in pending.values.toList()) if (now >= request.deadline) abandon(request)
    }

    private fun tick(now: Long) {
        expire(now)
        for (request in pending.values.toList()) {
            if (isConnected && now >= request.lastSentAt + settings.retryInterval && !waitsForRoom(request)) {
                publish(request)
            }
        }

        for (room in rooms.values.toList()) room.tick(now)
    }

    private fun nextDeadline(): Long? {
        var next: Long? = null
        fun consider(at: Long?) {
            if (at != null) next = min(at, next ?: at)
        }

        for (request in pending.values) {
            consider(request.deadline)
            if (isConnected && !waitsForRoom(request)) consider(request.lastSentAt + settings.retryInterval)
        }

        for (room in rooms.values) consider(room.nextDeadline())
        return next
    }

    private fun stopTimers() {
        wakeTimer?.cancel()
        wakeTimer = null
    }

    /** A delay with up to 25% more or less, so that many clients do not all return at once. */
    internal fun spread(delay: Long): Long = (delay * (0.75 + jitter() * 0.5)).roundToLong()

    // ---------------------------------------------------------------- messages

    private fun publish(request: PendingRequest) {
        if (!isConnected) return // it stays pending and is sent after the reconnect
        val now = clock.now()

        // Timers can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a command
        // that is sent again long after its time was up could run twice.
        if (now >= request.deadline) return abandon(request)
        request.lastSentAt = now
        val places = if (request.kind == RequestKind.COMMAND) MAX_UNSENT else 2 * MAX_UNSENT
        val notSent = neverSent() ?: if (unacknowledged >= places) queueIsFull() else null
        if (notSent == null) {
            connection?.publish(request.topic, request.payload, settings.commandQos)
            request.mayHaveArrived = true
            request.sentOn = connection
            wakeBy(request.lastSentAt + settings.retryInterval)
            return
        }

        // Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller now,
        // instead of sending in vain until the request times out. A request that may have arrived already still waits for its
        // reply or its deadline.
        if (!request.mayHaveArrived) fail(request, notSent)
    }

    private val unacknowledged get() = connection?.unacknowledged ?: 0

    private fun queueIsFull() =
        NotSentException("$MAX_UNSENT messages are waiting for the connection already. This one was not sent.")

    /**
     * The exception for a message this connection will never take: the server said in its CONNACK that it takes no message at
     * the QoS of `commandQos`. Publishing it all the same would only make the server close the connection.
     */
    internal fun neverSent(): NotSentException? {
        val qos = settings.commandQos
        if (qos <= serverMaxQos) return null
        return NotSentException(
            "The server does not take messages at MQTT QoS $qos, which commandQos asks for. The request was not sent.",
        )
    }

    /** Called where the transport reads from the network. */
    private fun messageArrived(connection: TransportConnection, payload: ByteArray) {
        val message = readMessage(payload) ?: return
        val places = 1 + (payload.size * MAX_ARRIVING.toLong() / settings.maxWaitingBytes).toInt()
        arriving.acquireUninterruptibly(places)
        lane.post {
            arriving.release(places)
            if (connection === this.connection) {
                if (message is ReplyMessage) receiveReply(message) else rooms[message.room]?.receive(message)
            }
        }
    }

    private fun receiveReply(reply: ReplyMessage) {
        val request = pending[reply.cmd] ?: return
        if (reply.status == ReplyMessage.ERROR && request.kind == RequestKind.COMMAND) {
            // The room could not be reached: the outcome is unknown, so keep the request and let it be sent again.
            if (reply.code == "unavailable") return

            // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send it
            // again. If the join fails for now, the room tries again later and sends its commands once it is back.
            val room = rooms[request.roomKey]
            if (reply.code == "not-joined" && room != null) {
                request.sentOn = null
                room.notJoined()
                return
            }
        }

        if (forgetRequest(request)) request.done(reply, null)
    }

    private fun fail(request: PendingRequest, error: GrainWireException) {
        if (forgetRequest(request)) request.done(null, error)
    }

    private fun forgetRequest(request: PendingRequest): Boolean {
        if (pending.remove(request.cmd) == null) return false
        if (request.kind == RequestKind.COMMAND) pendingCommands--
        return true
    }

    public companion object {
        /**
         * Connects to a GrainWire gateway. Returns once the connection is up and the inbox is subscribed, and, when the server
         * offers a user channel, once the channel's join is answered. Throws [ConnectException] when the server refuses, does
         * not answer within [GrainWireOptions.connectTimeout], or speaks another version of the protocol, and what the
         * token provider throws.
         *
         * @param url The gateway's WebSocket endpoint, for example `wss://example.com/mqtt`.
         * @param configure Sets the options, such as `token { fetchToken() }`.
         */
        public suspend fun connect(url: String, configure: GrainWireOptions.() -> Unit = {}): GrainWireClient =
            connect(url, GrainWireOptions().apply(configure))

        internal suspend fun connect(url: String, options: GrainWireOptions): GrainWireClient =
            connect(
                url,
                options,
                HiveMqTransport,
                laneDispatcher = Dispatchers.Default.limitedParallelism(1),
                tokenDispatcher = Dispatchers.IO,
                SystemClock(),
                jitter = Random::nextDouble,
            )

        /** Connects through any [transport]: the way in for the tests, which stand in for the server and the clock. */
        internal suspend fun connect(
            url: String,
            options: GrainWireOptions,
            transport: Transport,
            laneDispatcher: CoroutineDispatcher,
            tokenDispatcher: CoroutineDispatcher,
            clock: Clock,
            jitter: () -> Double,
        ): GrainWireClient {
            val settings = Settings(url, options)
            val client = GrainWireClient(settings, transport, laneDispatcher, tokenDispatcher, clock, jitter)
            // Before anything can arrive: the handlers see the channel's first join.
            options.userChannel?.invoke(client.userChannel)
            client.start()
            return client
        }

        /** MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires. */
        private const val TOKEN_EXPIRED = 0xa0

        /** The longest the gateway allows. */
        private const val KEEP_ALIVE_SECONDS = 60

        private const val MAX_ARRIVING = 1024

        /** How long the leave after a join of unknown outcome waits for its reply, in milliseconds. */
        private const val LEAVE_TIMEOUT = 5_000L

        /** A timer this late (in milliseconds) means that the app was suspended or the device slept. */
        private const val SUSPENDED = 5_000L

        /**
         * How long the server may take to answer when the connection is checked after a time away, and how long an attempt to
         * connect may last before `resume()` gives it up for a new one, in milliseconds.
         */
        private const val CHECK_TIMEOUT = 3_000L
    }
}
