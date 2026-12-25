import Testing

@testable import GrainWire

private let channel = "$user/me"

/// The user channel, against a gateway the test scripts.
struct UserChannelTests {
    private let offer = ["gw-player": "alice", "gw-user-channel": "1"]

    private func channelSnapshot(
        ri: String = "i1",
        se: String = "e1",
        h: Int = 0,
        after: Int? = nil,
        missed: [(h: Int, game: String)]? = nil,
        gap: Bool = false
    ) -> JSON {
        JSON([
            "t": "$snapshot",
            "room": .string(channel),
            "ri": .string(ri),
            "se": .string(se),
            "at": 0,
            "h": .integer(h),
            "d": .null,
            "members": [],
            "you": ["player": "alice", "status": "online"],
            "after": after.map(JSON.integer),
            "missed": missed.map { .array($0.map { ["t": "invite", "h": .integer($0.h), "d": ["game": .string($0.game)]] }) },
            "gap": gap ? true : nil as JSON?,
        ])
    }

    private func invite(_ seq: Int, _ game: String, h: Int, ri: String = "i1", se: String = "e1") -> JSON {
        [
            "t": "invite",
            "room": .string(channel),
            "ri": .string(ri),
            "se": .string(se),
            "seq": .integer(seq),
            "h": .integer(h),
            "d": ["game": .string(game)],
        ]
    }

    /// Waits for join number `count` of the channel and answers it with a snapshot and a reply.
    @discardableResult
    private func answerJoin(_ gateway: ScriptedGateway, _ count: Int, _ first: JSON? = nil) throws -> Published {
        let join = try gateway.untilSent("me/sys/join", count)
        gateway.deliver(first ?? channelSnapshot())
        gateway.reply(join, joinedReply, room: channel)
        return join
    }

    /// A client whose gateway offers the channel, with its first join answered.
    private func offered(_ gateway: ScriptedGateway) throws -> GrainWireClient {
        let connecting = gateway.connecting()
        gateway.connection.accept(offer)
        try answerJoin(gateway, 1)
        return try connecting.value
    }

    @Test
    func `the channel is not there when the gateway offers none`() throws {
        try scripted { gateway in
            let given = Box(0)
            let connecting = gateway.connecting { $0.onUserChannel = { _ in _ = given.next() } }
            gateway.connection.accept()
            let client = try connecting.value
            #expect(given.value == 1)
            #expect(client.user == nil)
            gateway.pass(500)
            #expect(gateway.published.value.isEmpty)
        }
    }

    @Test
    func `C38 a page of the channel's history fails at once when the gateway offers none`() throws {
        try scripted { gateway in
            let given = Box<[UserChannel]>()
            let connecting = gateway.connecting { $0.onUserChannel = { given.add($0) } }
            gateway.connection.accept()
            _ = try connecting.value
            let user = try #require(given.value.first)
            for before in [nil, 5] {
                guard case .notConnected = gateway.start({ try await user.history(before: before) }).failure else {
                    return #expect(Bool(false), "the page did not fail at once")
                }
            }
            #expect(gateway.published.value.isEmpty)
        }
    }

    @Test
    func `C38 a page fails at once too when a later gateway offers no channel, and works again with one that does`() throws {
        try scripted { gateway in
            let user = try #require(try offered(gateway).user)
            gateway.reconnected()
            guard case .notConnected = gateway.start({ try await user.history() }).failure else {
                return #expect(Bool(false), "the page did not fail at once")
            }
            #expect(gateway.sent("sys/history").isEmpty)

            gateway.reconnected(offer)
            try answerJoin(gateway, 2)
            let page = gateway.start { try await user.history() }
            let answer: JSON = ["status": "ok", "code": "history", "ri": "i1", "events": []]
            gateway.reply(try gateway.untilSent("sys/history", 1), answer, room: channel)
            #expect(try page.value.events.isEmpty)
        }
    }

    @Test
    func `the channel is joined as part of connecting, and early handlers get what was kept`() throws {
        try scripted { gateway in
            let seen = Box<[String]>()
            let connecting = gateway.connecting { $0.onUserChannel = { $0.watch(seen) } }
            gateway.connection.accept(offer)

            // A new client names the start of the channel's history: every notice it still keeps.
            let join = try gateway.untilSent("me/sys/join", 1)
            #expect(join.body == ["cmd": .string(join.cmd), "create": false, "h": 0])
            gateway.pass(1000)
            #expect(connecting.isPending)

            // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
            gateway.deliver(channelSnapshot(h: 2, after: 0, missed: [(1, "g1"), (2, "g2")]))
            gateway.reply(join, joinedReply, room: channel)
            #expect(try connecting.value.user != nil)
            gateway.deliver(invite(1, "g3", h: 3))
            #expect(seen.value == ["g1r", "g2r", "S", "g3#1"])
            #expect(gateway.sent("me/sys/join").count == 1)
        }
    }

    @Test
    func `a channel whose join is refused does not hold up connecting, and tries again`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.accept(offer)
            gateway.reply(try gateway.untilSent("me/sys/join", 1), unavailable, room: channel)
            #expect(try connecting.value.state == .connected)
            try answerJoin(gateway, 2)
        }
    }

    @Test
    func `connecting fails when the channel's join gets no answer in time`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting { $0.connectTimeout = .seconds(2) }
            gateway.connection.accept(offer)
            _ = try gateway.untilSent("me/sys/join", 1)
            gateway.pass(2000)
            #expect(connecting.failure == .connectFailed("Timed out while connecting.", reasonCode: nil))
            #expect(gateway.connection.closedByClient)
        }
    }

    @Test
    func `connecting fails when the connection ends before the channel's join is answered`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.accept(offer)
            gateway.connection.end(0x8b)
            #expect(connecting.failure == .connectFailed("The connection ended while connecting.", reasonCode: 0x8b))
        }
    }

    @Test
    func `the channel is joined again with its place after a reconnect`() throws {
        try scripted { gateway in
            let seen = try #require(try offered(gateway).user).watch()
            gateway.deliver(invite(1, "g1", h: 1))
            gateway.reconnected(offer)
            #expect(seen.value == ["S", "g1#1"])
            let rejoin = try answerJoin(gateway, 2, channelSnapshot(h: 1))
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "ri": "i1", "h": 1])
        }
    }

    @Test
    func `a channel that has seen no kept notice names the start of its history after a reconnect`() throws {
        try scripted { gateway in
            _ = try offered(gateway)
            gateway.reconnected(offer)
            let rejoin = try answerJoin(gateway, 2)
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "ri": "i1", "h": 0])
        }
    }

    @Test
    func `a channel that is taken away is joined again from the start, and keeps its handlers`() throws {
        try scripted { gateway in
            let seen = try #require(try offered(gateway).user).watch()
            gateway.deliver(invite(1, "g1", h: 1))
            // The channel is lost (with its silo, say). Its place was in the channel that is gone.
            gateway.deliver(["t": "$closed", "room": .string(channel), "ri": "i1", "d": ["reason": "removed"]])
            let anew = channelSnapshot(ri: "i2", se: "e2", h: 1, after: 0, missed: [(1, "g2")])
            let rejoin = try answerJoin(gateway, 2, anew)
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "h": 0])
            gateway.deliver(invite(1, "g3", h: 2, ri: "i2", se: "e2"))
            #expect(seen.value == ["S", "g1#1", "g2r", "S", "g3#1"])
        }
    }

    @Test
    func `a page that is given up while it waits for the first snapshot leaves nothing behind`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.accept(offer)
            gateway.reply(try gateway.untilSent("me/sys/join", 1), joinedReply, room: channel)
            let user = try #require(try connecting.value.user)
            let givenUp = gateway.start { try await user.history() }
            let waiting = gateway.start { try await user.history() }
            givenUp.cancel()
            gateway.settle()
            #expect(givenUp.error is CancellationError)
            #expect(try gateway.got { await user.room.waitingCalls } == 1)

            gateway.deliver(channelSnapshot())
            let page = try gateway.untilSent("sys/history", 1)
            gateway.reply(page, ["status": "ok", "code": "history", "ri": "i1"], room: channel)
            #expect(try waiting.value.events.isEmpty)
            #expect(gateway.sent("sys/history").count == 1)
        }
    }

    @Test
    func `the channel pages its history from where its first snapshot starts, however early the app asks`() throws {
        try scripted { gateway in
            // The join's reply comes first; the snapshot is late.
            let connecting = gateway.connecting()
            gateway.connection.accept(offer)
            gateway.reply(try gateway.untilSent("me/sys/join", 1), joinedReply, room: channel)
            let user = try #require(try connecting.value.user)
            let pages = (0..<2).map { _ in gateway.start { try await user.history(limit: 1) } }
            gateway.pass(200)
            #expect(gateway.sent("sys/history").isEmpty)

            // Three invites are kept; the catch-up carries the newest alone.
            gateway.deliver(channelSnapshot(h: 3, after: 0, missed: [(3, "g3")], gap: true))
            for (index, page) in pages.enumerated() {
                let request = try gateway.untilSent("sys/history", index + 1)
                let before = JSON.integer(3 - index)
                #expect(request.body == ["cmd": .string(request.cmd), "ri": "i1", "before": before, "limit": 1])
                let events: JSON = [["t": "invite", "h": .integer(2 - index)]]
                let next: JSON? = index == 0 ? 2 : nil
                gateway.reply(
                    request, JSON(["status": "ok", "code": "history", "ri": "i1", "events": events, "next": next]),
                    room: channel)
                #expect(try page.value.events == [HistoryEvent(name: "invite", position: 2 - index)])
            }
        }
    }

    @Test
    func `the channel follows the offer of the current connection, and keeps its handlers while it is not there`() throws {
        try scripted { gateway in
            let client = try offered(gateway)
            let seen = try #require(client.user).watch()
            gateway.deliver(invite(1, "g1", h: 1))
            gateway.reconnected()
            #expect(client.user == nil)
            gateway.pass(5000)
            #expect(gateway.sent("me/sys/join").count == 1)

            // The next gateway offers it: the same channel is back, joined with its place, and its handlers get what follows.
            gateway.reconnected(offer)
            #expect(client.user != nil)
            let rejoin = try answerJoin(gateway, 2, channelSnapshot(se: "e2", h: 2, after: 1, missed: [(2, "g2")]))
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "ri": "i1", "h": 1])
            #expect(seen.value == ["S", "g1#1", "g2r", "S"])
        }
    }

    @Test
    func `C40 a join of the channel that was under way is not sent to a gateway that offers no channel`() throws {
        try scripted { gateway in
            let client = try offered(gateway)
            let seen = try #require(client.user).watch()
            gateway.deliver(invite(1, "g1", h: 1))
            // The connection ends while the channel is being joined again.
            gateway.reconnected(offer)
            #expect(gateway.sent("me/sys/join").count == 2)
            gateway.reconnected()
            gateway.pass(20_000)
            #expect(client.user == nil)
            #expect(gateway.sent("me/sys/join").count == 2)

            // The next gateway offers it: the channel catches up from its place.
            gateway.reconnected(offer)
            let rejoin = try answerJoin(gateway, 3, channelSnapshot(se: "e2", h: 2, after: 1, missed: [(2, "g2")]))
            #expect(rejoin.body == ["cmd": .string(rejoin.cmd), "create": false, "ri": "i1", "h": 1])
            #expect(seen.value == ["S", "g1#1", "g2r", "S"])
        }
    }
}

extension UserChannel {
    /// Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a snapshot
    /// that tells of a gap.
    @discardableResult
    fileprivate func watch(_ seen: Box<[String]> = Box()) -> Box<[String]> {
        onSnapshot { seen.add($0.historyGap ? "S!" : "S") }
        on("invite", as: [String: String].self) { data, meta in
            seen.add((data["game"] ?? "") + (meta.replayed ? "r" : "#\(meta.seq)"))
        }
        return seen
    }
}
