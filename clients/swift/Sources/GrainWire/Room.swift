/// A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the room
/// catches up through a fresh snapshot.
///
/// Every member may be used from any thread. Handlers are called one at a time, in order, on Swift's own threads or where a
/// handler says (`@MainActor`), and may call back into the room. A handler that takes long holds up the calls after it. When
/// too many wait (``GrainWireOptions/maxPendingHandlerCalls``), the room skips ahead: it calls no handlers until the app has
/// caught up, and then carries on from a fresh snapshot.
///
/// What a handler is given is JSON, read as the type it asks for with ``GrainWireOptions/decoder``. A handler without a type
/// gets it as it came, as ``RawJSON``.
///
/// Copies of a room stand for the same room.
public struct Room: Sendable {
    /// The room's type, as in `[RoomType("chess")]` on the server.
    public let type: String

    /// The room's id among the rooms of its type.
    public let id: String

    let core: ClientCore
    let state: LaneBound<RoomState>
    private let published: PublishedRoom

    init(core: ClientCore, state: LaneBound<RoomState>, type: String, id: String) {
        self.core = core
        self.state = state
        self.type = type
        self.id = id
        published = state.published
    }

    /// Type and id together: `type/id`.
    public var key: String { "\(type)/\(id)" }

    // MARK: - The room as it is

    /// The latest snapshot of the room as this player may see it. Events are not applied to it: that is the app's job.
    /// `null` when the room shows nothing.
    public var view: RawJSON { published.values.view }

    /// The latest ``view``, read as a type of the app's own.
    public func view<View: Decodable>(as type: View.Type = View.self) throws -> View {
        try core.decode(type, view)
    }

    /// The members of the room, kept up to date from presence events.
    public var members: [Member] { published.values.members }

    /// This player's own membership (role, status).
    public var you: Member? { published.values.you }

    /// Why the room ended for this client; nil while it has not.
    public var closedReason: ClosedReason? { published.values.closedReason }

    /// True once the room has ended for this client.
    public var isClosed: Bool { closedReason != nil }

    // MARK: - Handlers

    /// Calls `handler` for every app event with this name, in order.
    ///
    /// - Parameter type: What the event's data is read as.
    @discardableResult
    public func on<Payload: Decodable & Sendable>(
        _ name: String,
        as type: Payload.Type = Payload.self,
        _ handler: @escaping @Sendable (_ data: Payload, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        // Not the client: it keeps this handler, and each would keep the other.
        on(name) { [decoder = core.settings.decoder] data, meta in
            try await handler(data.decode(using: decoder), meta)
        }
    }

    /// Calls `handler` for every app event with this name, in order, with the event's data as it came.
    @discardableResult
    public func on(
        _ name: String,
        _ handler: @escaping @Sendable (_ data: RawJSON, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        let function: RoomState.EventFunction = { _, data, meta in try await handler(data, meta) }
        return core.add(function, to: \.[handlersOf: name], of: state)
    }

    /// Calls `handler` for every app event, in order, after the handlers of the event's name.
    @discardableResult
    public func onAny(
        _ handler: @escaping @Sendable (_ name: String, _ data: RawJSON, _ meta: EventMeta) async throws -> Void
    ) -> HandlerRegistration {
        core.add(handler, to: \.[handlersOf: nil], of: state)
    }

    /// Calls `handler` with every snapshot: after joining, after a reconnect, and whenever the room had to catch up. If the room
    /// has a snapshot already, the handler is called with it first.
    ///
    /// Treat a snapshot as "this is the state now": it carries the effects of events that may never have been given to a
    /// handler.
    ///
    /// - Parameter type: What the room's view is read as.
    @discardableResult
    public func onSnapshot<View: Decodable & Sendable>(
        as type: View.Type = View.self,
        _ handler: @escaping @Sendable (_ view: View, _ info: SnapshotInfo) async throws -> Void
    ) -> HandlerRegistration {
        onSnapshot { [decoder = core.settings.decoder] view, info in try await handler(view.decode(using: decoder), info) }
    }

    /// Calls `handler` with every snapshot, with the room's view as it came. See ``onSnapshot(as:_:)``.
    @discardableResult
    public func onSnapshot(
        _ handler: @escaping @Sendable (_ view: RawJSON, _ info: SnapshotInfo) async throws -> Void
    ) -> HandlerRegistration {
        core.addSnapshotHandler(handler, of: state)
    }

    /// Calls `handler` when a member joins, drops (``PresenceStatus/reconnecting``), comes back (``PresenceStatus/online``),
    /// leaves, or changes role.
    @discardableResult
    public func onPresence(_ handler: @escaping @Sendable (_ member: Member) async throws -> Void) -> HandlerRegistration {
        core.add(handler, to: \.presenceHandlers, of: state)
    }

    /// Calls `handler` once when the room ends for this client: closed, kicked, removed, or lost on the server.
    @discardableResult
    public func onClosed(_ handler: @escaping @Sendable (_ info: ClosedInfo) async throws -> Void) -> HandlerRegistration {
        core.add(handler, to: \.closedHandlers, of: state)
    }

    // MARK: - Requests

    /// Sends a command, and returns once it has committed.
    ///
    /// - Parameters:
    ///   - name: The command's name.
    ///   - data: What the command takes, if anything.
    ///   - timeout: How long to wait for the reply, 5 minutes at most; ``GrainWireOptions/requestTimeout`` when it is nil.
    ///
    /// Throws ``GrainWireError/rejected(code:reason:)`` when the room refused it, ``GrainWireError/failed(code:reason:)`` when
    /// it could not be processed, and ``GrainWireError/outcomeUnknown(commandID:)`` when no reply arrived in time, or
    /// before the client was closed. It is sent again with the same command id until then, so it cannot run twice. Throws
    /// ``GrainWireError/notConnected``, ``GrainWireError/roomClosed(_:)`` and ``GrainWireError/notSent(_:)`` when it was not
    /// sent at all.
    ///
    /// When the task is cancelled, the client stops waiting; the command may still be applied.
    public func request(_ name: String, _ data: (any Encodable)? = nil, timeout: Duration? = nil) async throws {
        _ = try await request(name, json: data.map { try core.encode($0) }, timeout: timeout)
    }

    /// Sends a command, and returns what its handler on the server returned, read as `type`. See
    /// ``request(_:_:timeout:)``.
    public func request<Result: Decodable>(
        _ name: String,
        _ data: (any Encodable)? = nil,
        as type: Result.Type,
        timeout: Duration? = nil
    ) async throws -> Result {
        try core.decode(type, try await request(name, json: data.map { try core.encode($0) }, timeout: timeout))
    }

    /// Sends a command with JSON the app has already, and returns what its handler on the server returned: `null` when it
    /// returned nothing. See ``request(_:_:timeout:)``.
    public func request(_ name: String, json: RawJSON?, timeout: Duration? = nil) async throws -> RawJSON {
        try await core.request(state, name, json, timeout: timeout)
    }

    /// Sends a command without waiting for a reply. Throws ``GrainWireError/notConnected``, ``GrainWireError/roomClosed(_:)``
    /// or ``GrainWireError/notSent(_:)`` when it was not sent. Up to 1,000 messages wait for a slow connection; `notSent` then says
    /// that this one was not taken.
    ///
    /// `notConnected` means that there is no connection, or that there is a new one and the room has not been joined again on it
    /// yet. That can be so while the client's state is ``ClientState/connected``, also in a handler of the state. A request
    /// waits for the room instead.
    public func send(_ name: String, _ data: (any Encodable)? = nil) async throws {
        try await send(name, json: data.map { try core.encode($0) })
    }

    /// Sends a command with JSON the app has already. See ``send(_:_:)``.
    public func send(_ name: String, json: RawJSON?) async throws {
        try await core.send(state, name, json)
    }

    /// Reads a page of the events the room keeps (`keep: true` on the server), backwards. A page holds the kept events that were
    /// sent to this player, oldest first; they are returned, not passed to the event handlers.
    ///
    /// Without `before` the pages follow one another: the first call returns the kept events just before the ones this room has
    /// given the app since it joined, and each further call the page before that, so nothing is returned twice. After a
    /// snapshot with `historyGap` the calls start again just before the events that were replayed with it.
    ///
    /// - Parameters:
    ///   - limit: The most events to return, 1 to 100. The server returns 50 when it is nil, and fewer when their payloads are
    ///     large.
    ///   - before: Return the page that ends before this history position.
    ///
    /// Fails like ``request(_:_:timeout:)``, and with ``GrainWireError/invalidArgument(_:)`` when an argument is out of its
    /// range.
    public func history(limit: Int? = nil, before: Int? = nil) async throws -> HistoryPage {
        try await core.history(state, limit: limit, before: before)
    }

    /// Checks this room against the server now, instead of waiting for the next automatic check.
    public func sync() async throws {
        try await core.sync(state)
    }

    /// Stops following the room on this connection. The player stays a member until the server's grace period ends.
    public func leave() async throws {
        try await core.leave(state)
    }
}

extension Room: Hashable {
    public static func == (left: Room, right: Room) -> Bool { left.published === right.published }

    public func hash(into hasher: inout Hasher) { hasher.combine(ObjectIdentifier(published)) }
}

extension Room: CustomStringConvertible {
    public var description: String { "Room(\(key))" }
}
