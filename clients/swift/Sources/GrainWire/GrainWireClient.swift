#if canImport(FoundationEssentials)
public import FoundationEssentials
#else
public import Foundation
#endif
import Synchronization

/// A client with a connection to a GrainWire gateway. Get one with ``connect(url:token:options:onUserChannel:)``.
///
/// Every member may be used from any thread. The app's handlers are called one at a time, in order: on Swift's own threads, or
/// where a handler says, such as `{ @MainActor move, meta in … }`.
///
/// The client works until ``close()``, also when the app has let go of it.
public final class GrainWireClient: Sendable {
    /// Gets the token for an attempt to connect; nil to connect without one.
    public typealias TokenProvider = @concurrent @Sendable () async throws -> String?

    let core: ClientCore

    /// The MQTT client id.
    public var clientID: String { core.settings.clientID }

    /// Whether the client has a connection.
    public var state: ClientState { core.published.withLock { $0.state } }

    /// The player id the server took from the credentials.
    public var playerID: String? { core.published.withLock { $0.playerID } }

    /// This user's channel: notices the server sends the user outside any room. Nil when the server of the current connection
    /// does not offer one; the channel and its handlers stay, and come back with a connection to a server that offers it. The
    /// client joins it as part of every such connection. Handlers added here miss the notices of the first join; add them in
    /// `onUserChannel` of ``connect(url:token:options:onUserChannel:)`` to get those too.
    public var user: UserChannel? {
        core.published.withLock { $0.userChannelOffered } ? UserChannel(core) : nil
    }

    init(_ core: ClientCore) {
        self.core = core
    }

    /// Connects to a gateway. The client then keeps the connection up: it reconnects by itself until ``close()``.
    ///
    /// - Parameters:
    ///   - url: The gateway's address, such as `wss://example.com/mqtt`.
    ///   - token: Called for every attempt to connect, so that each one has a token that is still valid. What it throws fails
    ///     the first connection, and makes a later one try again.
    ///   - options: How the client behaves.
    ///   - onUserChannel: Adds the handlers of the user channel before the first connection, so that they miss nothing.
    ///
    /// Throws ``GrainWireError/connectFailed(_:reasonCode:)`` when the connection cannot be made, and
    /// ``GrainWireError/invalidArgument(_:)`` when the address or an option is not one the client takes.
    public static func connect(
        url: URL,
        token: TokenProvider? = nil,
        options: GrainWireOptions = GrainWireOptions(),
        onUserChannel: (UserChannel) -> Void = { _ in }
    ) async throws -> GrainWireClient {
        let settings = try Settings(url: url, token: token, options: options)
        let core = ClientCore(settings: settings, transport: MQTTNIOTransport(), lane: QueueLane())
        return try await connect(core, onUserChannel: onUserChannel)
    }

    static func connect(_ core: ClientCore, onUserChannel: (UserChannel) -> Void = { _ in }) async throws -> GrainWireClient {
        onUserChannel(UserChannel(core))
        try await core.start()
        return GrainWireClient(core)
    }

    /// Calls `handler` whenever ``state`` changes.
    @discardableResult
    public func onStateChange(_ handler: @escaping @Sendable (_ state: ClientState) async throws -> Void) -> HandlerRegistration {
        core.onStateChange(handler)
    }

    /// Joins a room, and creates it when `create` is set and it does not exist. Returns once the first snapshot has been
    /// processed, so the room has its `view`, `members` and `you`. Joining a room this client is already in returns the same
    /// room. Calls for the same room at the same time share one join: it is made with the arguments of the first, once that
    /// call has added its handlers.
    ///
    /// - Parameters:
    ///   - type: The room's type, as in `[RoomType("chess")]` on the server.
    ///   - id: The room's id among the rooms of its type.
    ///   - create: Create the room when it does not exist.
    ///   - options: The room's settings, used only when the room is created.
    ///   - data: What the app sends with the join, such as a role or an invite code. It is sent again when the client joins
    ///     again after a reconnect.
    ///   - handlers: Adds the room's handlers before the join is sent. Handlers that are added later, to the room this
    ///     returns, miss the events that arrive in between.
    ///
    /// Throws ``GrainWireError/rejected(code:reason:)`` when the room refuses, ``GrainWireError/failed(code:reason:)`` when it
    /// cannot be joined, and ``GrainWireError/outcomeUnknown(commandID:)`` when no reply arrived in time or no snapshot
    /// followed it: the player may then be a member of the room, and joining again is safe. Throws
    /// ``GrainWireError/notSent(_:)`` when the server does not take requests at the QoS of ``GrainWireOptions/commandQoS``, and
    /// ``GrainWireError/invalidArgument(_:)`` when `type` or `id` is not 1 to 128 characters of `A-Z a-z 0-9 _ . ~ -`.
    public func join(
        _ type: String,
        id: String,
        create: Bool = false,
        options: (any Encodable)? = nil,
        data: (any Encodable)? = nil,
        handlers: (Room) -> Void = { _ in }
    ) async throws -> Room {
        // Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
        try requireName(type, "type")
        try requireName(id, "id")
        let options = try options.map { try core.encode($0) }
        let (state, isFirst) = try await core.roomToJoin(
            "\(type)/\(id)", create: create, options: options, data: try data.map { try core.encode($0) })
        let room = Room(core: core, state: state, type: type, id: id)
        handlers(room)
        try await core.join(state, isFirst: isFirst)
        return room
    }

    /// Closes the connection until ``resume()``, and tells the server so at once. For an app that goes to the background: the
    /// system will suspend it there, and the connection would die unnoticed. The rooms stay, and so does the player's seat
    /// for the room's grace period on the server. Requests in flight wait, and are sent again after `resume()` unless their
    /// time is up by then. Does nothing when the client is paused or closed already.
    public func pause() {
        core.post { $0.pause() }
    }

    /// Connects again after ``pause()``. Without a pause it checks the connection there is, or tries again at once when the
    /// client is reconnecting: call it when the app comes to the foreground, or when the network has changed. Every room then
    /// catches up with what it missed. Does nothing when the client is closed.
    public func resume() {
        core.post { $0.resume() }
    }

    /// Closes the connection for good. A request that was sent and has no reply yet fails with
    /// ``GrainWireError/outcomeUnknown(commandID:)``, everything else that waits with ``GrainWireError/notConnected``.
    public func close() {
        core.post { $0.close() }
    }
}
