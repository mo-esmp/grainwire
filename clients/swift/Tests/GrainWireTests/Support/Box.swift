import Synchronization

/// A variable that a test shares with the closures it hands out.
final class Box<Value: Sendable>: Sendable {
    private let mutex: Mutex<Value>

    init(_ value: Value) {
        mutex = Mutex(value)
    }

    var value: Value {
        get { mutex.withLock { $0 } }
        set { mutex.withLock { $0 = newValue } }
    }

    /// Changes the value in one step.
    @discardableResult
    func change<Result: Sendable>(_ change: (inout Value) -> Result) -> Result { mutex.withLock { change(&$0) } }
}

extension Box<Int> {
    /// Counts one more.
    func next() -> Int {
        change {
            $0 += 1
            return $0
        }
    }
}

extension Box {
    /// A list to add to.
    convenience init<Element>() where Value == [Element] { self.init([]) }

    func add<Element: Sendable>(_ element: Element) where Value == [Element] { change { $0.append(element) } }
}

/// Something that comes later, and for which any number of tasks can wait.
final class Promise<Value: Sendable>: Sendable {
    private struct State {
        var result: Result<Value, any Error>?
        var waiting: [CheckedContinuation<Value, any Error>] = []
    }

    private let state = Mutex(State())

    /// Only the first result counts.
    func complete(_ result: Result<Value, any Error>) {
        let waiting = state.withLock { state in
            if state.result != nil { return [CheckedContinuation<Value, any Error>]() }
            state.result = result
            defer { state.waiting = [] }
            return state.waiting
        }
        for continuation in waiting { continuation.resume(with: result) }
    }

    func value() async throws -> Value {
        try await withCheckedThrowingContinuation { continuation in
            let result = state.withLock { state in
                if state.result == nil { state.waiting.append(continuation) }
                return state.result
            }
            if let result { continuation.resume(with: result) }
        }
    }
}
