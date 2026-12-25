/// What a call from the app waits for. It is completed once; anything after that is ignored. It belongs to the lane.
final class Outcome<Value: Sendable> {
    private var continuation: CheckedContinuation<Value, any Error>?
    private var result: Result<Value, any Error>?

    /// What to do on the lane when the caller is cancelled before the outcome is there. Not kept once it is there: a call can be
    /// over before this is set, and what this holds may hold the outcome.
    var onCancel: (() -> Void)? {
        didSet { if isComplete { onCancel = nil } }
    }

    var isComplete: Bool { result != nil }

    func complete(_ result: Result<Value, any Error>) {
        guard self.result == nil else { return }
        self.result = result
        onCancel = nil
        continuation?.resume(with: result)
        continuation = nil
    }

    func succeed(_ value: Value) { complete(.success(value)) }

    func fail(_ error: any Error) { complete(.failure(error)) }

    fileprivate func wait(_ continuation: CheckedContinuation<Value, any Error>) {
        if let result { continuation.resume(with: result) } else { self.continuation = continuation }
    }

    fileprivate func cancel() {
        let onCancel = onCancel
        fail(CancellationError())
        onCancel?()
    }
}

extension Outcome where Value == Void {
    func succeed() { succeed(()) }
}

extension ClientCore {
    /// Runs `start`, and waits until the outcome it is given is complete. What it throws is thrown here.
    func outcome<Value: Sendable>(_ start: (Outcome<Value>) throws -> Void) async throws -> Value {
        try Task.checkCancellation()
        let outcome = Outcome<Value>()
        do { try start(outcome) } catch { outcome.fail(error) }
        let bound = LaneBound(outcome)
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { outcome.wait($0) }
        } onCancel: {
            post { bound.value(on: $0).cancel() }
        }
    }
}
