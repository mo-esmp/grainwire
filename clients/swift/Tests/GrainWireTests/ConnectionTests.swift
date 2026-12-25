import Foundation
import Testing

@testable import GrainWire

/// Connecting, reconnecting, and what happens to requests meanwhile, against a gateway the test scripts.
struct ConnectionTests {
    // MARK: - The reconnect back-off

    /// The connection ends. Returns how long the client waits before it tries again.
    private func waitAfterEnd(_ gateway: ScriptedGateway, _ reasonCode: UInt8? = nil) throws -> Int {
        let attempts = gateway.connections.value.count
        let endedAt = gateway.now
        gateway.connection.end(reasonCode)
        while gateway.connections.value.count == attempts {
            try #require(gateway.now - endedAt <= 60_000, "the client did not try to reconnect within 60 s")
            gateway.pass(25)
        }
        return gateway.connection.at - endedAt
    }

    private func shortDelays(_ setup: inout Setup) {
        setup.reconnectDelay = .milliseconds(100)
        setup.maxReconnectDelay = .seconds(2)
    }

    @Test
    func `C28 the back-off is kept when every connection ends soon after it was made`() throws {
        try scripted { gateway in
            _ = try gateway.connected(shortDelays)
            var waits: [Int] = []
            for _ in 1...6 {
                waits.append(try waitAfterEnd(gateway))
                gateway.connection.accept()
            }
            #expect(waits == [100, 200, 400, 800, 1600, 2000])
        }
    }

    @Test
    func `C28 the back-off starts again once a connection has lasted as long as the longest wait`() throws {
        try scripted { gateway in
            _ = try gateway.connected(shortDelays)
            #expect(try waitAfterEnd(gateway) == 100)
            gateway.connection.accept()
            #expect(try waitAfterEnd(gateway) == 200)
            gateway.connection.accept()
            gateway.pass(2000)
            #expect(try waitAfterEnd(gateway) == 100)
        }
    }

    @Test
    func `the back-off starts again, and a new token is asked for, when the token expired`() throws {
        try scripted { gateway in
            let tokens = Box(0)
            _ = try gateway.connected {
                shortDelays(&$0)
                $0.token = { "t\(tokens.next())" }
            }
            #expect(try waitAfterEnd(gateway) == 100)
            gateway.connection.accept()
            #expect(try waitAfterEnd(gateway) == 200)
            gateway.connection.accept()
            #expect(try waitAfterEnd(gateway, 0xa0) == 100)
            #expect(gateway.connection.request.username == "token")
            #expect(gateway.connection.request.password == "t4")
        }
    }

    @Test
    func `the back-off is kept when the server closed the connection for another reason`() throws {
        try scripted { gateway in
            _ = try gateway.connected(shortDelays)
            #expect(try waitAfterEnd(gateway, 0xa0) == 100)
            gateway.connection.accept()
            #expect(try waitAfterEnd(gateway) == 200)
            gateway.connection.accept()
            #expect(try waitAfterEnd(gateway, 0x8b) == 400)
        }
    }

    @Test
    func `the back-off goes on while the server cannot be reached or the token provider fails`() throws {
        try scripted { gateway in
            let tokens = Box(0)
            _ = try gateway.connected {
                shortDelays(&$0)
                $0.token = {
                    if tokens.next() == 4 { throw SignedOut() }
                    return "t"
                }
            }
            gateway.pass(5000)

            // The first wait is short, because the connection had lasted. No attempt after it connects. The attempt after 400 ms
            // had no token, so it opened no connection: 400 and 800 make one wait of 1,200.
            #expect(try waitAfterEnd(gateway) == 100)
            for expected in [200, 1200, 1600, 2000] {
                let failedAt = gateway.now
                gateway.connection.refuse()
                gateway.pass(expected)
                #expect(gateway.connection.at - failedAt == expected)
            }
        }
    }

    @Test
    func `a connection that ends the moment it is made is an attempt that failed`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            gateway.endsOnceSubscribed = true
            gateway.reconnected()
            #expect(client.state == .reconnecting)

            gateway.endsOnceSubscribed = false
            gateway.pass(1000)
            #expect(gateway.connections.value.count == 3)
            gateway.connection.accept()
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            #expect(client.state == .connected)
            #expect(!room.isClosed)
        }
    }

    @Test
    func `an attempt that takes too long is given up`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            gateway.connection.end()
            gateway.pass(500)
            let hanging = gateway.connection
            gateway.pass(10_000)
            #expect(hanging.closedByClient)
            gateway.pass(1000)
            gateway.connection.accept()
            #expect(gateway.connections.value.count == 3)
            #expect(client.state == .connected)
        }
    }

    @Test
    func `a token that does not come is given up, and another is asked for`() throws {
        try scripted { gateway in
            let tokens = Box<[Promise<String>]>()
            let client = try gateway.connected {
                $0.token = {
                    let token = Promise<String>()
                    tokens.add(token)
                    return tokens.value.count == 1 ? "t1" : try await token.value()
                }
            }
            gateway.connection.end()
            gateway.pass(500 + 10_000 + 1000)
            try #require(tokens.value.count == 3)
            tokens.value[1].complete(.success("t2"))
            gateway.settle()
            #expect(gateway.connections.value.count == 1)
            tokens.value[2].complete(.success("t3"))
            gateway.settle()
            #expect(gateway.connection.request.password == "t3")
            gateway.connection.accept()
            #expect(client.state == .connected)
        }
    }

    // MARK: - A command that waits for its reply across a reconnect

    @Test
    func `C29 a command goes out again once its room is joined again`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", ["amount": 5] as JSON, as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)
            gateway.reconnected()
            let rejoin = try gateway.untilSent("sys/join", 2)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.deliver(snapshot())
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("cmd/add").map(\.cmd) == [first.cmd, first.cmd])
            gateway.reply(first, ok(5))
            #expect(try adding.value == 5)
        }
    }

    @Test
    func `C30 a command waits for a room that could not be joined again yet`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", ["amount": 5] as JSON, as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)

            // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)
            let rejoin = try gateway.untilSent("sys/join", 3)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.deliver(snapshot())
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("cmd/add").map(\.cmd) == [first.cmd, first.cmd])
            gateway.reply(first, ok(5))
            #expect(try adding.value == 5)
        }
    }

    @Test
    func `C30 a new command waits too while its room could not be joined again yet`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)

            // The room waits to join again. A command made now would only be answered with "not-joined", so it stays back.
            let adding = gateway.start { try await room.request("add", ["amount": 5] as JSON, as: Int.self) }
            let impatient = gateway.start { try await room.request("add", timeout: .milliseconds(400)) }
            gateway.pass(400)
            #expect(impatient.isOutcomeUnknown)
            gateway.reply(try gateway.untilSent("sys/join", 3), unavailable)
            let rejoin = try gateway.untilSent("sys/join", 4)
            #expect(gateway.sent("cmd/add").isEmpty)
            #expect(adding.isPending)

            // It goes out once, as soon as the room is back. The one whose time was up does not.
            gateway.deliver(snapshot())
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.reply(try gateway.untilSent("cmd/add", 1), ok(5))
            #expect(try adding.value == 5)
        }
    }

    @Test
    func `a command that waits for its room fails when the room turns out to be gone`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)
            let adding = gateway.start { try await room.request("add") }
            gateway.reply(try gateway.untilSent("sys/join", 3), ["status": "error", "code": "room-not-found"])
            guard case .roomClosed(.lost) = adding.failure else {
                return #expect(Bool(false), "the command did not fail with the end of its room")
            }
            gateway.pass(20_000)
            #expect(gateway.sent("cmd/add").isEmpty)
        }
    }

    @Test
    func `a command made in a handler of the snapshot that shows the room is joined again is sent at once`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.reconnected()
            let adding = Box<[Call<Int>]>()
            room.onSnapshot { (view: Counter, _) in
                if view.value == 1 { adding.add(Call.started(on: gateway) { try await room.request("add", as: Int.self) }) }
            }
            gateway.deliver(snapshot(at: 1, value: 1))
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.reply(try gateway.untilSent("cmd/add", 1), ok(5))
            #expect(try adding.value.map { try $0.value } == [5])
        }
    }

    @Test
    func `the commands of a room do not wait for the other rooms`() throws {
        try scripted { gateway in
            let other = "counter/r2"
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let joining = gateway.start { try await client.join("counter", id: "r2") }
            gateway.deliver(snapshot() + ["room": .string(other)])
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply, room: other)
            _ = try joining.value
            let adding = gateway.start { try await room.request("add", as: Int.self) }
            gateway.reconnected()

            // The other room does not answer. This one is back, and its command goes out, once.
            _ = try gateway.untilSent("sys/join", 4)
            let rejoins = gateway.sent("sys/join").dropFirst(2)
            gateway.deliver(snapshot())
            gateway.reply(try #require(rejoins.first { $0.topic == "rooms/\(roomKey)/sys/join" }), joinedReply)
            #expect(gateway.sent("cmd/add").count == 2)
            gateway.reply(try #require(rejoins.first { $0.topic == "rooms/\(other)/sys/join" }), joinedReply, room: other)
            #expect(gateway.sent("cmd/add").count == 2)
            gateway.reply(try gateway.untilSent("cmd/add", 2), ok(5))
            #expect(try adding.value == 5)
        }
    }

    @Test
    func `C35 a command is not sent again when its time ran out while the device slept`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", ["amount": 5] as JSON) }
            _ = try gateway.untilSent("cmd/add", 1)
            gateway.pass(1000)
            gateway.connection.end()

            // The timers stand still meanwhile. The one for the reconnect is the first to go on.
            gateway.time.sleep(660_000)
            gateway.pass(500)
            gateway.connection.accept()
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            #expect(adding.isOutcomeUnknown)
            gateway.pass(20_000)
            #expect(gateway.sent("cmd/add").count == 1)
        }
    }

    @Test
    func `C35 a command may wait for the network only for what is left of its time`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", timeout: .seconds(12)) }
            gateway.pass(11_000)
            let sent = gateway.sent("cmd/add")
            #expect(sent.count > 1)
            for command in sent { #expect(command.patience == .milliseconds(12_000 - (command.at - sent[0].at))) }
            gateway.pass(1000)
            #expect(adding.isOutcomeUnknown)

            // One without a reply has no time of its own.
            try gateway.got { try await room.send("add") }
            #expect(gateway.sent("cmd/add").last?.patience == nil)
        }
    }

    @Test
    func `C37 a command without a reply fails the moment the client is connected again, and works once the room is`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            gateway.reconnected()
            #expect(client.state == .connected)
            #expect(gateway.start { try await room.send("add") }.failure == .notConnected)
            #expect(gateway.sent("cmd/add").isEmpty)

            // The snapshot of the join comes before its reply: a handler that is given it can send.
            let rejoin = try gateway.untilSent("sys/join", 2)
            room.onSnapshot { (view: Counter, _) in
                if view.value == 1 { try await room.send("add") }
            }
            gateway.deliver(snapshot(at: 1, value: 1))
            #expect(gateway.sent("cmd/add").map { $0.body["noreply"] } == [true])
            gateway.reply(rejoin, joinedReply)
            try gateway.got { try await room.send("add") }
            #expect(gateway.sent("cmd/add").count == 2)
        }
    }

    @Test
    func `C37 a command without a reply fails while its room could not be joined again yet`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)
            gateway.pass(100)
            #expect(client.state == .connected)
            #expect(gateway.start { try await room.send("add") }.failure == .notConnected)
            gateway.reply(try gateway.untilSent("sys/join", 3), joinedReply)
            gateway.deliver(snapshot())
            try gateway.got { try await room.send("add") }
            #expect(gateway.sent("cmd/add").count == 1)
        }
    }

    @Test
    func `a command goes out again when the server could not reach the room`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", ["amount": 5] as JSON, as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)
            gateway.reply(first, unavailable)
            let second = try gateway.untilSent("cmd/add", 2)
            #expect(first.cmd == second.cmd)
            #expect(3000...3100 ~= second.at - first.at)
            gateway.reply(second, ok(5))
            #expect(try adding.value == 5)
        }
    }

    @Test
    func `a command reports an unknown outcome at its own deadline, with or without a connection`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let short = gateway.start { try await room.request("add", timeout: .seconds(1)) }
            let long = gateway.start { try await room.request("add") }
            gateway.pass(500)
            gateway.connection.end()
            gateway.pass(600)
            #expect(short.failure == .outcomeUnknown(commandID: gateway.sent("cmd/add")[0].cmd))
            #expect(long.isPending)
            gateway.pass(14_000)
            #expect(long.isOutcomeUnknown)
        }
    }

    @Test
    func `a join that is under way when the connection ends goes on with the next one`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let joining = gateway.start { try await client.join("counter", id: "r1", create: true) }
            let first = try gateway.untilSent("sys/join", 1)
            gateway.reconnected()
            let second = try gateway.untilSent("sys/join", 2)
            #expect(first.body == second.body)
            gateway.deliver(snapshot())
            gateway.reply(second, joinedReply)
            #expect(try joining.value.key == "counter/r1")
            #expect(gateway.sent("sys/join").count == 2)
        }
    }

    // MARK: - The MQTT quality of service

    @Test
    func `the QoS is 1 for requests and 0 for the inbox unless the app chooses otherwise`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            #expect(gateway.connection.subscribed.map(\.topic) == ["clients/c1/inbox"])
            #expect(gateway.connection.subscribed.map(\.qos) == [0])
            let room = try gateway.join(client)
            _ = gateway.start { try await room.request("add") }
            try gateway.got { try await room.send("add") }
            #expect(gateway.published.value.map(\.qos) == [1, 1, 1])
            #expect(gateway.published.value.last?.body["noreply"] == true)
        }
    }

    @Test
    func `the QoS is what commandQoS and inboxQoS say, for every request and for the inbox`() throws {
        try scripted { gateway in
            let client = try gateway.connected {
                $0.commandQoS = 2
                $0.inboxQoS = 2
            }
            #expect(gateway.connection.subscribed.map(\.qos) == [2])
            let room = try gateway.join(client)
            _ = gateway.start { try await room.request("add") }
            try gateway.got { try await room.send("add") }
            #expect(gateway.published.value.map(\.qos) == [2, 2, 2])
        }
    }

    @Test
    func `a request fails at once, and nothing is sent, when the server takes no message at commandQoS`() throws {
        try scripted { gateway in
            let client = try gateway.connected(maximumQoS: 1) { $0.commandQoS = 2 }
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            guard case .notSent = joining.failure else { return #expect(Bool(false), "\(String(describing: joining.error))") }
            #expect(gateway.published.value.isEmpty)
        }
    }

    @Test
    func `a request that an earlier connection may have delivered keeps waiting`() throws {
        try scripted { gateway in
            let client = try gateway.connected {
                $0.commandQoS = 2
                $0.requestTimeout = .seconds(5)
            }
            let room = try gateway.join(client)
            let adding = gateway.start { try await room.request("add") }
            _ = try gateway.untilSent("cmd/add", 1)
            gateway.reconnected(maximumQoS: 1)
            gateway.pass(3000)
            #expect(adding.isPending)
            gateway.pass(3000)
            #expect(adding.isOutcomeUnknown)
            #expect(gateway.sent("cmd/add").count == 1)
            let sending = gateway.start { try await room.send("add") }
            guard case .notSent = sending.failure else { return #expect(Bool(false), "\(String(describing: sending.error))") }

            // The room is not joined again and again on this connection; the next one takes the join.
            gateway.pass(30_000)
            #expect(gateway.sent("sys/join").count == 1)
            gateway.reconnected()
            _ = try gateway.untilSent("sys/join", 2)
        }
    }

    @Test
    func `the options are checked before anything is sent`() throws {
        try scripted { gateway in
            let wrong: [(inout Setup) -> Void] = [
                { $0.commandQoS = 0 },
                { $0.commandQoS = 3 },
                { $0.inboxQoS = 3 },
                { $0.inboxQoS = -1 },
                { $0.gapWait = .zero },
                { $0.requestTimeout = .microseconds(500) },
                { $0.requestTimeout = .seconds(301) },
                { $0.maxPendingHandlerCalls = 0 },
                { $0.maxIncomingMessageBytes = 4_095 },
                { $0.maxIncomingMessageBytes = 268_435_461 },
            ]
            for configure in wrong {
                guard case .invalidArgument = gateway.connecting(configure).failure else {
                    return #expect(Bool(false), "an option was taken")
                }
            }
            for url in ["https://example.com", "ws:///mqtt", "example.com/mqtt"] {
                let connecting = gateway.start { try await GrainWireClient.connect(url: URL(string: url)!) }
                guard case .invalidArgument = connecting.failure else { return #expect(Bool(false), "\(url) was taken") }
            }
            #expect(gateway.connections.value.isEmpty)
        }
    }

    // MARK: - The protocol version

    @Test(arguments: [[], ["1"], ["1", "1"]])
    func `C25 a server that names version 1, or none, is connected to`(versions: [String]) throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.accept(versions: versions)
            let client = try connecting.value
            #expect(client.state == .connected)
            #expect(client.playerID == "alice")
            #expect(gateway.connection.subscribed.count == 1)
        }
    }

    @Test(arguments: [["2"], ["1", "2"], ["2", "1"]])
    func `C26 a first connection to a server of another version fails, and names both versions`(versions: [String]) throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.accept(versions: versions)
            let message = "The server speaks version 2 of the GrainWire protocol, and this client speaks version 1."
            #expect(connecting.failure == .connectFailed(message, reasonCode: nil))
            #expect(gateway.connection.subscribed.isEmpty)
            #expect(gateway.connection.closedByClient)
            gateway.pass(60_000)
            #expect(gateway.connections.value.count == 1)
        }
    }

    @Test
    func `C27 after a reconnect the client keeps trying until a server speaks its own version`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            gateway.connection.end()

            // Servers are being updated: the next few connections reach one that speaks version 2 only.
            for wait in [500, 1000, 2000] {
                let endedAt = gateway.now
                gateway.pass(wait)
                #expect(gateway.connection.at - endedAt == wait)
                gateway.connection.accept(versions: ["2"])
                #expect(gateway.connection.closedByClient)
                #expect(gateway.connection.subscribed.isEmpty)
                #expect(client.state == .reconnecting)
            }

            #expect(gateway.sent("sys/join").count == 1)
            gateway.pass(4000)
            gateway.connection.accept(versions: ["1"])
            #expect(client.state == .connected)
            _ = try gateway.untilSent("sys/join", 2)
        }
    }

    // MARK: - A first connection

    @Test
    func `a first connection that is refused fails with the reason of the server`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            gateway.connection.refuse("Not authorized.", reasonCode: 0x87)
            #expect(connecting.failure == .connectFailed("Not authorized.", reasonCode: 0x87))
        }
    }

    @Test
    func `a first connection that takes too long fails, and is not tried again`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting { $0.connectTimeout = .seconds(2) }
            gateway.pass(2000)
            #expect(connecting.failure == .connectFailed("Timed out while connecting.", reasonCode: nil))
            #expect(gateway.connection.closedByClient)
            gateway.pass(60_000)
            #expect(gateway.connections.value.count == 1)
        }
    }

    @Test
    func `a first connection waits for its token no longer than for the rest`() throws {
        try scripted { gateway in
            let token = Promise<String>()
            let connecting = gateway.connecting {
                $0.connectTimeout = .seconds(2)
                $0.token = { try await token.value() }
            }
            gateway.pass(2000)
            #expect(connecting.failure == .connectFailed("Timed out while connecting.", reasonCode: nil))
            token.complete(.success("late"))
            gateway.pass(1000)
            #expect(gateway.connections.value.isEmpty)
        }
    }

    @Test(.timeLimit(.minutes(1)))
    func `a token provider that blocks its thread does not hold up the timeout`() async throws {
        let release = DispatchSemaphore(value: 0)
        defer { release.signal() }
        var options = GrainWireOptions()
        options.connectTimeout = .milliseconds(200)
        let start = ContinuousClock.now
        let error = await #expect(throws: GrainWireError.self) {
            let url = try #require(URL(string: "ws://127.0.0.1:1/mqtt"))
            _ = try await GrainWireClient.connect(url: url, token: { block(on: release) }, options: options)
        }
        #expect(error == .connectFailed("Timed out while connecting.", reasonCode: nil))
        #expect(ContinuousClock.now - start < .seconds(5))
    }

    @Test
    func `a first connection fails with the token provider's own error`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting { $0.token = { throw SignedOut() } }
            #expect(connecting.error is SignedOut)
            #expect(gateway.connections.value.isEmpty)
        }
    }

    @Test
    func `a first connection whose caller is cancelled is closed`() throws {
        try scripted { gateway in
            let connecting = gateway.connecting()
            connecting.cancel()
            gateway.settle()
            #expect(connecting.error is CancellationError)
            #expect(gateway.connection.closedByClient)
            #expect(gateway.time.hasNoTimers())
        }
    }

    // MARK: - Closing

    @Test
    func `C41 a request that was sent has an unknown outcome when the client is closed`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let wasSent = gateway.start { try await room.request("add") }
            gateway.reconnected()
            let heldBack = gateway.start { try await room.request("add") }
            client.close()
            gateway.settle()
            #expect(wasSent.failure == .outcomeUnknown(commandID: try gateway.untilSent("cmd/add", 1).cmd))
            #expect(heldBack.failure == .notConnected)
            #expect(gateway.sent("cmd/add").count == 1)
        }
    }

    @Test
    func `closing fails what is under way, and what arrives afterwards is not shown`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let states = Box<[ClientState]>()
            client.onStateChange { states.add($0) }
            let room = try gateway.join(client)
            let seen = room.watch()
            let adding = gateway.start { try await room.request("add") }
            let joining = gateway.start { try await client.join("counter", id: "r2") }
            let syncing = gateway.start { try await room.sync() }
            client.close()
            client.close()
            gateway.settle()
            #expect(gateway.connection.closedByClient)
            #expect(states.value == [.disconnected])
            #expect(adding.isOutcomeUnknown)
            #expect(joining.failure == .notConnected)
            try syncing.value
            gateway.deliver(changed(1, 1))
            #expect(seen.value == ["S0"])
            #expect(gateway.start { try await room.request("add") }.failure == .notConnected)
            #expect(gateway.start { try await client.join("counter", id: "r3") }.failure == .notConnected)
        }
    }
}

struct SignedOut: Error {}

/// Blocks the thread, as an app's own code may.
private func block(on semaphore: DispatchSemaphore) -> String {
    _ = semaphore.wait(timeout: .now() + 10)
    return "late"
}
