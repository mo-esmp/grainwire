package dev.grainwire

import kotlinx.coroutines.future.future
import kotlinx.serialization.json.Json
import java.util.concurrent.CompletableFuture
import java.util.function.BiConsumer
import java.util.function.Consumer
import kotlin.time.Duration.Companion.milliseconds

/** A listener that was added. */
public fun interface Registration : AutoCloseable {
    /** Removes the listener. It is not called any more after that. */
    override fun close()
}

/** Is told of every event of a room or of the user channel. */
public fun interface EventListener {
    /** An event arrived. [json] is its data as JSON text, `null` when it has none. */
    public fun onEvent(name: String, json: String, meta: EventMeta)
}

/**
 * A [Room] for apps written in Java. See there for what each member does, and [GrainWireAsyncClient] for where listeners
 * are called and futures are completed.
 *
 * Methods that take or give the app's own classes need a [JsonConverter]. Those whose name ends in `Json` work with JSON
 * text and need none. Two objects for the same room are equal.
 */
public class AsyncRoom internal constructor(private val room: Room, private val codec: Codec) {
    /** The room's type, as in `[RoomType("chess")]` on the server. */
    public val type: String get() = room.type

    /** The room's id among the rooms of its type. */
    public val id: String get() = room.id

    /** Type and id together: `type/id`. */
    public val key: String get() = room.key

    /** The members of the room, kept up to date from presence events. */
    public val members: List<Member> get() = room.members

    /** This player's own membership (role, status). */
    public val you: Member? get() = room.you

    /** Why the room ended for this client; null while it has not. */
    public val closedReason: ClosedReason? get() = room.closedReason

    /** True once the room has ended for this client. */
    public val isClosed: Boolean get() = room.isClosed

    /** The latest snapshot of the room, as JSON text. Events are not applied to it. */
    public fun viewJson(): String = room.view.toString()

    /** The latest snapshot of the room. Events are not applied to it. */
    public fun <T : Any> view(type: Class<T>): T? = codec.read(room.view, type)

    /** Calls [listener] with every snapshot, and first with the one the room has. See [Room.onSnapshot]. */
    public fun <T : Any> onSnapshot(type: Class<T>, listener: BiConsumer<T?, SnapshotInfo>): Registration {
        codec.requireConverter()
        return registration(room.onRawSnapshot { view, info -> listener.accept(codec.read(view, type), info) })
    }

    /** Like [onSnapshot], with the view as JSON text. */
    public fun onSnapshotJson(listener: BiConsumer<String, SnapshotInfo>): Registration =
        registration(room.onRawSnapshot { view, info -> listener.accept(view.toString(), info) })

    /** Calls [listener] for every app event with this name, in order. */
    public fun <T : Any> on(name: String, type: Class<T>, listener: BiConsumer<T?, EventMeta>): Registration {
        codec.requireConverter()
        return registration(room.onRaw(name) { data, meta -> listener.accept(codec.read(data, type), meta) })
    }

    /** Like [on], with the event's data as JSON text. */
    public fun onJson(name: String, listener: BiConsumer<String, EventMeta>): Registration =
        registration(room.onRaw(name) { data, meta -> listener.accept(data.toString(), meta) })

    /** Calls [listener] for every app event, in order. */
    public fun onAny(listener: EventListener): Registration =
        registration(room.onAny { name, data, meta -> listener.onEvent(name, data.toString(), meta) })

    /** Calls [listener] when a member joins, drops, comes back, leaves, or changes role. */
    public fun onPresence(listener: Consumer<Member>): Registration = registration(room.onPresence(listener::accept))

    /** Calls [listener] once when the room ends for this client. See [Room.onClosed]. */
    public fun onClosed(listener: Consumer<ClosedInfo>): Registration = registration(room.onClosed(listener::accept))

    /** Sends a command without data. The future is completed once the command has committed. See [Room.request]. */
    public fun request(name: String): CompletableFuture<Void?> = codec.done { room.request(name) }

    /** Sends a command. The future is completed once the command has committed. See [Room.request]. */
    public fun request(name: String, data: Any?): CompletableFuture<Void?> =
        codec.done { room.request(name, data?.let(codec::write)) }

    /** Sends a command. The future gives the handler's return value. See [Room.request]. */
    public fun <T : Any> request(name: String, data: Any?, result: Class<T>): CompletableFuture<T?> =
        codec.scope.future {
            codec.requireConverter() // before the command is sent: its result could not be read
            codec.read(room.request(name, data?.let(codec::write)), result)
        }

    /** Like the other `request`, with a time of its own to wait for the reply. */
    public fun <T : Any> request(
        name: String,
        data: Any?,
        result: Class<T>,
        timeoutMillis: Long,
    ): CompletableFuture<T?> = codec.scope.future {
        codec.requireConverter()
        codec.read(room.request(name, data?.let(codec::write), timeoutMillis.milliseconds), result)
    }

    /** Sends a command whose data is JSON text, null for none. The future gives the result as JSON text. */
    public fun requestJson(name: String, json: String?): CompletableFuture<String> =
        codec.scope.future { room.request(name, json?.let(Json::parseToJsonElement)).toString() }

    /** Like the other `requestJson`, with a time of its own to wait for the reply. */
    public fun requestJson(name: String, json: String?, timeoutMillis: Long): CompletableFuture<String> =
        codec.scope.future {
            room.request(name, json?.let(Json::parseToJsonElement), timeoutMillis.milliseconds).toString()
        }

    /** Sends a command without data and without waiting for a reply. See [Room.send]. */
    public fun send(name: String): CompletableFuture<Void?> = codec.done { room.send(name) }

    /** Sends a command without waiting for a reply: the future is completed once it is on its way. See [Room.send]. */
    public fun send(name: String, data: Any?): CompletableFuture<Void?> =
        codec.done { room.send(name, data?.let(codec::write)) }

    /** Like [send], for data that is JSON text. */
    public fun sendJson(name: String, json: String): CompletableFuture<Void?> =
        codec.done { room.send(name, Json.parseToJsonElement(json)) }

    /** Reads a page of the events the room keeps, backwards, from where the last page began. See [Room.history]. */
    public fun history(): CompletableFuture<HistoryPage> = history(null, null)

    /**
     * Reads a page of the events the room keeps, backwards. Both arguments may be null. See [Room.history]. [read] converts
     * the data of its events, whose `toString()` is JSON text.
     */
    public fun history(limit: Int?, before: Long?): CompletableFuture<HistoryPage> =
        codec.scope.future { room.history(limit, before) }

    /** Converts the data of an event in a page of [history]. */
    public fun <T : Any> read(event: HistoryEvent, type: Class<T>): T? = codec.read(event.data, type)

    /** Checks this room against the server now, instead of waiting for the next automatic check. */
    public fun sync(): CompletableFuture<Void?> = codec.done { room.sync() }

    /** Stops following the room on this connection. See [Room.leave]. */
    public fun leave(): CompletableFuture<Void?> = codec.done { room.leave() }

    override fun equals(other: Any?): Boolean = other is AsyncRoom && other.room === room

    override fun hashCode(): Int = room.hashCode()

    override fun toString(): String = room.toString()
}

/** The [UserChannel] for apps written in Java. */
public class AsyncUserChannel internal constructor(private val channel: UserChannel, private val codec: Codec) {
    /** Calls [listener] for every notice with this name, in order. */
    public fun <T : Any> on(name: String, type: Class<T>, listener: BiConsumer<T?, EventMeta>): Registration {
        codec.requireConverter()
        return registration(channel.room.onRaw(name) { data, meta -> listener.accept(codec.read(data, type), meta) })
    }

    /** Like [on], with the notice's data as JSON text. */
    public fun onJson(name: String, listener: BiConsumer<String, EventMeta>): Registration =
        registration(channel.room.onRaw(name) { data, meta -> listener.accept(data.toString(), meta) })

    /** Calls [listener] for every notice, in order. */
    public fun onAny(listener: EventListener): Registration =
        registration(channel.onAny { name, data, meta -> listener.onEvent(name, data.toString(), meta) })

    /** Calls [listener] each time the client has (re)joined the channel and caught up. See [UserChannel.onSnapshot]. */
    public fun onSnapshot(listener: Consumer<SnapshotInfo>): Registration =
        registration(channel.onSnapshot(listener::accept))

    /** Reads a page of the notices the server kept for this user, backwards. See [UserChannel.history]. */
    public fun history(): CompletableFuture<HistoryPage> = history(null, null)

    /** Reads a page of the notices the server kept for this user, backwards. Both arguments may be null. */
    public fun history(limit: Int?, before: Long?): CompletableFuture<HistoryPage> =
        codec.scope.future { channel.history(limit, before) }

    /** Converts the data of a notice in a page of [history]. */
    public fun <T : Any> read(event: HistoryEvent, type: Class<T>): T? = codec.read(event.data, type)

    /** Checks the channel against the server now, instead of waiting for the next automatic check. */
    public fun sync(): CompletableFuture<Void?> = codec.done { channel.sync() }

    override fun equals(other: Any?): Boolean = other is AsyncUserChannel && other.channel === channel

    override fun hashCode(): Int = channel.hashCode()
}
