import Synchronization

/// A handler the app added. It is not called any more once it was removed, even for what waits for it already.
final class Handler<Function: Sendable>: Sendable {
    let function: Function
    private let removed = Atomic(false)

    init(_ function: Function) {
        self.function = function
    }

    var isRemoved: Bool { removed.load(ordering: .relaxed) }

    func remove() { removed.store(true, ordering: .relaxed) }
}

/// Runs the app's handlers one at a time, in the order they were queued. However slow a handler is, the client keeps reading
/// its connection: what waits for the app waits here, where it is counted.
final class HandlerQueue: Sendable {
    /// A handler call that waits, and its share of the bytes of the message it is for.
    private struct Call {
        let size: Int
        let run: @Sendable () async throws -> Void
    }

    /// How many handlers are called before other tasks get a turn on the same thread.
    private static let turn = 32

    private struct State {
        /// What waits, from `first` on. The calls before it are over.
        var calls: [Call?] = []
        var first = 0
        var bytes = 0
        var isRunning = false
        var isTelling = false

        var count: Int { calls.count - first }

        mutating func next() -> Call? {
            guard first < calls.count else {
                calls.removeAll(keepingCapacity: calls.capacity <= 64)
                first = 0
                return nil
            }

            let call = calls[first]
            calls[first] = nil
            first += 1
            bytes -= call?.size ?? 0
            if first > 64, first * 2 > calls.count {
                calls.removeFirst(first)
                first = 0
            }
            return call
        }
    }

    private let limit: Int
    private let maxBytes: Int
    private let executor: (any TaskExecutor)?
    private let onError: @Sendable (any Error) -> Void
    private let onCaughtUp: @Sendable () -> Void
    private let state = Mutex(State())

    /// - Parameters:
    ///   - limit: How many calls may wait. The queue does not enforce it: callers ask ``hasRoom(for:size:)`` before they queue
    ///     the calls of a message that may be skipped, and queue the few that must not be lost (a closure, a state change)
    ///     regardless.
    ///   - maxBytes: How many bytes the messages those calls are for may have. The same holds for it.
    ///   - executor: Where the handlers run that do not say so themselves. Nil for Swift's own threads.
    ///   - onError: Called with what a handler throws.
    ///   - onCaughtUp: Called once after ``hasCaughtUp()`` was false, when the app has worked off enough.
    init(
        limit: Int,
        maxBytes: Int,
        executor: (any TaskExecutor)?,
        onError: @escaping @Sendable (any Error) -> Void,
        onCaughtUp: @escaping @Sendable () -> Void
    ) {
        self.limit = limit
        self.maxBytes = maxBytes
        self.executor = executor
        self.onError = onError
        self.onCaughtUp = onCaughtUp
    }

    /// Whether the handler calls of one more message, of `size` bytes, may be queued: they fit under the limits, or nothing is
    /// waiting (so a message with more handlers than the limit is not held back for good).
    func hasRoom(for calls: Int, size: Int) -> Bool {
        state.withLock { $0.count == 0 || ($0.count + calls <= limit && $0.bytes + size <= maxBytes) }
    }

    /// What each call counts for when a message of `size` bytes is shared by its `calls`.
    static func share(of size: Int, among calls: Int) -> Int {
        calls == 0 || size == 0 ? 0 : (size - 1) / calls + 1
    }

    /// True once the app has worked off at least half of what may wait. When it has not, `onCaughtUp` tells once it has.
    func hasCaughtUp() -> Bool {
        state.withLock { state in
            state.isTelling = !isHalfDone(state)
            return !state.isTelling
        }
    }

    private func isHalfDone(_ state: borrowing State) -> Bool {
        state.count <= limit / 2 && state.bytes <= maxBytes / 2
    }

    /// Queues a call. `size` is its share of the bytes of the message it is for (see ``share(of:among:)``).
    func add<Function>(
        _ handler: Handler<Function>, size: Int = 0, _ call: @escaping @Sendable (Function) async throws -> Void
    ) {
        let start = state.withLock { state in
            state.calls.append(Call(size: size) { if !handler.isRemoved { try await call(handler.function) } })
            state.bytes += size
            defer { state.isRunning = true }
            return !state.isRunning
        }
        if start { Task(executorPreference: executor) { await self.run() } }
    }

    @concurrent
    private func run() async {
        var called = 0
        while true {
            let (call, tell) = state.withLock { state in
                let call = state.next()
                let tell = state.isTelling && isHalfDone(state)
                if tell { state.isTelling = false }
                if call == nil { state.isRunning = false }
                return (call, tell)
            }

            if tell { onCaughtUp() }
            guard let call else { return }
            do {
                try await call.run()
            } catch {
                onError(error)
            }

            called += 1
            if called % Self.turn == 0 { await Task.yield() }
        }
    }
}
