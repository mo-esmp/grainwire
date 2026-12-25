import Synchronization

@testable import GrainWire

/// Runs a client and the code of a test on one thread, in one order, in time that passes when the test says so. It is where
/// the client's actor runs, and the tasks that would run on Swift's own threads.
final class VirtualTime: TaskExecutor, Lane {
    private struct State {
        var time = 0
        var asleep = 0
        var ready: [@Sendable () -> Void] = []
        var timers: [(moment: Int, order: Int, work: @Sendable () -> Void)] = []
        var count = 0
        var turns = 0
        var timersRun = 0
    }

    private struct Timer: LaneTimer {
        let time: VirtualTime
        let order: Int

        func cancel() { time.state.withLock { $0.timers.removeAll { $0.order == order } } }
    }

    private let state = Mutex(State())

    /// What a client's clock says, in milliseconds.
    func now() -> Int { state.withLock { $0.time + $0.asleep } }

    /// How many pieces of work have run.
    var turns: Int { state.withLock { $0.turns } }

    /// How many timers have run.
    var timersRun: Int { state.withLock { $0.timersRun } }

    /// The device sleeps: the clock goes on, and the timers do not.
    func sleep(_ milliseconds: Int) { state.withLock { $0.asleep += milliseconds } }

    /// Runs everything that can run without time passing.
    func settle() {
        while true {
            let ready = state.withLock { state in
                defer { state.ready = [] }
                return state.ready
            }
            if ready.isEmpty { return }
            for work in ready { work() }
            state.withLock { $0.turns += ready.count }
        }
    }

    func pass(_ milliseconds: Int) {
        settle()
        let end = state.withLock { $0.time + milliseconds }
        while runNextTimer(until: end) {}
        state.withLock { $0.time = end }
    }

    /// True when nothing would happen however much time passed. For the end of a test: it lets that time pass.
    func hasNoTimers() -> Bool {
        settle()
        return !runNextTimer(until: .max)
    }

    private func runNextTimer(until end: Int) -> Bool {
        let work: (@Sendable () -> Void)? = state.withLock { state in
            let next = state.timers.indices.min {
                let (left, right) = (state.timers[$0], state.timers[$1])
                return (left.moment, left.order) < (right.moment, right.order)
            }
            guard let next, state.timers[next].moment <= end else { return nil }
            let timer = state.timers.remove(at: next)
            state.time = timer.moment
            state.timersRun += 1
            return timer.work
        }
        work?()
        settle()
        return work != nil
    }

    // MARK: - Lane

    func post(_ work: @escaping @Sendable () -> Void) { state.withLock { $0.ready.append(work) } }

    func post(after milliseconds: Int, _ work: @escaping @Sendable () -> Void) -> any LaneTimer {
        state.withLock { state in
            state.count += 1
            state.timers.append((state.time + milliseconds, state.count, work))
            return Timer(time: self, order: state.count)
        }
    }

    /// Everything runs here, one after the other.
    func checkIsolated() {}

    // MARK: - Executor

    func enqueue(_ job: consuming ExecutorJob) {
        let job = UnownedJob(job)
        post { job.runSynchronously(isolatedTo: self.asUnownedSerialExecutor(), taskExecutor: self.asUnownedTaskExecutor()) }
    }
}
