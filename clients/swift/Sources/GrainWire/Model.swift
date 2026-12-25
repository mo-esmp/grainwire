/// Whether a client has a connection.
@nonexhaustive
public enum ClientState: Sendable {
    /// Connected. Requests can be sent.
    case connected
    /// The connection was lost, and the client is making a new one.
    case reconnecting
    /// The app called ``GrainWireClient/pause()``: there is no connection until it calls ``GrainWireClient/resume()``.
    case paused
    /// The client was closed for good.
    case disconnected
}

/// Whether a member of a room can be reached.
@nonexhaustive
public enum PresenceStatus: Sendable {
    /// The member has a connection.
    case online
    /// The member lost their connection, and keeps their seat for the room's grace period.
    case reconnecting
    /// The member is out of the room.
    case left
}

/// Why a room ended for this client.
@nonexhaustive
public enum ClosedReason: Sendable {
    /// The room was closed for everyone.
    case closed
    /// The room put this player out.
    case kicked
    /// This player is no longer a member, for example after being away for longer than the grace period.
    case removed
    /// The room is gone: it had no storage, and the server that held it has stopped.
    case lost
    /// This client left, with ``Room/leave()``. Handlers of ``Room/onClosed(_:)`` are not called for it.
    case left
}

/// A member of a room.
public struct Member: Sendable, Hashable {
    /// The player's id.
    public let player: String
    /// The role the room gave the player, if any.
    public let role: String?
    /// Whether the player can be reached.
    public let status: PresenceStatus

    public init(player: String, role: String? = nil, status: PresenceStatus) {
        self.player = player
        self.role = role
        self.status = status
    }
}

/// What a snapshot says beside the room's view.
public struct SnapshotInfo: Sendable, Hashable {
    /// The members of the room.
    public let members: [Member]
    /// This player's own membership.
    public let you: Member
    /// True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed than
    /// one catch-up carries, or the room no longer keeps them. ``Room/history(limit:before:)`` pages back to the ones still
    /// kept.
    public let historyGap: Bool

    public init(members: [Member], you: Member, historyGap: Bool = false) {
        self.members = members
        self.you = you
        self.historyGap = historyGap
    }
}

/// What an event handler learns about an event beside its data.
public struct EventMeta: Sendable, Hashable {
    /// The event's position in this player's stream for the room. 0 for a replayed event, which is not part of the stream.
    public let seq: Int
    /// The event's position in the room's history when the room keeps it (`keep: true` on the server); nil for others. It is
    /// the same for every member, and it only grows.
    public let historyPosition: Int?
    /// True when the event was missed while this client was away and arrives now, before the snapshot that follows it.
    public let replayed: Bool

    public init(seq: Int, historyPosition: Int? = nil, replayed: Bool = false) {
        self.seq = seq
        self.historyPosition = historyPosition
        self.replayed = replayed
    }
}

/// An event the room keeps, as a page of history returns it.
public struct HistoryEvent: Sendable, Hashable {
    /// The event's name.
    public let name: String
    /// The event's position in the room's history.
    public let position: Int
    /// The event's payload; `null` when the room sent it without one.
    public let data: RawJSON

    public init(name: String, position: Int, data: RawJSON = .null) {
        self.name = name
        self.position = position
        self.data = data
    }
}

/// A page of the events a room keeps.
public struct HistoryPage: Sendable, Hashable {
    /// The kept events that were sent to this player, oldest first.
    public let events: [HistoryEvent]
    /// True when older kept events may still be read with another call.
    public let more: Bool

    public init(events: [HistoryEvent], more: Bool) {
        self.events = events
        self.more = more
    }
}

/// Why a room ended for this client, and what the room said about it.
public struct ClosedInfo: Sendable, Hashable {
    /// Why the room ended.
    public let reason: ClosedReason
    /// The message the room gave, if any.
    public let message: String?

    public init(reason: ClosedReason, message: String? = nil) {
        self.reason = reason
        self.message = message
    }
}
