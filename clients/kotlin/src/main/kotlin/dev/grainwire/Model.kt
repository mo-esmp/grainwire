package dev.grainwire

import kotlinx.serialization.json.JsonElement

/** Whether a client has a connection. */
public enum class ClientState {
    /** Connected. Requests can be sent. */
    CONNECTED,

    /** The connection was lost, and the client is making a new one. */
    RECONNECTING,

    /** The app called `pause()`: there is no connection until it calls `resume()`. */
    PAUSED,

    /** The client was closed for good. */
    DISCONNECTED,
}

/** Whether a member of a room can be reached. */
public enum class PresenceStatus {
    /** The member has a connection. */
    ONLINE,

    /** The member lost their connection, and keeps their seat for the room's grace period. */
    RECONNECTING,

    /** The member is out of the room. */
    LEFT,
}

/** Why a room ended for this client. */
public enum class ClosedReason {
    /** The room was closed for everyone. */
    CLOSED,

    /** The room put this player out. */
    KICKED,

    /** This player is no longer a member, for example after being away for longer than the grace period. */
    REMOVED,

    /** The room is gone: it had no storage, and the server that held it has stopped. */
    LOST,

    /** This client left, with `leave()`. Handlers of `onClosed` are not called for it. */
    LEFT,
}

/**
 * A member of a room.
 *
 * @property player The player's id.
 * @property role The role the room gave the player, if any.
 * @property status Whether the player can be reached.
 */
public class Member(public val player: String, public val role: String?, public val status: PresenceStatus) {
    override fun equals(other: Any?): Boolean =
        other is Member && other.player == player && other.role == role && other.status == status

    override fun hashCode(): Int = (player.hashCode() * 31 + role.hashCode()) * 31 + status.hashCode()

    override fun toString(): String = "Member($player, ${role ?: "no role"}, $status)"
}

/**
 * What a snapshot says beside the room's view.
 *
 * @property members The members of the room.
 * @property you This player's own membership.
 * @property historyGap True when events the room keeps may have been missed and were not replayed before this snapshot:
 * more were missed than one catch-up carries, or the room no longer keeps them. `history()` pages back to the ones still
 * kept.
 */
public class SnapshotInfo(
    public val members: List<Member>,
    public val you: Member,
    public val historyGap: Boolean,
)

/**
 * What an event handler learns about an event beside its data.
 *
 * @property seq The event's position in this player's stream for the room. 0 for a replayed event, which is not part of
 * the stream.
 * @property historyPosition The event's position in the room's history when the room keeps it (`keep: true` on the
 * server); null for others. It is the same for every member, and it only grows.
 * @property replayed True when the event was missed while this client was away and arrives now, before the snapshot that
 * follows it.
 */
public class EventMeta(
    public val seq: Long,
    public val historyPosition: Long? = null,
    public val replayed: Boolean = false,
)

/**
 * An event the room keeps, as a page of history returns it.
 *
 * @property name The event's name.
 * @property position The event's position in the room's history.
 * @property data The event's payload; `JsonNull` when the room sent it without one.
 */
public class HistoryEvent(public val name: String, public val position: Long, public val data: JsonElement)

/**
 * A page of the events a room keeps.
 *
 * @property events The kept events that were sent to this player, oldest first.
 * @property more True when older kept events may still be read with another call.
 */
public class HistoryPage(public val events: List<HistoryEvent>, public val more: Boolean)

/**
 * Why a room ended for this client, and what the room said about it.
 *
 * @property reason Why the room ended.
 * @property message The message the room gave, if any.
 */
public class ClosedInfo(public val reason: ClosedReason, public val message: String? = null)
