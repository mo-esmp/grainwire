package dev.grainwire

import dev.grainwire.internal.ApplyEvent
import dev.grainwire.internal.ApplySnapshot
import dev.grainwire.internal.ClosedMessage
import dev.grainwire.internal.EventMessage
import dev.grainwire.internal.Handler
import dev.grainwire.internal.HandlerQueue
import dev.grainwire.internal.InboxMessage
import dev.grainwire.internal.MAX_PENDING
import dev.grainwire.internal.OrderingAction
import dev.grainwire.internal.OrderingEngine
import dev.grainwire.internal.OrderingOptions
import dev.grainwire.internal.PRESENCE_TYPE
import dev.grainwire.internal.PendingRequest
import dev.grainwire.internal.ReplyMessage
import dev.grainwire.internal.RequestKind
import dev.grainwire.internal.SendSync
import dev.grainwire.internal.SnapshotMessage
import dev.grainwire.internal.memberOf
import dev.grainwire.internal.patience
import dev.grainwire.internal.requireName
import kotlinx.coroutines.CompletableDeferred
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObjectBuilder
import kotlinx.serialization.json.put
import kotlinx.serialization.serializer
import kotlin.math.min
import kotlin.time.Duration

/**
 * A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the room
 * catches up through a fresh snapshot.
 *
 * Every member may be used from any thread. Handlers are called one at a time, in order, where
 * [GrainWireOptions.handlerDispatcher] says, and may call back into the room. A handler that takes long holds up the calls
 * after it. When too many wait ([GrainWireOptions.maxPendingHandlerCalls]), the room skips ahead: it calls no handlers until
 * the app has caught up, and then carries on from a fresh snapshot.
 *
 * What a handler is given is JSON, converted to the type it asks for with [GrainWireOptions.json]. A handler that asks for
 * [JsonElement] gets it as it came; one that asks for [Unit] takes anything.
 *
 * @property type The room's type, as in `[RoomType("chess")]` on the server.
 * @property id The room's id among the rooms of its type.
 */
public class Room internal constructor(
    internal val client: GrainWireClient,
    public val type: String,
    public val id: String,
    internal val joinData: JsonElement?,
    /**
     * True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the client
     * joins it again, and the server creates it anew if it has to.
     */
    internal val permanent: Boolean = false,
) {
    /** Type and id together: `type/id`. */
    public val key: String = "$type/$id"

    /**
     * The latest snapshot of the room as this player may see it. Events are not applied to it: that is the app's job.
     * `JsonNull` when the room shows nothing.
     */
    @Volatile
    public var view: JsonElement = JsonNull
        private set

    /** The members of the room, kept up to date from presence events. */
    @Volatile
    public var members: List<Member> = emptyList()
        private set

    /** This player's own membership (role, status). */
    @Volatile
    public var you: Member? = null
        private set

    /** Why the room ended for this client; null while it has not. */
    @Volatile
    public var closedReason: ClosedReason? = null
        private set

    /** True once the room has ended for this client. */
    public val isClosed: Boolean get() = closedReason != null

    @PublishedApi
    internal val json: Json get() = client.settings.json

    // Everything below belongs to the client's lane, and so do the internal functions.
    private val settings = client.settings
    private val engine =
        OrderingEngine(
            OrderingOptions(settings.gapWait, settings.syncInterval, maxBufferedBytes = settings.maxWaitingBytes),
            client.clock.now(),
        )
    private val eventHandlers = HashMap<String, MutableList<Handler<(JsonElement, EventMeta) -> Unit>>>()
    private val anyHandlers = ArrayList<Handler<(String, JsonElement, EventMeta) -> Unit>>()
    private val snapshotHandlers = ArrayList<Handler<(JsonElement, SnapshotInfo) -> Unit>>()
    private val presenceHandlers = ArrayList<Handler<(Member) -> Unit>>()
    private val closedHandlers = ArrayList<Handler<(ClosedInfo) -> Unit>>()

    /** The least [members] take in a message. */
    private var membersSize = 0L

    /** True while this connection is joined to the room on the server, as far as the client knows. */
    internal var attached = false
        private set

    /** A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next. */
    private var accepted = false
    private var joinedOnce = false

    /** The user channel was taken away on the server: its place is no use in the channel that replaces it. */
    private var placeLost = false
    private var syncing = false
    private val syncWaiters = ArrayList<() -> Unit>()

    /** Called when the rejoin that is under way is over; null when there is none. */
    private var rejoinWaiters: MutableList<() -> Unit>? = null
    private var rejoinDelay = settings.reconnectDelay
    private var nextRejoinAt: Long? = null

    /** True while the app's handlers are too far behind for this room's calls to be queued (see [canCallHandlers]). */
    private var skipping = false
    private var snapshotAskedAt: Long? = null

    /**
     * Where [history] continues without a position: the page ends before this history position. It is the oldest kept event
     * the app has been given in the incarnation named beside it.
     */
    private var pageBefore = 0L
    private var pageIncarnation: String? = null

    /**
     * Counts the times a snapshot set [pageBefore] anew. A page asked for before such a reset does not move it afterwards.
     */
    private var pageResets = 0

    /**
     * The calls of [history] that page without a position, the one that is under way first. They take turns, so that each
     * reads [pageBefore] after the one before has moved it: two at once would ask for the same page.
     */
    private val pages = ArrayDeque<() -> Unit>()

    /** Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too. */
    private var historyGap = false

    /**
     * The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a join).
     * The sync goes out as soon as the join is over.
     */
    private var syncOnceJoined = false
    private var readyWaiters = ArrayList<ReadyWaiter>()

    /** How many calls wait for a sync or for the first snapshot. */
    internal val waitingCalls get() = syncWaiters.size + readyWaiters.size

    /** The latest [view], converted. Null only for a [T] that can be null. */
    public inline fun <reified T> view(): T = json.convert(json.serializersModule.serializer<T>(), view)

    /**
     * Calls [handler] with every snapshot: after joining, after a reconnect, and whenever the room had to catch up. If the
     * room has a snapshot already, the handler is called with it first. Close the result to remove the handler.
     *
     * Treat a snapshot as "this is the state now": it carries the effects of events that may never have been given to a
     * handler.
     */
    public inline fun <reified T> onSnapshot(noinline handler: (view: T, info: SnapshotInfo) -> Unit): AutoCloseable =
        onSnapshot(json.serializersModule.serializer<T>(), handler)

    /** Like the other `onSnapshot`, for a view that [deserializer] reads. */
    public fun <T> onSnapshot(
        deserializer: DeserializationStrategy<T>,
        handler: (view: T, info: SnapshotInfo) -> Unit,
    ): AutoCloseable = onRawSnapshot { view, info -> handler(json.convert(deserializer, view), info) }

    internal fun onRawSnapshot(handler: (JsonElement, SnapshotInfo) -> Unit): AutoCloseable =
        client.addHandler(snapshotHandlers, handler) { added ->
            val you = you
            if (you != null) {
                val view = view
                val info = SnapshotInfo(members, you, historyGap)
                client.handlers.add(added) { it(view, info) }
            }
        }

    /** Calls [handler] for every app event with this name, in order. Close the result to remove the handler. */
    public inline fun <reified T> on(
        name: String,
        noinline handler: (data: T, meta: EventMeta) -> Unit,
    ): AutoCloseable = on(name, json.serializersModule.serializer<T>(), handler)

    /** Like the other `on`, for data that [deserializer] reads. */
    public fun <T> on(
        name: String,
        deserializer: DeserializationStrategy<T>,
        handler: (data: T, meta: EventMeta) -> Unit,
    ): AutoCloseable = onRaw(name) { data, meta -> handler(json.convert(deserializer, data), meta) }

    internal fun onRaw(name: String, handler: (JsonElement, EventMeta) -> Unit): AutoCloseable {
        val added = Handler(handler)
        client.lane.post { eventHandlers.getOrPut(name, ::ArrayList).add(added) }
        return AutoCloseable {
            added.removed = true
            client.lane.post { eventHandlers[name]?.remove(added) }
        }
    }

    /** Calls [handler] for every app event, in order. Close the result to remove the handler. */
    public fun onAny(handler: (name: String, data: JsonElement, meta: EventMeta) -> Unit): AutoCloseable =
        client.addHandler(anyHandlers, handler)

    /**
     * Calls [handler] when a member joins, drops ([PresenceStatus.RECONNECTING]), comes back ([PresenceStatus.ONLINE]),
     * leaves, or changes role. Close the result to remove the handler.
     */
    public fun onPresence(handler: (member: Member) -> Unit): AutoCloseable =
        client.addHandler(presenceHandlers, handler)

    /**
     * Calls [handler] once when the room ends for this client: closed, kicked, removed, or lost on the server. Close the
     * result to remove the handler.
     */
    public fun onClosed(handler: (info: ClosedInfo) -> Unit): AutoCloseable = client.addHandler(closedHandlers, handler)

    /**
     * Sends a command and waits for the outcome. Returns the handler's return value, `JsonNull` when it has none, once the
     * command has committed.
     *
     * Throws [RejectedException] when the room refused it, [RoomException] when it could not be processed, and
     * [OutcomeUnknownException] when no reply arrived within [timeout] ([GrainWireOptions.requestTimeout] when it is null,
     * 5 minutes at most), or before the client was closed. It is sent again with the same command id until then, so it
     * cannot run twice. Throws [NotConnectedException], [RoomClosedException] and [NotSentException] when it was not sent at
     * all.
     *
     * When the caller is cancelled, the client stops waiting; the command may still be applied.
     */
    public suspend fun request(name: String, data: JsonElement? = null, timeout: Duration? = null): JsonElement {
        requireName(name, "name")
        val wait = timeout?.let { patience(it, "timeout") } ?: settings.requestTimeout
        return client.onLane { outcome ->
            ensureOpen()
            val body: JsonObjectBuilder.() -> Unit = {
                engine.current.ri?.let { put("ri", it) }
                data?.let { put("d", it) }
            }
            val pending = client.request(RequestKind.COMMAND, key, "cmd/$name", body, wait) { reply, error ->
                if (reply != null) outcome.completeWith(interpret(reply)) else outcome.completeExceptionally(error!!)
            }
            return@onLane { client.abandon(pending) }
        }
    }

    /**
     * Sends a command with [data] and waits for its result: see the other `request`. Ask for [Unit] when the result does
     * not matter.
     */
    public suspend inline fun <reified D, reified R> request(name: String, data: D, timeout: Duration? = null): R {
        val module = json.serializersModule
        return json.convert(
            module.serializer<R>(),
            request(name, json.encodeToJsonElement(module.serializer<D>(), data), timeout),
        )
    }

    /** Sends a command without data and waits for its result: see the other `request`. */
    // The parameter that can only be null is what makes request("resign") mean the `request` without types above.
    public suspend inline fun <reified R> request(name: String, data: Nothing? = null, timeout: Duration? = null): R {
        val result: JsonElement = request(name, data as JsonElement?, timeout)
        return json.convert(json.serializersModule.serializer<R>(), result)
    }

    /**
     * Sends a command without waiting for a reply. Throws [NotConnectedException], [RoomClosedException] or
     * [NotSentException] when it was not sent.
     *
     * [NotConnectedException] means that there is no connection, or that there is a new one and the room has not been joined
     * again on it yet. That can be so while the client's state is [ClientState.CONNECTED], also in a handler of the state. A
     * [request] waits for the room instead.
     */
    public suspend fun send(name: String, data: JsonElement? = null) {
        requireName(name, "name")
        client.onLane { outcome ->
            ensureOpen()
            client.send(this, "cmd/$name") {
                engine.current.ri?.let { put("ri", it) }
                data?.let { put("d", it) }
            }
            outcome.complete(Unit)
            null
        }
    }

    /** Sends a command with [data] without waiting for a reply: see the other `send`. */
    public suspend inline fun <reified D> send(name: String, data: D): Unit =
        send(name, json.encodeToJsonElement(json.serializersModule.serializer<D>(), data))

    /**
     * Reads a page of the events the room keeps (`keep: true` on the server), backwards. A page holds the kept events that
     * were sent to this player, oldest first; they are returned, not passed to the event handlers.
     *
     * Without [before] the pages follow one another: the first call returns the kept events just before the ones this room
     * has given the app since it joined, and each further call the page before that, so nothing is returned twice. After a
     * snapshot with `historyGap` the calls start again just before the events that were replayed with it.
     *
     * [limit] is the most events to return, 1 to 100. The server returns 50 when it is null, and fewer when their payloads
     * are large. Fails like [request], and with [IllegalArgumentException] when an argument is out of its range.
     */
    public suspend fun history(limit: Int? = null, before: Long? = null): HistoryPage {
        require(limit == null || limit in 1..MAX_PAGE) { "limit must be 1 to $MAX_PAGE, not $limit" }
        require(before == null || before >= 1) { "before must be positive, not $before" }
        return client.onLane { outcome ->
            ensureOpen()
            queuePage(outcome, limit, before)
        }
    }

    /** Checks this room against the server now, instead of waiting for the next automatic check. */
    public suspend fun sync() {
        client.onLane { outcome ->
            ensureOpen()
            val done: () -> Unit = { outcome.complete(Unit) }
            runSync(done = done)
            // Without this, calls that were given up would pile up here until the sync is over.
            return@onLane { syncWaiters.remove(done) }
        }
    }

    /** Stops following the room on this connection. The player stays a member until the server's grace period ends. */
    public suspend fun leave() {
        client.onLane { outcome ->
            val left = !isClosed
            close(ClosedInfo(ClosedReason.LEFT), notify = false)
            if (left && client.isConnected) {
                // Whatever the outcome: the connection may be gone, and the seat goes with the grace period then.
                client.request(RequestKind.LEAVE, key, "sys/leave", {}, LEAVE_TIMEOUT) { _, _ -> outcome.complete(Unit) }
            } else {
                outcome.complete(Unit)
            }
            null
        }
    }

    override fun toString(): String = "Room($key)"

    // ---------------------------------------------------------------- driven by the client, on its lane

    /**
     * True once the server has accepted a join, also while the first snapshot is still on its way. The user channel is
     * joined on every connection.
     */
    internal val needsRejoin: Boolean get() = !isClosed && !attached && (joinedOnce || permanent)

    /**
     * True when the server takes a command from this connection now, as far as the client knows. A handler that is given the
     * snapshot of a join can send at once: the snapshot comes before the reply.
     */
    internal val takesCommands: Boolean get() = attached || accepted

    internal val isReady: Boolean get() = engine.ready

    internal fun joined() {
        attached = true
        placeLost = false
        joinedOnce = true
        rejoinDelay = settings.reconnectDelay
        nextRejoinAt = null
        engine.expectBaseline(client.clock.now())
        watchEngine()
        // What waited for the room goes out now, under its original command ids.
        client.sendWaitingCommands(key)
        if (syncOnceJoined) {
            syncOnceJoined = false
            runSync()
        }
    }

    /**
     * Calls [done] once the first snapshot has been processed: with null, with a [RoomClosedException] when the room closes
     * first, or with an [OutcomeUnknownException] when no snapshot arrives within the request timeout.
     *
     * @return Stops waiting; [done] is not called then.
     */
    internal fun whenReady(commandId: String, done: (GrainWireException?) -> Unit): () -> Unit {
        val reason = closedReason
        when {
            engine.ready -> done(null)
            reason != null -> done(RoomClosedException(reason))
            else -> {
                val deadline = client.clock.now() + settings.requestTimeout
                val waiter = ReadyWaiter(deadline, commandId, done)
                readyWaiters.add(waiter)
                client.wakeBy(deadline)
                return { readyWaiters.remove(waiter) }
            }
        }
        return {}
    }

    internal fun finishReadyWaiters(error: GrainWireException?) {
        val waiters = readyWaiters
        readyWaiters = ArrayList()
        waiters.forEach { it.done(error) }
    }

    private fun detach() {
        attached = false
        accepted = false
    }

    internal fun disconnected() {
        detach()
        nextRejoinAt = null // the reconnect joins again
        syncOnceJoined = false // and that join names the place
    }

    /**
     * Joins again after a reconnect, and calls [done] when that attempt is over, whatever its outcome. The server keeps the
     * seat and sends a fresh snapshot.
     */
    internal fun rejoin(done: () -> Unit = {}) {
        // A server that does not offer the user channel would refuse its join: the channel waits for one that does.
        if (isClosed || (permanent && !client.userChannelOffered)) return done()
        val waiters = rejoinWaiters
        if (waiters != null) {
            waiters.add(done)
            return
        }

        rejoinWaiters = mutableListOf(done)

        // The room is told where this client is in its history, so that the snapshot of the join carries the kept events it
        // missed. A client that has seen no kept event names no place.
        val position = engine.current
        var ri = if (position.h == null) null else position.ri
        var h = position.h
        if (permanent) {
            // The user channel always names a place, so that it gets every notice kept while it was away. Without one (a new
            // client, or a channel that was taken away) it is 0: everything the channel still keeps.
            ri = if (placeLost) null else position.ri
            h = if (ri == null) 0 else position.h ?: 0
        }

        val body: JsonObjectBuilder.() -> Unit = {
            put("create", false)
            joinData?.let { put("data", it) }
            ri?.let { put("ri", it) }
            h?.let { put("h", it) }
        }
        client.request(RequestKind.JOIN, key, "sys/join", body, settings.requestTimeout) { reply, error ->
            rejoinAnswered(reply, error)
            val over = rejoinWaiters.orEmpty()
            rejoinWaiters = null
            over.forEach { it() }
        }
    }

    private fun rejoinAnswered(reply: ReplyMessage?, error: GrainWireException?) {
        when {
            // This connection will never take the join: its QoS is more than the server accepts. Another try on it could not
            // succeed, and each one would make a new request only to fail it. The room stays as it is, and the next
            // connection, whose server may accept more, joins again.
            reply == null && client.neverSent() != null -> Unit

            // No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again later.
            reply == null -> retryRejoinLater()
            reply.status == ReplyMessage.OK -> joined()
            reply.code == "room-not-found" -> close(ClosedInfo(ClosedReason.LOST))
            reply.status == ReplyMessage.REJECTED || reply.code == "not-member" ->
                close(ClosedInfo(ClosedReason.REMOVED, reply.reason))

            // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
            else -> retryRejoinLater()
        }
    }

    /**
     * The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins again, unless
     * a join is already waiting for its next try. The room's commands are sent again once it is back.
     */
    internal fun notJoined() {
        if (!isClosed) {
            // Detached, so that a join which fails for a passing reason is tried again (see retryRejoinLater).
            detach()
            if (nextRejoinAt != null) return
        }

        rejoin()
    }

    internal fun receive(message: InboxMessage) {
        if (isClosed) return
        when (message) {
            is EventMessage -> apply(engine.receiveEvent(message, client.clock.now()))
            is SnapshotMessage -> {
                if (client.isConnected) accepted = true
                apply(engine.receiveSnapshot(message, client.clock.now()))
            }
            is ClosedMessage -> close(message.info)
            is ReplyMessage -> Unit // the client's
        }
    }

    internal fun tick(now: Long) {
        val (late, waiting) = readyWaiters.partition { now >= it.deadline }
        if (late.isNotEmpty()) {
            readyWaiters = ArrayList(waiting)
            late.forEach { it.done(OutcomeUnknownException(it.commandId)) }
        }

        if (isClosed || !client.isConnected) return
        if (attached) {
            // The app has caught up with what was queued: get the state as it is now, and carry on from there. Until then,
            // the queue of handler calls says when that is.
            val askedAt = snapshotAskedAt
            if (skipping && !syncing && (askedAt == null || now >= askedAt + SNAPSHOT_RETRY)) {
                val caughtUp = client.handlers.tellWhenCaughtUp()
                snapshotAskedAt = if (caughtUp) now else null
                if (caughtUp) {
                    client.wakeBy(now + SNAPSHOT_RETRY)
                    runSync(fresh = true)
                }
            }

            apply(engine.tick(now))
            return
        }

        // A join that failed for a passing reason is tried again while the connection stays up. Without this the room would
        // stay detached, and silently stale, until the connection happened to drop.
        val next = nextRejoinAt
        if (next == null || now < next) return
        nextRejoinAt = null
        rejoin()
    }

    /** When [tick] has something to do next, if nothing arrives before. */
    internal fun nextDeadline(): Long? {
        var next = readyWaiters.minOfOrNull { it.deadline }
        fun consider(at: Long?) {
            if (at != null) next = min(at, next ?: at)
        }

        if (isClosed || !client.isConnected) return next
        if (attached) {
            consider(engine.nextTick)
            // Before the first try, the queue of handler calls says when the app has caught up. A sync says when it is over.
            if (skipping && !syncing) consider(snapshotAskedAt?.let { it + SNAPSHOT_RETRY })
        } else {
            consider(nextRejoinAt)
        }

        return next
    }

    /** The app has worked off enough of the handler calls that waited. */
    internal fun handlersCaughtUp() {
        if (skipping) tick(client.clock.now())
    }

    internal fun close(info: ClosedInfo, notify: Boolean = true) {
        if (isClosed) return
        if (permanent) {
            // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it
            // anew. Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new one's
            // kept notices from the start.
            detach()
            placeLost = true
            retryRejoinLater()
            return
        }

        closedReason = info.reason
        detach()
        client.forget(this, info.reason)
        finishReadyWaiters(RoomClosedException(info.reason))
        if (notify) {
            for (handler in closedHandlers) client.handlers.add(handler) { it(info) }
        }
    }

    /** Schedules another join, a little later each time. */
    private fun retryRejoinLater() {
        if (isClosed || attached || !client.isConnected) return
        val at = client.clock.now() + client.spread(rejoinDelay)
        nextRejoinAt = at
        rejoinDelay = min(rejoinDelay * 2, settings.maxReconnectDelay)
        client.wakeBy(at)
    }

    /**
     * Asks the server whether the client is where the room is.
     *
     * @param fresh Ask for a snapshot even when the client has every event.
     * @param done Called when the sync is over, whatever its outcome.
     */
    internal fun runSync(fresh: Boolean = false, done: () -> Unit = {}) {
        if (isClosed || !attached) return done()
        syncWaiters.add(done)
        if (syncing) return
        syncing = true
        val position = engine.current
        val body: JsonObjectBuilder.() -> Unit = {
            position.ri?.let { put("ri", it) }
            position.se?.let { put("se", it) }
            put("seq", if (engine.ready && !fresh) position.seq else -1)
            position.h?.let { put("h", it) }
        }
        client.request(RequestKind.SYNC, key, "sys/sync", body, SYNC_TIMEOUT) { reply, _ ->
            // Without a reply, the engine asks again.
            if (reply != null) syncAnswered(reply)
            syncing = false
            val waiters = syncWaiters.toList()
            syncWaiters.clear()
            waiters.forEach { it() }
            // It may have to ask again (see nextDeadline).
            if (skipping) startSkipping()
        }
    }

    private fun syncAnswered(reply: ReplyMessage) {
        val ok = reply.status == ReplyMessage.OK
        when (reply.code) {
            "in-sync" -> if (ok) apply(engine.confirmInSync(client.clock.now()))
            "resynced" -> if (ok) apply(engine.confirmResynced(reply.ri, reply.se, reply.at, client.clock.now()))
            "room-not-found" -> close(ClosedInfo(ClosedReason.LOST))
            "not-member" -> close(ClosedInfo(ClosedReason.REMOVED))
            "not-joined" -> {
                detach()
                rejoin()
            }
        }
    }

    private fun apply(actions: List<OrderingAction>) {
        for (action in actions) {
            when (action) {
                is ApplyEvent -> deliver(action.event)
                is ApplySnapshot -> show(action)
                // The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick. In the
                // middle of a join the gateway would refuse a sync, so it waits for the join to end.
                is SendSync -> if (attached) runSync() else syncOnceJoined = true
            }
        }

        watchEngine()
    }

    /** The engine may want to be asked sooner than before. */
    private fun watchEngine() {
        if (attached) engine.nextTick?.let(client::wakeBy)
    }

    private fun show(applied: ApplySnapshot) {
        val snapshot = applied.snapshot
        view = snapshot.view
        members = snapshot.members
        membersSize = members.sumOf(::sizeOf)
        you = snapshot.you
        finishReadyWaiters(null)

        // Pages of history asked for without a position end before what the app has been given: after a first snapshot, a new
        // incarnation or a gap, that is where this snapshot's events begin.
        if (pageIncarnation != snapshot.ri || applied.historyGap) {
            pageResets++
            pageIncarnation = snapshot.ri
            pageBefore = applied.replayed.firstOrNull()?.h ?: ((snapshot.h ?: 0) + 1)
        }

        historyGap = applied.historyGap

        // The kept events the app missed come first, then the state as it is now. They are queued together or not at all.
        val calls = snapshotHandlers.size + applied.replayed.sumOf { handlersOf(it.name) }
        skipping = !client.handlers.hasRoom(maxOf(calls, 1), snapshot.size)
        if (skipping) {
            // Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and told of
            // no gap leaves no debt: naming an older place for it would replay events the client never missed.
            if (applied.replayed.isNotEmpty() || applied.historyGap) engine.historyNotGiven(applied.place + 1)
            startSkipping()
            return
        }

        snapshotAskedAt = null
        val share = HandlerQueue.share(snapshot.size, calls)
        for (kept in applied.replayed) queueEvent(kept.name, kept.data, EventMeta(0, kept.h, replayed = true), share)
        val info = SnapshotInfo(snapshot.members, snapshot.you, applied.historyGap)
        for (handler in snapshotHandlers) client.handlers.add(handler, share) { it(snapshot.view, info) }
    }

    private fun deliver(event: EventMessage) {
        if (event.name == PRESENCE_TYPE) {
            val member = memberOf(event.data) ?: return
            keep(member)
            if (you?.player == member.player) you = member
            if (canCallHandlers(presenceHandlers.size, event.size)) {
                val share = HandlerQueue.share(event.size, presenceHandlers.size)
                for (handler in presenceHandlers) client.handlers.add(handler, share) { it(member) }
            }
        } else if (!event.name.startsWith('$')) {
            val calls = handlersOf(event.name)
            if (canCallHandlers(calls, event.size)) {
                queueEvent(event.name, event.data, EventMeta(event.seq, event.h), HandlerQueue.share(event.size, calls))
            } else if (event.h != null) {
                // The app does not get this event, and is owed it, because the room keeps it: the engine then names a place
                // before it, and the snapshot the room carries on from replays it.
                engine.historyNotGiven(event.h)
            }
        }
    }

    /**
     * Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the largest
     * message the client accepts is none that a room can have: the member is left out of it then, until a snapshot has them.
     */
    private fun keep(changed: Member) {
        val others = members.filter { it.player != changed.player }
        if (others.size < members.size) membersSize = others.sumOf(::sizeOf)
        val size = sizeOf(changed)
        val fits = changed.status != PresenceStatus.LEFT && membersSize + size <= settings.maxIncomingMessageBytes
        if (fits) membersSize += size
        members = if (fits) others + changed else others
    }

    /** The least a member takes in a message: 20 bytes and the texts, in any format. */
    private fun sizeOf(member: Member): Long = 20L + member.player.length + (member.role?.length ?: 0)

    private fun handlersOf(event: String): Int = (eventHandlers[event]?.size ?: 0) + anyHandlers.size

    /**
     * Whether the handler [calls] of one event, of [size] bytes, may be queued. When the app's handlers are so far behind
     * that they may not, the room starts skipping: it keeps following its stream, so [members], [you] and [view] stay
     * current, but calls no handlers until a snapshot can be handed to the app. What the app sees is what it sees after a
     * reconnect: events, then a snapshot that carries the effects of the events it missed, then the events after it.
     */
    private fun canCallHandlers(calls: Int, size: Int): Boolean {
        if (skipping) return false
        if (calls == 0 || client.handlers.hasRoom(calls, size)) return true
        skipping = true
        startSkipping()
        return false
    }

    /** Makes sure that [tick] is called once the app has caught up. */
    private fun startSkipping() {
        val askedAt = snapshotAskedAt
        val retryAt = if (askedAt == null) client.clock.now() else askedAt + SNAPSHOT_RETRY
        if (askedAt != null || client.handlers.tellWhenCaughtUp()) client.wakeBy(retryAt)
    }

    /** [share] is what each call counts for in the queue. */
    private fun queueEvent(name: String, data: JsonElement, meta: EventMeta, share: Int) {
        eventHandlers[name]?.forEach { handler -> client.handlers.add(handler, share) { it(data, meta) } }
        for (handler in anyHandlers) client.handlers.add(handler, share) { it(name, data, meta) }
    }

    /** Starts a page, or puts it in line. Returns what to do when its caller is cancelled. */
    private fun queuePage(outcome: CompletableDeferred<HistoryPage>, limit: Int?, before: Long?): () -> Unit {
        var pending: PendingRequest? = null
        var cancelled = false
        val cancel = {
            cancelled = true
            pending?.let(client::abandon)
            Unit
        }

        // A page from a position the app names depends on no other page.
        if (before != null) {
            pending = readPage(outcome, limit, before) {}
            return cancel
        }

        // Pages without a position follow one another, so the calls take turns: each starts when the one before it is over,
        // whatever its outcome.
        if (pages.size >= MAX_PENDING) {
            throw NotSentException("$MAX_PENDING pages are waiting already. This one was not asked for.")
        }

        pages.addLast {
            if (cancelled) {
                nextPage()
            } else {
                try {
                    ensureOpen()
                    pending = readPage(outcome, limit, null, ::nextPage)
                } catch (error: GrainWireException) {
                    outcome.completeExceptionally(error)
                    nextPage()
                }
            }
        }
        if (pages.size == 1) pages.first()()
        return cancel
    }

    private fun nextPage() {
        pages.removeFirst()
        // Not called from here: when a thousand pages fail one after the other, each would start the next on top of its own
        // stack.
        if (pages.isNotEmpty()) client.lane.post { pages.first()() }
    }

    private fun readPage(
        outcome: CompletableDeferred<HistoryPage>,
        limit: Int?,
        before: Long?,
        over: () -> Unit,
    ): PendingRequest {
        // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
        val ri = engine.current.ri
        val continues = before == null && ri != null && pageIncarnation == ri
        val resets = pageResets
        val body: JsonObjectBuilder.() -> Unit = {
            ri?.let { put("ri", it) }
            (if (continues) pageBefore else before)?.let { put("before", it) }
            limit?.let { put("limit", it) }
        }
        return client.request(RequestKind.COMMAND, key, "sys/history", body, settings.requestTimeout) { reply, error ->
            if (reply == null) {
                outcome.completeExceptionally(error!!)
            } else {
                val page = interpret(reply).map {
                    val events = reply.events.map { HistoryEvent(it.name, it.h, it.data) }
                    // A snapshot that set the starting point anew while this page was on its way wins: the page is returned,
                    // and does not move where the next ones continue.
                    if (continues && pageResets == resets) {
                        pageBefore = reply.next ?: events.firstOrNull()?.position ?: pageBefore
                    }

                    HistoryPage(events, more = reply.next != null)
                }
                outcome.completeWith(page)
            }

            over()
        }
    }

    /** What a command's reply stands for. Some errors also mean that the room is gone. */
    private fun interpret(reply: ReplyMessage): Result<JsonElement> {
        if (reply.status != ReplyMessage.OK && reply.status != ReplyMessage.REJECTED) {
            when (reply.code) {
                "room-not-found", "stale-room" -> close(ClosedInfo(ClosedReason.LOST))
                "not-member" -> close(ClosedInfo(ClosedReason.REMOVED))
            }
        }

        return reply.result()
    }

    internal fun ensureOpen() {
        closedReason?.let { throw RoomClosedException(it) }
        if (!client.isConnected) throw NotConnectedException()
    }

    private class ReadyWaiter(val deadline: Long, val commandId: String, val done: (GrainWireException?) -> Unit)

    private companion object {
        /** How long a leave waits for its reply, and a sync for its answer, in milliseconds. */
        const val LEAVE_TIMEOUT = 5_000L
        const val SYNC_TIMEOUT = 5_000L

        /** How long a room that skipped events waits for its snapshot before it asks again, in milliseconds. */
        const val SNAPSHOT_RETRY = 2_000L

        /** The most events a page of history can have. */
        const val MAX_PAGE = 100
    }
}

@PublishedApi
internal fun <T> Json.convert(deserializer: DeserializationStrategy<T>, data: JsonElement): T {
    // Whoever asks for Unit does not care what came.
    @Suppress("UNCHECKED_CAST")
    if (deserializer.descriptor == Unit.serializer().descriptor) return Unit as T
    return decodeFromJsonElement(deserializer, data)
}

/** The value of a successful reply, or the exception another one stands for. */
internal fun ReplyMessage.result(): Result<JsonElement> = when (status) {
    ReplyMessage.OK -> Result.success(data)
    ReplyMessage.REJECTED -> Result.failure(RejectedException(code ?: "rejected", reason))
    else -> Result.failure(RoomException(code ?: "error", reason))
}

private fun <T> CompletableDeferred<T>.completeWith(result: Result<T>) {
    result.fold(::complete, ::completeExceptionally)
}
