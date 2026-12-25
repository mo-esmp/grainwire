import Foundation
import Testing

@testable import GrainWire

@Suite("the lane of a client") struct LaneTests {
    @Test func `runs what is posted in order`() async {
        let lane = QueueLane()
        let seen = Box<[Int]>([])
        await withCheckedContinuation { (done: CheckedContinuation<Void, Never>) in
            for number in 0..<1000 { lane.post { seen.change { $0.append(number) } } }
            lane.post { done.resume() }
        }
        #expect(seen.value == Array(0..<1000))
    }

    @Test func `runs what is posted for later once its time has come, by its own clock`() async {
        let lane = QueueLane()
        let start = lane.now()
        let end = await withCheckedContinuation { done in
            _ = lane.post(after: 50) { done.resume(returning: lane.now()) }
        }
        #expect(end - start >= 49)
    }

    @Test func `a timer that is cancelled on the lane runs no more, even when its time has come`() async {
        let lane = QueueLane()
        let ran = Box(false)
        await withCheckedContinuation { (done: CheckedContinuation<Void, Never>) in
            lane.post {
                let timer = lane.post(after: 1) { ran.change { $0 = true } }
                Thread.sleep(forTimeInterval: 0.02)
                timer.cancel()
                _ = lane.post(after: 50) { done.resume() }
            }
        }
        #expect(!ran.value)
    }
}
