package dev.grainwire

import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.serializer

/**
 * This user's channel: notices the server sends the user outside any room (`IRoomCommands.SendToUserAsync` on the
 * server), such as an invite or a message in a chat the user does not have open. Every connection of the user that has the
 * channel open gets them, in order, each once. Get it from [GrainWireClient.user] or [GrainWireOptions.onUserChannel];
 * there is nothing to join or leave.
 *
 * The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new client
 * gets the notices the server still keeps for the user, and a client that comes back gets those kept since it left, marked
 * as replayed, before newer ones. One catch-up carries at most 100 notices; `historyGap` then says so, and [history] reads
 * older ones. The channel never closes for the client: if the server loses it, the client joins again.
 */
public class UserChannel internal constructor(@PublishedApi internal val room: Room) {
    /** Calls [handler] for every notice with this name, in order. Close the result to remove the handler. */
    public inline fun <reified T> on(
        name: String,
        noinline handler: (data: T, meta: EventMeta) -> Unit,
    ): AutoCloseable = on(name, room.json.serializersModule.serializer<T>(), handler)

    /** Like the other `on`, for data that [deserializer] reads. */
    public fun <T> on(
        name: String,
        deserializer: DeserializationStrategy<T>,
        handler: (data: T, meta: EventMeta) -> Unit,
    ): AutoCloseable = room.on(name, deserializer, handler)

    /** Calls [handler] for every notice, in order. Close the result to remove the handler. */
    public fun onAny(handler: (name: String, data: JsonElement, meta: EventMeta) -> Unit): AutoCloseable =
        room.onAny(handler)

    /**
     * Calls [handler] each time the client has (re)joined the channel and caught up: after the first join, after a
     * reconnect, and whenever it had to catch up. Notices may have been missed before it; when `historyGap` is true, kept
     * notices were, and [history] reads them. If the channel has caught up already, the handler is called first with that.
     * Close the result to remove the handler.
     */
    public fun onSnapshot(handler: (info: SnapshotInfo) -> Unit): AutoCloseable =
        room.onRawSnapshot { _, info -> handler(info) }

    /**
     * Reads a page of the notices the server kept for this user (`keep: true`), backwards, oldest first in the page. They
     * are returned, not passed to the handlers. See [Room.history]. Waits for the channel's first snapshot: pages without
     * [before] continue from where it starts. Throws [NotConnectedException] when there is no connection, or when its server
     * does not offer the channel.
     */
    public suspend fun history(limit: Int? = null, before: Long? = null): HistoryPage {
        room.client.onLane { outcome ->
            if (!room.client.isConnected) throw NotConnectedException()
            if (room.client.user == null) throw NotConnectedException("This server does not offer the user channel.")
            room.whenReady("") { error ->
                if (error == null) outcome.complete(Unit) else outcome.completeExceptionally(error)
            }
            null
        }
        return room.history(limit, before)
    }

    /** Checks the channel against the server now, instead of waiting for the next automatic check. */
    public suspend fun sync(): Unit = room.sync()
}
