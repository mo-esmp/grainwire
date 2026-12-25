import Dispatch

/// The one lane that owns all state of a client: everything that reads or changes it runs here, one piece at a time, in the
/// order in which it was posted. Nothing on the lane waits, and none of the app's code runs on it.
///
/// It is the executor of ``ClientCore``. An actor's own executor may run a later piece of work before an earlier one, and has
/// no way in for code that cannot wait.
protocol Lane: SerialExecutor {
    /// Runs `work` after everything that was posted before it.
    func post(_ work: @escaping @Sendable () -> Void)

    /// Runs `work` once this many milliseconds have passed. The wait may stand still while the device sleeps.
    func post(after milliseconds: Int, _ work: @escaping @Sendable () -> Void) -> any LaneTimer

    /// The time in milliseconds, from any starting point. It goes on while the device sleeps.
    func now() -> Int
}

protocol LaneTimer: Sendable {
    /// The work is not run any more when this is called on the lane before its time.
    func cancel()
}

/// A lane on a queue of its own.
final class QueueLane: Lane {
    private let queue = DispatchQueue(label: "dev.grainwire.client")
    private let start = ContinuousClock.now

    func enqueue(_ job: consuming ExecutorJob) {
        let job = UnownedJob(job)
        queue.async { job.runSynchronously(on: self.asUnownedSerialExecutor()) }
    }

    func checkIsolated() {
        dispatchPrecondition(condition: .onQueue(queue))
    }

    func post(_ work: @escaping @Sendable () -> Void) {
        queue.async(execute: work)
    }

    func post(after milliseconds: Int, _ work: @escaping @Sendable () -> Void) -> any LaneTimer {
        let source = DispatchSource.makeTimerSource(queue: queue)
        // The system may put a wait off a little, to wake the device once for several.
        let leeway = DispatchTimeInterval.milliseconds(min(milliseconds / 10, 500))
        source.schedule(deadline: .now() + .milliseconds(milliseconds), leeway: leeway)
        let timer = Timer(source)
        source.setEventHandler {
            timer.cancel()
            work()
        }
        source.activate()
        return timer
    }

    func now() -> Int {
        let (seconds, attoseconds) = (ContinuousClock.now - start).components
        return Int(seconds) * 1000 + Int(attoseconds / 1_000_000_000_000_000)
    }

    private struct Timer: LaneTimer {
        // Its functions may be called from any thread.
        nonisolated(unsafe) private let source: any DispatchSourceTimer

        init(_ source: any DispatchSourceTimer) {
            self.source = source
        }

        func cancel() { source.cancel() }
    }
}
