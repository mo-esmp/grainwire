import Foundation
import Testing

@testable import GrainWire

/// The same example messages the server's tests are checked against (docs/protocol-golden).
struct GoldenTests {
    private func written(_ name: String) throws -> Data {
        try Data(contentsOf: goldenDirectory.appending(path: "\(name).json"))
    }

    private func read(_ name: String) throws -> InboxMessage {
        try #require(InboxMessage.read(try written(name))).message
    }

    private func event(_ name: String) throws -> EventMessage {
        guard case .event(let event) = try read(name) else { throw NotThis() }
        return event
    }

    private func snapshotMessage(_ name: String) throws -> SnapshotMessage {
        guard case .snapshot(let snapshot) = try read(name) else { throw NotThis() }
        return snapshot
    }

    private func reply(_ name: String) throws -> ReplyMessage {
        guard case .reply(let reply) = try read(name) else { throw NotThis() }
        return reply
    }

    private struct NotThis: Error {}

    @Test
    func `C34 the messages of a stream flow through the ordering engine`() throws {
        var engine = OrderingEngine(now: 0)
        let first = try snapshotMessage("snapshot")
        #expect(engine.receive(first, now: 0).count == 1)
        #expect(first.you == Member(player: "alice", role: "white", status: .online))
        #expect(first.members.count == 2)
        for name in ["event", "event-no-data", "presence"] {
            let actions = engine.receive(try event(name), now: 1)
            guard actions.count == 1, case .give = actions[0] else { return #expect(Bool(false), "\(name) is not given") }
        }

        #expect(engine.current == StreamPosition(ri: "c1a0", se: "7f30", seq: 44, h: nil))
        #expect(try event("event-no-data").data.isNull)
        #expect(Member(try event("presence").data) == Member(player: "bob", role: "black", status: .reconnecting))
    }

    @Test
    func `C34 the replies carry the fields the client relies on`() throws {
        let ok = try reply("reply-ok")
        #expect(ok.cmd == "0b6e")
        #expect(ok.status == .ok)
        #expect(try JSON(ok.data) == ["accepted": true])
        #expect(throws: GrainWireError.rejected(code: "rejected", reason: "illegal move")) {
            try reply("reply-rejected").result.get()
        }
        let error = try reply("reply-error")
        #expect(error.status == .error)
        #expect(error.code == "room-not-found")
        let resynced = try reply("reply-resynced")
        #expect(resynced.status == .ok)
        #expect(resynced.code == "resynced")
        #expect(resynced.ri == "c1a0")
        #expect(resynced.se == "7f30")
        #expect(resynced.at == 41)
        guard case .closed(let info) = try read("closed") else { throw NotThis() }
        #expect(info == ClosedInfo(reason: .kicked, message: "bye"))
    }

    @Test
    func `C34 a kept event's position, a snapshot's catch-up and a page of history are read`() throws {
        var engine = OrderingEngine(now: 0)
        let snapshot = try snapshotMessage("snapshot-missed")
        let actions = engine.receive(snapshot, now: 0)
        guard actions.count == 1, case .apply(let applied) = actions[0] else { throw NotThis() }
        #expect(applied.historyGap)
        #expect(applied.replayed.map(\.name) == ["said", "cleared"])
        #expect(applied.replayed.map(\.h) == [1005, 1009])
        #expect(try JSON(applied.replayed[0].data) == ["text": "a"])
        #expect([snapshot.at, snapshot.h, snapshot.after] == [0, 1010, 1004])
        #expect(engine.current == StreamPosition(ri: "c1a0", se: "9b21", seq: 0, h: 1010))

        let kept = try event("event-kept")
        #expect(kept.name == "said")
        #expect([kept.seq, kept.h] == [42, 1007])
        #expect(try JSON(kept.data) == ["text": "hi"])
        let history = try reply("reply-history")
        #expect(history.status == .ok)
        #expect(history.ri == "c1a0")
        #expect(history.next == 998)
        #expect(history.events.map(\.name) == ["said", "cleared"])
        #expect(history.events.map(\.h) == [998, 1001])
    }

    @Test
    func `C34 a notice of the user channel is read`() throws {
        #expect(InboxMessage.read(try written("event-user"))?.room == "$user/me")
        let notice = try event("event-user")
        #expect(notice.name == "invite")
        #expect([notice.seq, notice.h] == [3, 12])
    }

    /// The body the client wrote, with the command id of the example in place of its random one.
    private func shown(_ published: Published) -> JSON { published.body + ["cmd": "0b6e"] }

    @Test
    func `C34 the client writes a join, a command, a sync and a request for history as the examples show`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let joining = gateway.start {
                try await client.join("chess", id: "r1", create: true, options: ["minutes": 10], data: ["role": "player"])
            }
            let join = try gateway.untilSent("sys/join", 1)
            #expect(try shown(join) == JSON(written("client-join")))
            gateway.deliver(snapshot(at: 42, se: "7f30") + ["room": "chess/r1", "ri": "c1a0"])
            gateway.reply(join, ["status": "ok", "code": "created"], room: "chess/r1")
            let room = try joining.value

            _ = gateway.start { try await room.request("move", ["from": "e2", "to": "e4"]) }
            #expect(try shown(gateway.untilSent("cmd/move", 1)) == JSON(written("client-command")))
            _ = gateway.start { try await room.sync() }
            #expect(try shown(gateway.untilSent("sys/sync", 1)) == JSON(written("client-sync")))
            _ = gateway.start { try await room.history(limit: 50, before: 1005) }
            #expect(try shown(gateway.untilSent("sys/history", 1)) == JSON(written("client-history")))

            // It has seen the event at 1004 when it joins again.
            gateway.deliver(["t": "said", "room": "chess/r1", "ri": "c1a0", "se": "7f30", "seq": 43, "h": 1004])
            gateway.reconnected()
            #expect(try shown(gateway.untilSent("sys/join", 2)) == JSON(written("client-rejoin")))
        }
    }
}
