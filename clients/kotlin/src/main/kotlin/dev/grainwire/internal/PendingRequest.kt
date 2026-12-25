package dev.grainwire.internal

import dev.grainwire.GrainWireException
import dev.grainwire.Room
import kotlinx.coroutines.CompletableDeferred
import kotlinx.serialization.json.JsonElement

/** A [LEAVE] is over once the room is joined anew. */
internal enum class RequestKind { JOIN, SYNC, LEAVE, COMMAND }

/**
 * A request that waits for its reply.
 *
 * @property done Called once: with the reply, whatever its status, or with why there is none.
 */
internal class PendingRequest(
    val cmd: String,
    val kind: RequestKind,
    val roomKey: String,
    val topic: String,
    val payload: ByteArray,
    val deadline: Long,
    var lastSentAt: Long,
    val done: (ReplyMessage?, GrainWireException?) -> Unit,
) {
    /** True once the request was handed to a connection: the server may have it, whatever happened to that connection. */
    var mayHaveArrived = false

    /**
     * The connection the request was last sent on. Null when it was not sent, or when the gateway said that it did nothing
     * with it: it is then to be sent as soon as its room is joined.
     */
    var sentOn: TransportConnection? = null
}

/**
 * A join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome. The join is made with
 * all that [starter], the first of them, asked for.
 */
internal class JoinOperation(
    val room: Room,
    val create: Boolean,
    val options: JsonElement?,
    val starter: CompletableDeferred<Room>,
) {
    val waiters = arrayListOf(starter)
    var started = false
    var over = false
}

/** How many commands may wait for a reply at the same time, and how many pages of a room's history. */
internal const val MAX_PENDING = 1000

/**
 * The most messages of the app that wait for a slow connection. The client's own, a join say, have as many places again, so
 * that the app cannot take all of them.
 */
internal const val MAX_UNSENT = 1000
