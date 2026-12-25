package dev.grainwire.internal

import dev.grainwire.ClosedInfo
import dev.grainwire.ClosedReason
import dev.grainwire.Member
import dev.grainwire.PresenceStatus
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.longOrNull
import java.nio.charset.CharacterCodingException

// The messages on the wire. See docs/protocol.md.

/**
 * The CONNACK user property that names the version of the protocol the server speaks. A server that sends no such
 * property speaks version 1 too: the property came after the first servers.
 */
internal const val PROTOCOL_PROPERTY = "gw-protocol"

/** The version of the protocol this client speaks. */
internal const val PROTOCOL_VERSION = "1"

/** The CONNACK user property with the player id the server took from the credentials. */
internal const val PLAYER_PROPERTY = "gw-player"

/** The CONNACK user property with which the server offers a user channel. */
internal const val USER_CHANNEL_PROPERTY = "gw-user-channel"

/** The user channel's room, as a client names it. */
internal const val USER_CHANNEL_TYPE = "\$user"
internal const val USER_CHANNEL_ID = "me"

/** The type of a sequenced event that tells of a member's presence. */
internal const val PRESENCE_TYPE = "\$presence"

/** The topic the server sends everything for a client to. */
internal fun inboxTopic(clientId: String): String = "clients/$clientId/inbox"

/** A message the server sent. [room] is the room's key, `type/id`. */
internal sealed class InboxMessage(val room: String)

/**
 * A sequenced event: an app event, or `$presence`. [h] is its position in the room's history, when the room keeps it, and
 * [size] how many bytes the message has.
 */
internal class EventMessage(
    room: String,
    val name: String,
    val ri: String,
    val se: String,
    val seq: Long,
    val h: Long? = null,
    val data: JsonElement = JsonNull,
    val size: Int = 0,
) : InboxMessage(room)

/** A kept event as it is sent again: in the catch-up of a snapshot, or in a page of history. */
internal class KeptEvent(val name: String, val h: Long, val data: JsonElement = JsonNull)

/**
 * The state of a room as this player may see it, and where their events go on from.
 *
 * @property h The position of the room's newest kept event when the snapshot was made. Null when the room has kept none.
 * @property after The history position the catch-up was computed from: the one this client sent. Null when there is no
 * catch-up.
 * @property missed The kept events sent to this player after [after], oldest first.
 * @property gap True when kept events between [after] and the first of [missed] may exist and are not in this snapshot.
 * @property size How many bytes the message has.
 */
internal class SnapshotMessage(
    room: String,
    val ri: String,
    val se: String,
    val at: Long,
    val members: List<Member>,
    val you: Member,
    val h: Long? = null,
    val after: Long? = null,
    val missed: List<KeptEvent> = emptyList(),
    val gap: Boolean = false,
    val view: JsonElement = JsonNull,
    val size: Int = 0,
) : InboxMessage(room)

/**
 * The answer to a request.
 *
 * @property at With [ri] and [se]: which snapshot the server sent just before this reply.
 * @property events A page of kept events, oldest first, when the request asked for one.
 * @property next With [events]: the history position to ask before for the page that precedes this one. Null when there
 * is none.
 */
internal class ReplyMessage(
    room: String,
    val cmd: String?,
    val status: String,
    val code: String? = null,
    val reason: String? = null,
    val ri: String? = null,
    val se: String? = null,
    val at: Long? = null,
    val data: JsonElement = JsonNull,
    val events: List<KeptEvent> = emptyList(),
    val next: Long? = null,
) : InboxMessage(room) {
    companion object {
        const val OK = "ok"
        const val REJECTED = "rejected"
        const val ERROR = "error"
    }
}

/** The room ended for this player. */
internal class ClosedMessage(room: String, val info: ClosedInfo) : InboxMessage(room)

/**
 * Reads a message from the server. Null for one that is not JSON or lacks what every message of its type has: a client
 * drops such a message, and the ordering rules make up for it if it mattered.
 */
internal fun readMessage(payload: ByteArray): InboxMessage? = try {
    messageOf(Json.parseToJsonElement(payload.decodeToString(throwOnInvalidSequence = true)), payload.size)
} catch (_: CharacterCodingException) {
    null
} catch (_: SerializationException) {
    null
}

/** The message in a JSON value that was [size] bytes long; see [readMessage]. */
internal fun messageOf(value: JsonElement, size: Int = 0): InboxMessage? {
    if (value !is JsonObject) return null
    val type = value.string("t") ?: return null
    val room = value.string("room") ?: return null
    return when (type) {
        "\$snapshot" -> snapshotOf(room, value, size)
        "\$reply" -> replyOf(room, value)
        "\$closed" -> closedOf(room, value)
        else -> eventOf(type, room, value, size)
    }
}

/** This member's part of a `$presence` event. Null when it names no player. */
internal fun memberOf(value: JsonElement?): Member? {
    if (value !is JsonObject) return null
    val player = value.string("player") ?: return null
    val status = when (value.string("status")) {
        "reconnecting" -> PresenceStatus.RECONNECTING
        "left" -> PresenceStatus.LEFT
        else -> PresenceStatus.ONLINE
    }
    return Member(player, value.string("role"), status)
}

/**
 * The kept events of a message (a snapshot's `missed`, a reply's `events`), without the entries that have no name or no
 * history position.
 */
private fun keptEventsOf(value: JsonElement?): List<KeptEvent> {
    if (value !is JsonArray) return emptyList()
    return value.mapNotNull { entry ->
        if (entry !is JsonObject) return@mapNotNull null
        val name = entry.string("t") ?: return@mapNotNull null
        val h = entry.long("h") ?: return@mapNotNull null
        KeptEvent(name, h, entry["d"] ?: JsonNull)
    }
}

private fun eventOf(type: String, room: String, value: JsonObject, size: Int): EventMessage? = EventMessage(
    room = room,
    name = type,
    ri = value.string("ri") ?: return null,
    se = value.string("se") ?: return null,
    seq = value.long("seq") ?: return null,
    h = value.long("h"),
    data = value["d"] ?: JsonNull,
    size = size,
)

private fun snapshotOf(room: String, value: JsonObject, size: Int): SnapshotMessage? = SnapshotMessage(
    room = room,
    ri = value.string("ri") ?: return null,
    se = value.string("se") ?: return null,
    at = value.long("at") ?: return null,
    members = (value["members"] as? JsonArray).orEmpty().mapNotNull(::memberOf),
    you = memberOf(value["you"]) ?: return null,
    h = value.long("h"),
    after = value.long("after"),
    missed = keptEventsOf(value["missed"]),
    gap = (value["gap"] as? JsonPrimitive)?.takeUnless { it.isString }?.booleanOrNull == true,
    view = value["d"] ?: JsonNull,
    size = size,
)

private fun replyOf(room: String, value: JsonObject): ReplyMessage = ReplyMessage(
    room = room,
    cmd = value.string("cmd"),
    status = value.string("status") ?: ReplyMessage.ERROR,
    code = value.string("code"),
    reason = value.string("reason"),
    ri = value.string("ri"),
    se = value.string("se"),
    at = value.long("at"),
    data = value["d"] ?: JsonNull,
    events = keptEventsOf(value["events"]),
    next = value.long("next"),
)

private fun closedOf(room: String, value: JsonObject): ClosedMessage {
    val data = value["d"] as? JsonObject
    val reason = when (data?.string("reason")) {
        "kicked" -> ClosedReason.KICKED
        "removed" -> ClosedReason.REMOVED
        "lost" -> ClosedReason.LOST
        else -> ClosedReason.CLOSED
    }
    return ClosedMessage(room, ClosedInfo(reason, data?.string("message")))
}

private fun JsonObject.string(name: String): String? = (this[name] as? JsonPrimitive)?.takeIf { it.isString }?.content

private fun JsonObject.long(name: String): Long? = (this[name] as? JsonPrimitive)?.takeUnless { it.isString }?.longOrNull
