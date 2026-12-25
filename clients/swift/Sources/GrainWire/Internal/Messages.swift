#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

// The messages on the wire. See docs/protocol.md.

enum Wire {
    /// The CONNACK user property that names the version of the protocol the server speaks. A server that sends no such
    /// property speaks version 1 too: the property came after the first servers.
    static let protocolProperty = "gw-protocol"

    /// The version of the protocol this client speaks.
    static let protocolVersion = "1"

    /// The CONNACK user property with the player id the server took from the credentials.
    static let playerProperty = "gw-player"

    /// The CONNACK user property with which the server offers a user channel.
    static let userChannelProperty = "gw-user-channel"

    /// The user channel's room, as a client names it.
    static let userChannelType = "$user"
    static let userChannelID = "me"

    /// The type of a sequenced event that tells of a member's presence.
    static let presence = "$presence"

    /// The topic the server sends everything for a client to.
    static func inboxTopic(_ clientID: String) -> String { "clients/\(clientID)/inbox" }
}

/// A message the server sent.
enum InboxMessage: Sendable {
    case event(EventMessage)
    case snapshot(SnapshotMessage)
    case reply(ReplyMessage)
    /// The room ended for this player.
    case closed(ClosedInfo)
}

/// A sequenced event: an app event, or `$presence`. `h` is its position in the room's history, when the room keeps it, and
/// `size` how many bytes the message has.
struct EventMessage: Sendable {
    var name: String
    var ri: String
    var se: String
    var seq: Int
    var h: Int?
    var data: RawJSON
    var size: Int
}

/// A kept event as it is sent again: in the catch-up of a snapshot, or in a page of history.
struct KeptEvent: Sendable {
    var name: String
    var h: Int
    var data: RawJSON
}

/// The state of a room as this player may see it, and where their events go on from.
struct SnapshotMessage: Sendable {
    var ri: String
    var se: String
    var at: Int
    var members: [Member]
    var you: Member
    /// The position of the room's newest kept event when the snapshot was made. Nil when the room has kept none.
    var h: Int?
    /// The history position the catch-up was computed from: the one this client sent. Nil when there is no catch-up.
    var after: Int?
    /// The kept events sent to this player after `after`, oldest first.
    var missed: [KeptEvent]
    /// True when kept events between `after` and the first of `missed` may exist and are not in this snapshot.
    var gap: Bool
    var view: RawJSON
    /// How many bytes the message has.
    var size: Int
}

/// The answer to a request.
struct ReplyMessage: Sendable {
    enum Status { case ok, rejected, error }

    var cmd: String?
    var status: Status
    var code: String?
    var reason: String?
    /// With `se` and `at`: which snapshot the server sent just before this reply.
    var ri: String?
    var se: String?
    var at: Int?
    var data: RawJSON
    /// A page of kept events, oldest first, when the request asked for one.
    var events: [KeptEvent]
    /// With `events`: the history position to ask before for the page that precedes this one. Nil when there is none.
    var next: Int?

    /// The value of a successful reply, or the error another one stands for.
    var result: Result<RawJSON, any Error> {
        switch status {
        case .ok: .success(data)
        case .rejected: .failure(GrainWireError.rejected(code: code ?? "rejected", reason: reason))
        case .error: .failure(GrainWireError.failed(code: code ?? "error", reason: reason))
        }
    }
}

extension InboxMessage {
    /// Reads a message from the server, and the key (`type/id`) of the room it is about. Nil for one that is not JSON or lacks
    /// what every message of its type has: a client drops such a message, and the ordering rules make up for it if it
    /// mattered.
    static func read(_ payload: Data) -> (room: String, message: InboxMessage)? {
        guard let fields = JSONScanner.fields(of: payload), let type = fields.string("t"), let room = fields.string("room")
        else { return nil }
        let message: InboxMessage? =
            switch type {
            case "$snapshot": SnapshotMessage(fields, size: payload.count).map(InboxMessage.snapshot)
            case "$reply": .reply(ReplyMessage(fields))
            case "$closed": .closed(ClosedInfo(fields["d"]))
            default: EventMessage(type, fields, size: payload.count).map(InboxMessage.event)
            }
        return message.map { (room, $0) }
    }
}

extension EventMessage {
    fileprivate init?(_ name: String, _ fields: JSONFields, size: Int) {
        guard let ri = fields.string("ri"), let se = fields.string("se"), let seq = fields.integer("seq") else { return nil }
        self.init(name: name, ri: ri, se: se, seq: seq, h: fields.integer("h"), data: fields["d"] ?? .null, size: size)
    }
}

extension SnapshotMessage {
    fileprivate init?(_ fields: JSONFields, size: Int) {
        guard let ri = fields.string("ri"), let se = fields.string("se"), let at = fields.integer("at"),
            let you = Member(fields["you"])
        else { return nil }
        self.init(
            ri: ri, se: se, at: at,
            members: fields["members"].flatMap { JSONScanner.elements(of: $0.data) }?.compactMap(Member.init) ?? [],
            you: you,
            h: fields.integer("h"),
            after: fields.integer("after"),
            missed: KeptEvent.all(fields["missed"]),
            gap: fields.isTrue("gap"),
            view: fields["d"] ?? .null,
            size: size)
    }
}

extension ReplyMessage {
    fileprivate init(_ fields: JSONFields) {
        let status: Status =
            switch fields.string("status") {
            case "ok": .ok
            case "rejected": .rejected
            default: .error
            }
        self.init(
            cmd: fields.string("cmd"),
            status: status,
            code: fields.string("code"),
            reason: fields.string("reason"),
            ri: fields.string("ri"),
            se: fields.string("se"),
            at: fields.integer("at"),
            data: fields["d"] ?? .null,
            events: KeptEvent.all(fields["events"]),
            next: fields.integer("next"))
    }
}

extension KeptEvent {
    /// The kept events of a message, without the entries that have no name or no history position.
    fileprivate static func all(_ value: RawJSON?) -> [KeptEvent] {
        guard let value, let elements = JSONScanner.elements(of: value.data) else { return [] }
        return elements.compactMap { element in
            guard let fields = JSONScanner.fields(of: element.data), let name = fields.string("t"), let h = fields.integer("h")
            else { return nil }
            return KeptEvent(name: name, h: h, data: fields["d"] ?? .null)
        }
    }
}

extension Member {
    /// This member's part of a `$presence` event or a snapshot. Nil when it names no player.
    init?(_ value: RawJSON?) {
        guard let value, let fields = JSONScanner.fields(of: value.data), let player = fields.string("player") else { return nil }
        let status: PresenceStatus =
            switch fields.string("status") {
            case "reconnecting": .reconnecting
            case "left": .left
            default: .online
            }
        self.init(player: player, role: fields.string("role"), status: status)
    }
}

extension ClosedInfo {
    fileprivate init(_ value: RawJSON?) {
        let fields = value.flatMap { JSONScanner.fields(of: $0.data) }
        let reason: ClosedReason =
            switch fields?.string("reason") {
            case "kicked": .kicked
            case "removed": .removed
            case "lost": .lost
            default: .closed
            }
        self.init(reason: reason, message: fields?.string("message"))
    }
}
