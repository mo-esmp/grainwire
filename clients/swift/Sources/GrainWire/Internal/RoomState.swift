import Synchronization

/// What the app may read of a room at any time, from any thread.
final class PublishedRoom: Sendable {
    struct Values {
        var view = RawJSON.null
        var members: [Member] = []
        var you: Member?
        var closedReason: ClosedReason?
    }

    private let mutex = Mutex(Values())

    var values: Values { mutex.withLock { $0 } }

    func change(_ change: (inout Values) -> Void) { mutex.withLock { change(&$0) } }
}

/// A room this client has joined, or is joining. It belongs to the lane of its client; what it does is in `ClientCore+Rooms`.
final class RoomState {
    typealias EventFunction = @Sendable (String, RawJSON, EventMeta) async throws -> Void
    typealias SnapshotFunction = @Sendable (RawJSON, SnapshotInfo) async throws -> Void
    typealias PresenceFunction = @Sendable (Member) async throws -> Void
    typealias ClosedFunction = @Sendable (ClosedInfo) async throws -> Void

    struct ReadyWaiter {
        var deadline: Int
        var commandID: String
        /// The call of the app that waits, if it is one.
        var call: Outcome<Void>?
        /// Called with nil once the first snapshot has been processed, or with why there is none.
        var done: ((any Error)?) -> Void
    }

    let key: String
    let published = PublishedRoom()
    let joinData: RawJSON?

    /// True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the client joins
    /// it again, and the server creates it anew if it has to.
    let isPermanent: Bool
    var engine: OrderingEngine

    private var eventHandlers: [String?: [Handler<EventFunction>]] = [:]
    var snapshotHandlers: [Handler<SnapshotFunction>] = []
    var presenceHandlers: [Handler<PresenceFunction>] = []
    var closedHandlers: [Handler<ClosedFunction>] = []

    /// Why the room ended for this client; nil while it has not.
    var closedReason: ClosedReason?

    /// True while this connection is joined to the room on the server, as far as the client knows.
    private(set) var isAttached = false

    /// A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next.
    private var isAccepted = false
    var joinedOnce = false

    /// The user channel was taken away on the server: its place is no use in the channel that replaces it.
    var placeLost = false
    var isSyncing = false
    var syncWaiters: [Outcome<Void>] = []

    /// Called when the rejoin that is under way is over; nil when there is none.
    var rejoinWaiters: [() -> Void]?
    var rejoinDelay: Int
    var nextRejoinAt: Int?

    /// True while the app's handlers are too far behind for this room's calls to be queued.
    var isSkipping = false
    var snapshotAskedAt: Int?

    /// Where history continues without a position: the page ends before this history position. It is the oldest kept event the
    /// app has been given in the incarnation named beside it.
    var pageBefore = 0
    var pageIncarnation: String?

    /// Counts the times a snapshot set `pageBefore` anew. A page asked for before such a reset does not move it afterwards.
    var pageResets = 0

    /// The calls that page without a position, the one that is under way first. They take turns, so that each reads
    /// `pageBefore` after the one before has moved it: two at once would ask for the same page.
    var pages: [() -> Void] = []

    /// Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too.
    var historyGap = false

    /// The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a join). The
    /// sync goes out as soon as the join is over.
    var syncOnceJoined = false
    var readyWaiters: [ReadyWaiter] = []

    init(key: String, joinData: RawJSON? = nil, isPermanent: Bool = false, settings: Settings, now: Int) {
        self.key = key
        self.joinData = joinData
        self.isPermanent = isPermanent
        engine = OrderingEngine(OrderingOptions(gapWait: settings.gapWait, syncInterval: settings.syncInterval), now: now)
        rejoinDelay = settings.reconnectDelay
    }

    /// The handlers of the events with a name, or with nil those of every event.
    subscript(handlersOf name: String?) -> [Handler<EventFunction>] {
        get { eventHandlers[name] ?? [] }
        set { eventHandlers[name] = newValue.isEmpty ? nil : newValue }
    }

    /// Lets go of the app's handlers once nothing is left to call them for. They often hold the room itself.
    func removeHandlers() {
        eventHandlers = [:]
        snapshotHandlers = []
        presenceHandlers = []
        closedHandlers = []
    }

    /// True when the server takes a command from this connection now, as far as the client knows. A handler that is given the
    /// snapshot of a join can send at once: the snapshot comes before the reply.
    var takesCommands: Bool { isAttached || isAccepted }

    func attach() { isAttached = true }

    func accept() { isAccepted = true }

    func detach() {
        isAttached = false
        isAccepted = false
    }

    var isClosed: Bool { closedReason != nil }

    /// True once the server has accepted a join, also while the first snapshot is still on its way. The user channel is joined
    /// on every connection.
    var needsRejoin: Bool { !isClosed && !isAttached && (joinedOnce || isPermanent) }
}
