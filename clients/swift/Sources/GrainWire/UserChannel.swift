/// This user's channel: notices the server sends the user outside any room (`IRoomCommands.SendToUserAsync` on the server),
/// such as an invite or a message in a chat the user does not have open. Every connection of the user that has the channel open
/// gets them, in order, each once. Get it from ``GrainWireClient/user`` or in `onUserChannel` of
/// ``GrainWireClient/connect(url:token:options:onUserChannel:)``; there is nothing to join or leave.
///
/// The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new client gets
/// the notices the server still keeps for the user, and a client that comes back gets those kept since it left, marked as
/// replayed, before newer ones. One catch-up carries at most 100 notices; `historyGap` then says so, and
/// ``history(limit:before:)`` reads older ones. The channel never closes for the client: if the server loses it, the client
/// joins again.
public struct UserChannel: Sendable {
    private let room: Room

    init(_ core: ClientCore) {
        room = Room(core: core, state: core.userRoom, type: Wire.userChannelType, id: Wire.userChannelID)
    }

    /// Calls `handler` for every notice with this name, in order.
    ///
    /// - Parameter type: What the notice's data is read as.
    @discardableResult
    public func on<Payload: Decodable & Sendable>(
        _ name: String,
        as type: Payload.Type = Payload.self,
        _ handler: @escaping @Sendable (_ data: Payload, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        room.on(name, as: type, handler)
    }

    /// Calls `handler` for every notice with this name, in order, with the notice's data as it came.
    @discardableResult
    public func on(
        _ name: String,
        _ handler: @escaping @Sendable (_ data: RawJSON, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        room.on(name, handler)
    }

    /// Calls `handler` for every notice, in order, after the handlers of the notice's name.
    @discardableResult
    public func onAny(
        _ handler: @escaping @Sendable (_ name: String, _ data: RawJSON, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        room.onAny(handler)
    }

    /// Calls `handler` each time the client has (re)joined the channel and caught up: after the first join, after a reconnect,
    /// and whenever it had to catch up. Notices may have been missed before it; when `historyGap` is true, kept notices were,
    /// and ``history(limit:before:)`` reads them. If the channel has caught up already, the handler is called first with that.
    @discardableResult
    public func onSnapshot(_ handler: @escaping @Sendable (_ info: SnapshotInfo) async throws -> Void) -> HandlerRegistration {
        room.onSnapshot { (_: RawJSON, info) in try await handler(info) }
    }

    /// Reads a page of the notices the server kept for this user (`keep: true`), backwards, oldest first in the page. They are
    /// returned, not passed to the handlers. See ``Room/history(limit:before:)``. Waits for the channel's first snapshot: pages
    /// without `before` continue from where it starts. Throws ``GrainWireError/notConnected`` when there is no connection,
    /// or when its server does not offer the channel.
    public func history(limit: Int? = nil, before: Int? = nil) async throws -> HistoryPage {
        try await room.core.waitUntilReady(room.state)
        return try await room.history(limit: limit, before: before)
    }

    /// Checks the channel against the server now, instead of waiting for the next automatic check.
    public func sync() async throws {
        try await room.sync()
    }
}
