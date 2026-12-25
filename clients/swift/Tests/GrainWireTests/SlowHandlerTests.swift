import Dispatch
import Testing

@testable import GrainWire

/// An app whose handlers cannot keep up with a room, against a gateway the test scripts.
struct SlowHandlerTests {
    /// A client whose handlers run on `app`, where `limit` calls may wait.
    private func connected(_ gateway: ScriptedGateway, _ app: some TaskExecutor, limit: Int) throws -> GrainWireClient {
        try gateway.connected {
            $0.handlers = app
            $0.maxPendingHandlerCalls = limit
        }
    }

    @Test
    func `calls that wait for a busy app are limited, and the room carries on from a snapshot`() throws {
        try scripted { gateway in
            // Where the handlers of an app run that is busy with something else: nothing runs until the test says so.
            let app = VirtualTime()
            let room = try gateway.join(try connected(gateway, app, limit: 10))
            let seen = room.watch()

            // Fifty events arrive while the app is busy. The client keeps reading its connection all the while, and the room's
            // own properties stay current: a request sent after the events is answered.
            for seq in 1...50 { gateway.deliver(changed(seq, seq)) }
            let probing = gateway.start { try await room.request("add", as: Int.self) }
            gateway.reply(try gateway.untilSent("cmd/add", 1), ok(50))
            #expect(try probing.value == 50)

            // The room asks the server for nothing as long as the app has not caught up.
            gateway.pass(14_000)
            #expect(gateway.sent("sys/sync").isEmpty)
            #expect(seen.value.isEmpty)

            // The app works off what waited: the first snapshot and nine events, not fifty. Then the room asks for the state as
            // it is now.
            app.settle()
            gateway.settle()
            #expect(gateway.sent("sys/sync").count == 1)
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body["seq"] == -1)
            gateway.deliver(snapshot(at: 50, value: 50))
            gateway.reply(sync, resynced)
            gateway.deliver(changed(51, 51))
            app.settle()

            // What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed, and the
            // events after it.
            #expect(seen.value == ["S0"] + (1...9).map { "E\($0)#\($0)" } + ["S50", "E51#51"])
            #expect(try room.view(as: Counter.self) == Counter(value: 50))
        }
    }

    @Test
    func `calls that wait for a busy app are limited by the size of their messages too`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let room = try gateway.join(
                try gateway.connected {
                    $0.handlers = app
                    $0.maxIncomingMessageBytes = 4_096
                })
            let seen = room.watch()
            // A message counts once, however many handlers it is for.
            room.on("changed") { (_: Counter, _) in }
            room.onAny { _, _, _ in }
            gateway.settle()
            app.settle()

            // 16 times 4,096 bytes may wait: 16 of these events, and not 17.
            for seq in 1...30 { gateway.deliver(changed(seq, seq), bytes: 4_000) }
            app.settle()
            gateway.settle()
            #expect(seen.value == ["S0"] + (1...16).map { "E\($0)#\($0)" })
            #expect(gateway.sent("sys/sync").count == 1)
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body["seq"] == -1)
            gateway.deliver(snapshot(at: 30, value: 30))
            gateway.reply(sync, resynced)

            // What was called makes room again.
            for seq in 31...60 {
                gateway.deliver(changed(seq, seq), bytes: 4_000)
                app.settle()
            }
            #expect(Array(seen.value.dropFirst(17)) == ["S30"] + (31...60).map { "E\($0)#\($0)" })
        }
    }

    @Test
    func `a snapshot counts for what waits too, among all its calls`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let room = try gateway.join(
                try gateway.connected {
                    $0.handlers = app
                    $0.maxIncomingMessageBytes = 4_096
                })
            let seen = room.watch()
            for _ in 1...2 { room.onSnapshot { (_: Counter, _) in } }
            gateway.settle()
            app.settle()
            for at in 1...20 { gateway.deliver(snapshot(at: at, value: at), bytes: 4_000) }
            app.settle()
            gateway.settle()
            #expect(seen.value == (0...16).map { "S\($0)" })
            #expect(gateway.sent("sys/sync").count == 1)
        }
    }

    @Test
    func `the app has caught up once half of the calls and half of their bytes are worked off`() {
        func caughtUp(limit: Int, maxBytes: Int) -> [Bool] {
            let app = VirtualTime()
            let queue = HandlerQueue(
                limit: limit, maxBytes: maxBytes, executor: app, onError: { _ in }, onCaughtUp: {})
            let seen = Box<[Bool]>()
            let ask = Handler<@Sendable () -> Void> { seen.add(queue.hasCaughtUp()) }
            for _ in 1...4 { queue.add(ask, size: 25) { $0() } }
            queue.add(Handler<@Sendable () -> Void> {}) { $0() }
            app.settle()
            return seen.value
        }

        // Behind each of the four calls wait 75, 50, 25 and 0 bytes, and 4, 3, 2 and 1 calls.
        #expect(caughtUp(limit: 100, maxBytes: 100) == [false, true, true, true])
        #expect(caughtUp(limit: 4, maxBytes: 1000) == [false, false, true, true])
    }

    @Test
    func `kept events whose handler calls were skipped are replayed with the snapshot the room carries on from`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let client = try connected(gateway, app, limit: 10)
            let seen = try gateway.join(client, snapshot(h: 0)).watch()
            for seq in 1...50 { gateway.deliver(changed(seq, seq, h: seq)) }

            // The room names the last kept event the app was given, not the last one that arrived.
            app.settle()
            gateway.settle()
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body == ["cmd": .string(sync.cmd), "ri": "i1", "se": "e1", "seq": -1, "h": 9])

            // The server answers with the newest of what was missed and tells of the rest.
            gateway.deliver(snapshot(at: 50, value: 50, h: 50, after: 9, missed: [(49, 49), (50, 50)], gap: true))
            gateway.reply(sync, resynced)
            gateway.deliver(changed(51, 51, h: 51))
            app.settle()
            let expected = ["S0"] + (1...9).map { "E\($0)#\($0)h\($0)" } + ["E49h49r", "E50h50r", "S50!", "E51#51h51"]
            #expect(seen.value == expected)
        }
    }

    @Test
    func `a late snapshot does not make the room forget the kept events the app was not given`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let client = try connected(gateway, app, limit: 2)
            let seen = try gateway.join(client, snapshot(se: "e2", h: 4)).watch()
            // The snapshot and event 5 wait for the app. There is no room for event 6.
            gateway.deliver(changed(1, 5, se: "e2", h: 5))
            gateway.deliver(changed(2, 6, se: "e2", h: 6))
            app.settle()
            gateway.settle()

            // A snapshot of an epoch the client never saw was on its way for a long time. It ends before event 6 and says
            // nothing of it.
            gateway.deliver(snapshot(at: 3, value: 4, h: 4))
            app.settle()
            #expect(seen.value == ["S0", "E5#1h5", "S4"])

            // The room is asked with the place before event 6, whichever sync gets there, and its answer brings the event.
            let syncs = gateway.sent("sys/sync")
            #expect(syncs.allSatisfy { $0.body["h"] == 5 })
            gateway.deliver(snapshot(at: 2, value: 6, se: "e2", h: 6, after: 5, missed: [(6, 6)]))
            gateway.reply(try #require(syncs.last), resynced + ["ri": "i1", "se": "e2", "at": 2])
            app.settle()
            #expect(seen.value.suffix(2) == ["E6h6r", "S6"])
            gateway.deliver(changed(3, 7, se: "e2", h: 7))
            app.settle()
            #expect(seen.value.last == "E7#3h7")
        }
    }

    @Test
    func `a room that is skipping asks again when its snapshot does not come, and names its place after a reconnect`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let client = try connected(gateway, app, limit: 10)
            let seen = try gateway.join(client, snapshot(h: 0)).watch()
            for seq in 1...20 { gateway.deliver(changed(seq, seq, h: seq)) }
            app.settle()
            gateway.settle()
            let first = try gateway.untilSent("sys/sync", 1)
            gateway.reply(first, resynced)  // and its snapshot is lost
            let second = try gateway.untilSent("sys/sync", 2)
            #expect(2000...2100 ~= second.at - first.at)
            #expect(first.body["h"] == second.body["h"])

            gateway.reconnected()
            let rejoin = try gateway.untilSent("sys/join", 2)
            #expect(rejoin.body["h"] == 9)
            gateway.deliver(snapshot(at: 20, value: 20, h: 20, after: 9, missed: (10...20).map { ($0, $0) }))
            app.settle()
            #expect(Array(seen.value.dropFirst(10)) == (10...20).map { "E\($0)h\($0)r" } + ["S20"])
        }
    }

    @Test
    func `a client whose app stays behind does not wake over and over`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            _ = try gateway.join(try connected(gateway, app, limit: 2)).watch()
            for seq in 1...3 { gateway.deliver(changed(seq, seq)) }
            // It has caught up for a moment, and the server does not answer the sync that follows.
            app.settle()
            gateway.settle()
            _ = try gateway.untilSent("sys/sync", 1)
            gateway.pass(2500)
            let before = gateway.time.timersRun
            gateway.pass(2000)
            // All there is to do is to send the sync again.
            #expect(gateway.time.timersRun - before <= 2)
        }
    }

    @Test
    func `the news that a room is closed or the connection lost reaches an app that is behind`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let client = try connected(gateway, app, limit: 2)
            let room = try gateway.join(client)
            let seen = room.watch()
            room.onClosed { seen.add("closed \($0.reason)") }
            client.onStateChange { seen.add("state \($0)") }
            for seq in 1...5 { gateway.deliver(changed(seq, seq)) }
            gateway.deliver(["t": "$closed", "room": .string(roomKey), "ri": "i1", "d": ["reason": "kicked"]])
            gateway.connection.end()
            client.close()
            gateway.settle()
            app.settle()
            #expect(seen.value == ["S0", "E1#1", "closed kicked", "state reconnecting", "state disconnected"])
        }
    }

    @Test
    func `other work of the app's thread gets a turn between many handler calls`() throws {
        try scripted { gateway in
            let app = VirtualTime()
            let seen = try gateway.join(try gateway.connected { $0.handlers = app }).watch()
            for seq in 1...200 { gateway.deliver(changed(seq, seq)) }
            app.settle()
            #expect(seen.value.count == 201)
            // Every 32 calls, for which Swift needs a few turns itself.
            #expect(6...30 ~= app.turns)
        }
    }

    @Test(.timeLimit(.minutes(1)))
    func `an app that stays slower than the room gets snapshots, and what it is given never goes backwards`() throws {
        struct Given: Equatable, Sendable {
            var isSnapshot: Bool
            var position: Int
        }

        try scripted { gateway in
            let app = SlowThread()
            let room = try gateway.join(try connected(gateway, app, limit: 5))
            let seen = Box<[Given]>()
            room.onSnapshot { (view: Counter, _) in seen.add(Given(isSnapshot: true, position: view.value)) }
            room.on("changed") { (data: Counter, _) in
                seen.add(Given(isSnapshot: false, position: data.value))
                sleep(milliseconds: 3)
            }
            gateway.settle()

            // The room produces events about three times as fast as the app takes them. Every sync is answered with a snapshot of
            // where the room is.
            var answered = 0
            func answerSyncs(_ position: Int) {
                gateway.settle()
                for sync in gateway.sent("sys/sync").dropFirst(answered) {
                    answered += 1
                    gateway.deliver(snapshot(at: position, value: position))
                    gateway.reply(sync, resynced)
                }
            }
            for seq in 1...300 {
                gateway.deliver(changed(seq, seq))
                answerSyncs(seq)
                sleep(milliseconds: 1)
            }

            // Then the room goes quiet, and the app ends up where the room is.
            let deadline = ContinuousClock.now + .seconds(20)
            while seen.value.last?.position != 300 {
                try #require(ContinuousClock.now < deadline, "the app did not catch up; it saw \(seen.value)")
                gateway.pass(10)
                answerSyncs(300)
                sleep(milliseconds: 1)
            }

            // The app missed events, and was told so with a snapshot each time: an event always follows the event or the
            // snapshot right before it.
            let all = seen.value
            #expect(all.first?.isSnapshot == true)
            #expect(all.dropFirst().contains { $0.isSnapshot }, "there were snapshots")
            #expect(1...299 ~= all.count { !$0.isSnapshot }, "some events were skipped")
            for (before, after) in zip(all, all.dropFirst()) {
                let fits = after.isSnapshot ? after.position >= before.position : after.position == before.position + 1
                #expect(fits, "\(after) came after \(before)")
            }
        }
    }
}

/// A thread of its own for an app's handlers.
private final class SlowThread: TaskExecutor {
    private let queue = DispatchQueue(label: "app")

    func enqueue(_ job: consuming ExecutorJob) {
        let job = UnownedJob(job)
        queue.async { job.runSynchronously(on: self.asUnownedTaskExecutor()) }
    }
}

/// Holds up the thread.
private func sleep(milliseconds: Int) {
    _ = DispatchSemaphore(value: 0).wait(timeout: .now() + .milliseconds(milliseconds))
}
