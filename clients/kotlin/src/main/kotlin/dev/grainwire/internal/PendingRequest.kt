package dev.grainwire.internal

import dev.grainwire.GrainWireException
import dev.grainwire.Room
import kotlinx.coroutines.CompletableDeferred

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
}

/** A join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome. */
internal class JoinOperation(val room: Room) {
    val waiters = ArrayList<CompletableDeferred<Room>>()
    var started = false
    var over = false
}

/** How many commands may wait for a reply at the same time, and how many pages of a room's history. */
internal const val MAX_PENDING = 1000
