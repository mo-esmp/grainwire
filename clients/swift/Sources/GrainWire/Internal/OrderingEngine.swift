/// The times and limits of an ``OrderingEngine``. All times are in milliseconds.
struct OrderingOptions {
    /// How long to wait for a missing event before asking the server for a snapshot.
    var gapWait = 250
    /// A room that has been silent this long is checked against the server.
    var syncInterval = 15_000
    /// Minimum time between two sync requests while the client is still behind.
    var syncRetry = 2_000
    /// Events held while waiting for a missing one.
    var maxBuffered = 2_000
    /// The most bytes those events may have. One event is held whatever its size.
    var maxBufferedBytes = 16 * 1_048_576
}

/// What the client does with something that arrived, or because time has passed.
enum OrderingAction {
    /// Give the app a snapshot.
    case apply(AppliedSnapshot)
    /// Give the app an event.
    case give(EventMessage)
    /// Ask the server whether the client is where the room is.
    case sync
}

struct AppliedSnapshot {
    var snapshot: SnapshotMessage
    /// The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the snapshot.
    var replayed: [KeptEvent]
    /// True when kept events may have been missed that are not in `replayed`.
    var historyGap: Bool
    /// The client's place in the room's history before this snapshot. A caller that does not give the app the snapshot and its
    /// replayed events passes it, plus one, to ``OrderingEngine/historyNotGiven(from:)``.
    var place: Int
}

/// How far a client has got in a room's stream, as a sync request names it.
struct StreamPosition: Equatable {
    var ri: String?
    var se: String?
    var seq: Int
    /// The client's place in the room's history: the position of the last kept event the app was given. Nil when there is
    /// nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
    var h: Int?
}

/// Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see: a
/// snapshot, then that player's events in order, each exactly once. It does no I/O and owns no timers: callers pass in the
/// current time and act on the returned actions. That keeps it testable against any network behaviour.
///
/// A port of `clients/ts/src/ordering.ts`, with the rules for a queue of handler calls of the .NET client; the traces in
/// `docs/protocol-golden/ordering` hold all of them to the same rules. One room has one engine.
struct OrderingEngine {
    private struct Stream: Equatable {
        var ri: String
        var se: String
    }

    private static let maxRetired = 16
    private static let never = -(1 << 52)

    private let options: OrderingOptions
    private var retired: [Stream] = []
    private var buffer: [EventMessage] = []
    private var bufferedBytes = 0
    private var refused: SnapshotMessage?
    private var stream: Stream?
    private var position = 0
    private var waitingSince: Int?
    private var lastSyncAt = never
    private var lastActivityAt: Int

    /// The position of the newest kept event applied, or of the newest snapshot applied, whichever is later. It belongs to the
    /// incarnation the client follows.
    private var history = 0

    /// The lowest position of a kept event that was applied here but never given to the app (see `historyNotGiven`).
    private var notGivenFrom: Int?

    /// A snapshot that was held back because applying it could have skipped kept events (see `receive(snapshot:)`).
    private var held: SnapshotMessage?

    init(_ options: OrderingOptions = OrderingOptions(), now: Int) {
        self.options = options
        lastActivityAt = now
    }

    /// The client's place in the room's history: the position of the last kept event the app was given.
    private var place: Int { notGivenFrom.map { min($0 - 1, history) } ?? history }

    /// What the client has processed so far; sent with a sync request.
    var current: StreamPosition {
        // A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
        let h = place > 0 || held != nil || notGivenFrom != nil ? place : nil
        return StreamPosition(ri: stream?.ri, se: stream?.se, seq: position, h: h)
    }

    /// True once the client has a snapshot of the room.
    var isReady: Bool { stream != nil }

    /// The first moment at which `tick` asks for a sync if nothing arrives before, or nil when it will not ask.
    var nextTick: Int? {
        let waitsUntil = held != nil ? Self.never : waitingSince.map { $0 + options.gapWait }
        let behind = waitsUntil.map { max($0, lastSyncAt + options.syncRetry) }
        let idle = isReady ? max(lastActivityAt, lastSyncAt) + options.syncInterval : nil
        guard let behind, let idle else { return behind ?? idle }
        return min(behind, idle)
    }

    /// Says that the app was not given the kept events from history position `from` on, although they were applied here: the
    /// caller dropped their handler calls. The place the client names to the server goes back to just before them, and stays
    /// there until a snapshot's catch-up has brought them again.
    mutating func historyNotGiven(from: Int) {
        notGivenFrom = min(from, notGivenFrom ?? from)
    }

    /// Call when a snapshot should have arrived (after a successful join) but may have been lost.
    mutating func expectBaseline(now: Int) {
        if !isReady { waitingSince = waitingSince ?? now }
    }

    mutating func receive(_ snapshot: SnapshotMessage, now: Int) -> [OrderingAction] {
        lastActivityAt = now
        refused = nil
        if isReady {
            let stream = Stream(ri: snapshot.ri, se: snapshot.se)
            if stream == self.stream {
                // An older baseline of the stream we are already following would move the app backwards.
                if snapshot.at < position { return [] }
            } else if retired.contains(stream) {
                // A stream the client has left does not come back, so this snapshot was on its way for a long time. Following
                // it would show the app an old state, and events it already has a second time. It is kept for the one case in
                // which the server says otherwise (see `confirmResynced`).
                refused = snapshot
                return []
            }

            if couldHideKeptEvents(snapshot) {
                // Held back, and the room is asked with the place; its answer carries the catch-up (see `confirmInSync` for
                // the other answer).
                held = snapshot
                lastSyncAt = now
                return [.sync]
            }
        }

        return accept(snapshot, now: now)
    }

    mutating func receive(_ event: EventMessage, now: Int) -> [OrderingAction] {
        lastActivityAt = now

        // Before any snapshot, or from another epoch or incarnation: it can only be placed once a snapshot arrives.
        guard isCurrent(event) else {
            hold(event)
            waitingSince = waitingSince ?? now
            return []
        }

        if event.seq <= position { return [] }

        if event.seq == position + 1 {
            advance(to: event)
            var actions = [OrderingAction.give(event)]
            if buffer.isEmpty {
                waitingSince = nil
                return actions
            }

            drain(&actions)
            updateWaiting(now: now)
            return actions
        }

        // A gap. Hold the event and give the missing ones a moment to arrive.
        hold(event)
        waitingSince = waitingSince ?? now
        return []
    }

    /// The server answered a sync with "in-sync": this stream is the current one and nothing up to `seq` is missing. Returns
    /// what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied now.
    mutating func confirmInSync(now: Int) -> [OrderingAction] {
        lastActivityAt = now

        // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is current.
        // Keeping it would make the client ask for a sync again and again. Later events of this stream were sent after the
        // server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
        dropStale()

        // A snapshot was held back because kept events might have been missed. The server says the client has every event sent
        // to it, so none was: the events in between arrived while the sync was on its way. The snapshot's history position is
        // then the client's place, and the snapshot is applied unless it is older than where the client is by now. Not so
        // while the app is owed kept events it was not given (`historyNotGiven`): "in sync" speaks of what arrived here, not
        // of what reached the app, and applying the snapshot would write the debt off. The held snapshot is dropped, and the
        // caller's next snapshot, asked for with the place, pays it.
        let held = held
        self.held = nil
        if let held, notGivenFrom == nil, Stream(ri: held.ri, se: held.se) == stream {
            if held.at >= position { return accept(held, now: now) }
            history = max(history, held.h ?? 0)
        }

        updateWaiting(now: now)
        return []
    }

    /// The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and the reply
    /// says which one (`ri`, `se`, `at`; nil where the reply has none). If that very snapshot was refused because it belongs to
    /// a stream the client had left, the client was wrong about which of the two streams is over (it had followed a late
    /// snapshot of an epoch it had never seen), and the snapshot is applied after all.
    mutating func confirmResynced(ri: String?, se: String?, at: Int?, now: Int) -> [OrderingAction] {
        // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and a
        // late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply
        // names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
        guard let refused, refused.ri == ri, refused.se == se, refused.at == at else { return [] }
        if couldHideKeptEvents(refused) {
            // The sync named no place, since the client has seen no kept event. The next one does, and `tick` sends it.
            held = refused
            self.refused = nil
            return []
        }

        return accept(refused, now: now)
    }

    /// Call when `nextTick` has come. Returns a sync action when the client should check itself against the server.
    mutating func tick(now: Int) -> [OrderingAction] {
        guard let nextTick, now >= nextTick else { return [] }
        lastSyncAt = now
        return [.sync]
    }

    private func isCurrent(_ event: EventMessage) -> Bool {
        event.se == stream?.se && event.ri == stream?.ri
    }

    /// True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know that
    /// place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the very position
    /// the client has reached, and the app was given all of it: then every event sent to this player is here already.
    private func couldHideKeptEvents(_ snapshot: SnapshotMessage) -> Bool {
        guard let stream, snapshot.ri == stream.ri, snapshot.after == nil, (snapshot.h ?? 0) > place else { return false }
        return !(snapshot.se == stream.se && snapshot.at == position && notGivenFrom == nil)
    }

    private mutating func advance(to event: EventMessage) {
        position = event.seq
        if let h = event.h, h > history { history = h }
    }

    private mutating func accept(_ snapshot: SnapshotMessage, now: Int) -> [OrderingAction] {
        // The place belongs to an incarnation: a room created again under the same id starts its history over.
        let known = snapshot.ri == stream?.ri
        let place = known ? place : 0

        // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the catch-up
        // when the room says so, or when the catch-up was computed from a later place than the client's.
        let replayed = snapshot.after == nil ? [] : snapshot.missed.filter { $0.h > place }
        let historyGap = snapshot.after.map { snapshot.gap || $0 > place } ?? false

        // The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way for a
        // long time says nothing of it. Only another incarnation writes it off.
        let covered = snapshot.h ?? 0
        notGivenFrom = known && covered < history ? notGivenFrom.map { max($0, covered + 1) } : nil
        history = max(known ? history : 0, covered)
        held = nil

        let stream = Stream(ri: snapshot.ri, se: snapshot.se)
        if let left = self.stream, left != stream {
            // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way for as
            // long as it takes a room to restart that often.
            retired.append(left)
            if retired.count > Self.maxRetired { retired.removeFirst() }
        }

        retired.removeAll { $0 == stream }
        refused = nil
        self.stream = stream
        position = snapshot.at
        dropStale()

        var actions = [
            OrderingAction.apply(AppliedSnapshot(snapshot: snapshot, replayed: replayed, historyGap: historyGap, place: place))
        ]
        drain(&actions)
        updateWaiting(now: now)
        if notGivenFrom != nil {
            // Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
            lastSyncAt = now
            actions.append(.sync)
        }
        return actions
    }

    /// Keeps only the held events that can still follow in the current stream.
    private mutating func dropStale() {
        if buffer.isEmpty { return }
        buffer = buffer.filter { isCurrent($0) && $0.seq > position }
        bufferedBytes = buffer.reduce(0) { $0 + $1.size }
    }

    /// Takes one event out of the buffer.
    private mutating func take(_ index: Int) -> EventMessage {
        let event = buffer.remove(at: index)
        bufferedBytes -= event.size
        return event
    }

    private mutating func hold(_ event: EventMessage) {
        if buffer.contains(where: { $0.seq == event.seq && $0.se == event.se && $0.ri == event.ri }) { return }
        buffer.append(event)
        bufferedBytes += event.size
        while buffer.count > options.maxBuffered || (bufferedBytes > options.maxBufferedBytes && buffer.count > 1) {
            _ = take(0)
        }
    }

    private mutating func drain(_ actions: inout [OrderingAction]) {
        while let index = buffer.firstIndex(where: { $0.seq == position + 1 && isCurrent($0) }) {
            let event = take(index)
            advance(to: event)
            actions.append(.give(event))
        }
    }

    private mutating func updateWaiting(now: Int) {
        waitingSince = buffer.isEmpty ? nil : waitingSince ?? now
    }
}
