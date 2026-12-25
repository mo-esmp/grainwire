import Foundation
import Testing

@testable import GrainWire

/// Kept events and pages of history, against a gateway the test scripts.
struct HistoryTests {
    // MARK: - A room that keeps events

    @Test
    func `a room names its place after a reconnect, and gets the missed kept events before the snapshot`() throws {
        try scripted { gateway in
            let seen = try gateway.join(try gateway.connected(), snapshot(h: 2)).watch()
            gateway.deliver(changed(1, 1, h: 3))
            gateway.reconnected()

            // The join after the reconnect says which room the client followed and how far it got in its history.
            let rejoin = try gateway.untilSent("sys/join", 2)
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "ri": "i1", "h": 3])

            // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which
            // the app already has.
            gateway.deliver(snapshot(value: 5, se: "e2", h: 6, after: 3, missed: [(3, 1), (5, 4), (6, 5)]))
            gateway.reply(rejoin, joinedReply)
            gateway.deliver(changed(1, 6, se: "e2", h: 7))
            #expect(seen.value == ["S0", "E1#1h3", "E4h5r", "E5h6r", "S5", "E6#1h7"])
        }
    }

    @Test
    func `a room that has seen no kept event joins again with what it always sent`() throws {
        try scripted { gateway in
            _ = try gateway.join(try gateway.connected())
            gateway.reconnected()
            let rejoin = try gateway.untilSent("sys/join", 2)
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false])
        }
    }

    @Test
    func `a room names its place in a sync, and tells the app of a gap in the catch-up with the snapshot`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 2))
            let seen = room.watch()
            let syncing = gateway.start { try await room.sync() }
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body == ["cmd": .string(sync.cmd), "ri": "i1", "se": "e1", "seq": 0, "h": 2])
            gateway.deliver(snapshot(at: 300, value: 300, h: 400, after: 2, missed: [(399, 298), (400, 299)], gap: true))
            gateway.reply(sync, resynced)
            try syncing.value
            #expect(seen.value == ["S0", "E298h399r", "E299h400r", "S300!"])

            // A handler added afterwards gets the snapshot the room has, and is told of its gap too.
            let late = room.watch()
            gateway.settle()
            #expect(late.value == ["S300!"])
        }
    }

    @Test
    func `a snapshot that could hide kept events is held back until the room has been asked`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 2))
            let seen = room.watch()

            // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the room
            // was never told where this client is. The client does not apply it; it asks, from where it stands.
            gateway.deliver(changed(1, 1, h: 3))
            gateway.deliver(snapshot(value: 9, se: "e2", h: 5))
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body == ["cmd": .string(sync.cmd), "ri": "i1", "se": "e1", "seq": 1, "h": 3])
            #expect(seen.value == ["S0", "E1#1h3"])
            #expect(try room.view(as: Counter.self).value == 0)
            gateway.deliver(snapshot(value: 9, se: "e2", h: 5, after: 3, missed: [(4, 7), (5, 9)]))
            gateway.reply(sync, resynced)
            #expect(seen.value == ["S0", "E1#1h3", "E7h4r", "E9h5r", "S9"])
        }
    }

    @Test
    func `a room asks once its join is over when a snapshot is held back in the middle of it`() throws {
        try scripted { gateway in
            _ = try gateway.join(try gateway.connected(), snapshot(h: 2))
            gateway.reconnected()
            let rejoin = try gateway.untilSent("sys/join", 2)
            gateway.deliver(snapshot(value: 9, se: "e2", h: 5))
            gateway.pass(1000)
            #expect(gateway.sent("sys/sync").isEmpty)
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("sys/sync").map { $0.body["h"] } == [2])
        }
    }

    // MARK: - Pages of history

    /// Answers a history request with a page of "changed" events at the given positions.
    private func page(_ gateway: ScriptedGateway, _ to: Published, _ positions: [Int], next: Int? = nil) {
        let events = positions.map { ["t": "changed", "h": .integer($0), "d": value($0 * 10)] as JSON }
        let answer: [String: JSON?] = [
            "status": "ok", "code": "history", "ri": "i1", "events": .array(events), "next": next.map(JSON.integer),
        ]
        gateway.reply(to, JSON(answer))
    }

    @Test
    func `pages go backwards from what the app has been given`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 10))
            gateway.deliver(changed(1, 11, h: 11))

            // Without a position the first page ends just before the join: the live event after it is not asked for again.
            var paging = gateway.start { try await room.history(limit: 2) }
            let first = try gateway.untilSent("sys/history", 1)
            #expect(first.body == ["cmd": .string(first.cmd), "ri": "i1", "before": 11, "limit": 2])
            page(gateway, first, [8, 10], next: 8)
            #expect(try paging.value.positions == [8, 10])
            #expect(try paging.value.more)
            #expect(try paging.value.events[0].name == "changed")
            #expect(try JSON(paging.value.events[0].data) == value(80))

            // A position the app names does not move where the pages without one continue.
            paging = gateway.start { try await room.history(before: 5) }
            let named = try gateway.untilSent("sys/history", 2)
            #expect(named.body == ["cmd": .string(named.cmd), "ri": "i1", "before": 5])
            page(gateway, named, [])
            #expect(try paging.value == HistoryPage(events: [], more: false))

            // The next page without a position ends where the first one began. It is the last: the reply names no next.
            paging = gateway.start { try await room.history() }
            let second = try gateway.untilSent("sys/history", 3)
            #expect(second.body == ["cmd": .string(second.cmd), "ri": "i1", "before": 8])
            page(gateway, second, [3])
            #expect(try paging.value.positions == [3])

            // Arguments are checked before anything is sent.
            for (limit, before) in [(0, nil), (101, nil), (nil, 0)] as [(Int?, Int?)] {
                let paging = gateway.start { try await room.history(limit: limit, before: before) }
                guard case .invalidArgument = paging.failure else { return #expect(Bool(false), "an argument was taken") }
            }
            #expect(gateway.sent("sys/history").count == 3)
        }
    }

    @Test
    func `pages asked for at the same time follow one another, so none is returned twice`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 10))
            let first = gateway.start { try await room.history(limit: 1) }
            let second = gateway.start { try await room.history(limit: 1) }
            let named = gateway.start { try await room.history(limit: 1, before: 4) }
            let third = gateway.start { try await room.history(limit: 1) }

            // Only the first is sent, and the one that names its position, which does not wait in that line.
            gateway.pass(500)
            let requests = gateway.sent("sys/history")
            try #require(requests.map { $0.body["before"] } == [11, 4])
            page(gateway, requests[0], [10], next: 10)
            #expect(try first.value.positions == [10])
            let secondRequest = try gateway.untilSent("sys/history", 3)
            #expect(secondRequest.body["before"] == 10)
            page(gateway, secondRequest, [9], next: 9)
            #expect(try second.value.positions == [9])
            page(gateway, requests[1], [3], next: 3)
            #expect(try named.value.positions == [3])
            let thirdRequest = try gateway.untilSent("sys/history", 4)
            #expect(thirdRequest.body["before"] == 9)
            page(gateway, thirdRequest, [8])
            #expect(try third.value.positions == [8])
        }
    }

    @Test
    func `pages go on when one fails or is cancelled, from where they stood`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 10))
            let refused = gateway.start { try await room.history(limit: 1) }
            let cancelled = gateway.start { try await room.history(limit: 1) }
            let waiting = gateway.start { try await room.history(limit: 1) }
            let last = gateway.start { try await room.history(limit: 1) }
            gateway.reply(try gateway.untilSent("sys/history", 1), ["status": "rejected", "code": "bad-payload"])
            #expect(refused.failure == .rejected(code: "bad-payload", reason: nil))

            // One that waits in line is taken out of it, and one that is under way makes way for the next.
            _ = try gateway.untilSent("sys/history", 2)
            waiting.cancel()
            gateway.settle()
            #expect(waiting.error is CancellationError)
            #expect(gateway.sent("sys/history").count == 2)
            cancelled.cancel()
            gateway.settle()
            let request = try gateway.untilSent("sys/history", 3)
            #expect(request.body["before"] == 11)
            page(gateway, request, [10], next: 10)
            #expect(try last.value.positions == [10])
            #expect(gateway.sent("sys/history").count == 3)
        }
    }

    @Test
    func `pages do not move back when one arrives after a gap set the starting point anew`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 10))
            let early = gateway.start { try await room.history(limit: 2) }
            let earlyRequest = try gateway.untilSent("sys/history", 1)

            // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
            let syncing = gateway.start { try await room.sync() }
            let sync = try gateway.untilSent("sys/sync", 1)
            gateway.deliver(snapshot(at: 300, value: 300, h: 500, after: 10, missed: [(499, 1), (500, 2)], gap: true))
            gateway.reply(sync, resynced)
            try syncing.value
            page(gateway, earlyRequest, [9, 10], next: 9)
            #expect(try early.value.positions == [9, 10])
            let late = gateway.start { try await room.history(limit: 2) }
            let lateRequest = try gateway.untilSent("sys/history", 2)
            #expect(lateRequest.body["before"] == 499)
            page(gateway, lateRequest, [497, 498], next: 497)
            #expect(try late.value.positions == [497, 498])
        }
    }

    @Test
    func `a thousand pages that wait fail together, on a thread with the little stack a queue has on a phone`() async throws {
        let ended: Result<Void, any Error> = await withCheckedContinuation { done in
            let thread = Thread {
                done.resume(
                    returning: Result {
                        try scripted { gateway in
                            let room = try gateway.join(try gateway.connected())
                            let pages = (0..<1000).map { _ in gateway.start { try await room.history() } }
                            let oneMore = gateway.start { try await room.history() }
                            if case .notSent = oneMore.failure {} else { Issue.record("the last page should be refused") }
                            gateway.finish()
                            // One page is asked for at a time: only the first had been sent.
                            #expect(pages[0].isOutcomeUnknown)
                            #expect(pages.dropFirst().allSatisfy { $0.failure == .notConnected })
                        }
                    })
            }
            thread.stackSize = 512 * 1024
            thread.start()
        }
        try ended.get()
    }
}

extension HistoryPage {
    fileprivate var positions: [Int] { events.map(\.position) }
}
