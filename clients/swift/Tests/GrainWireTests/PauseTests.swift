import Testing

@testable import GrainWire

/// A phone: the app leaves the screen, the device sleeps, the network changes.
struct PauseTests {
    // MARK: - pause()

    @Test
    func `pause closes the connection, stops every timer and tells the app`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            let states = Box<[ClientState]>()
            client.onStateChange { states.add($0) }
            client.pause()
            gateway.settle()
            #expect(gateway.connection.closedByClient)
            #expect(states.value == [.paused])
            #expect(gateway.time.hasNoTimers())
            gateway.pass(3_600_000)
            #expect(gateway.connections.value.count == 1)
            client.pause()
            gateway.settle()
            #expect(states.value.count == 1)
        }
    }

    @Test
    func `pause fails new requests, and keeps the ones that wait`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let adding = gateway.start { try await room.request("add", ["amount": 1] as JSON, as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)
            client.pause()
            #expect(gateway.start { try await room.request("add") }.failure == .notConnected)
            #expect(gateway.start { try await client.join("counter", id: "r2") }.failure == .notConnected)
            gateway.pass(2000)
            #expect(adding.isPending)

            // It goes out again under its own id once the room is back.
            client.resume()
            gateway.settle()
            gateway.connection.accept()
            let rejoin = try gateway.untilSent("sys/join", 2)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.deliver(snapshot())
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("cmd/add").map(\.cmd) == [first.cmd, first.cmd])
            gateway.reply(first, ok(1))
            #expect(try adding.value == 1)
        }
    }

    @Test
    func `pause stops an attempt to reconnect`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            gateway.connection.end()
            client.pause()
            gateway.pass(60_000)
            #expect(gateway.connections.value.count == 1)
            client.resume()
            gateway.settle()
            #expect(gateway.connections.value.count == 2)
            gateway.pass(100)
            client.pause()
            gateway.settle()
            #expect(gateway.connection.closedByClient)
            gateway.pass(60_000)
            #expect(gateway.connections.value.count == 2)
            #expect(client.state == .paused)
        }
    }

    // MARK: - resume()

    @Test
    func `resume connects at once with a new token, and the rooms catch up`() throws {
        try scripted { gateway in
            let tokens = Box(0)
            let client = try gateway.connected { $0.token = { "t\(tokens.next())" } }
            let room = try gateway.join(client)
            let seen = room.watch()
            client.pause()
            gateway.pass(20_000)
            client.resume()
            gateway.settle()
            #expect(client.state == .reconnecting)
            #expect(gateway.connection.request.password == "t2")
            gateway.connection.accept()
            #expect(client.state == .connected)
            let rejoin = try gateway.untilSent("sys/join", 2)
            gateway.deliver(snapshot(at: 7, value: 7))
            gateway.reply(rejoin, joinedReply)
            gateway.deliver(changed(8, 8))
            #expect(seen.value == ["S0", "S7", "E8#8"])
            #expect(!room.isClosed)
        }
    }

    @Test
    func `C35 resume reports an unknown outcome for a request whose time ran out, and never sends it again`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let adding = gateway.start { try await room.request("add") }
            client.pause()
            gateway.pass(60_000)
            #expect(adding.isPending)
            client.resume()
            gateway.settle()
            #expect(adding.isOutcomeUnknown)

            // The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again,
            // the command could run twice.
            gateway.connection.accept()
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            gateway.pass(20_000)
            #expect(gateway.sent("cmd/add").count == 1)
        }
    }

    @Test
    func `C35 the longest wait an app can ask for ends before the server forgets the command`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            guard case .invalidArgument = gateway.start({ try await room.request("add", timeout: .seconds(900)) }).failure else {
                return #expect(Bool(false), "the time limit was taken")
            }
            let adding = gateway.start { try await room.request("add", timeout: .seconds(300)) }
            client.pause()
            gateway.pass(660_000)
            client.resume()
            gateway.settle()
            gateway.connection.accept()
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            gateway.pass(20_000)
            #expect(adding.isOutcomeUnknown)
            #expect(gateway.sent("cmd/add").count == 1)
        }
    }

    @Test
    func `resume does not wait for the back-off`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            gateway.connection.end()
            client.resume()
            gateway.settle()
            #expect(gateway.connections.value.count == 2)

            // Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
            client.resume()
            gateway.settle()
            #expect(gateway.connections.value.count == 2)
            let hanging = gateway.connection
            gateway.pass(3000)
            client.resume()
            gateway.settle()
            #expect(hanging.closedByClient)
            #expect(gateway.connections.value.count == 3)
            gateway.connection.accept()
            #expect(client.state == .connected)
        }
    }

    @Test
    func `resume goes on with the back-off when it cannot connect`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            client.pause()
            client.resume()
            gateway.settle()
            gateway.connection.refuse("No network.")
            gateway.pass(500)
            #expect(gateway.connections.value.count == 3)
            #expect(client.state == .reconnecting)
        }
    }

    @Test
    func `resume checks a connection that is there, and keeps it when the server answers`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            client.resume()
            gateway.settle()
            #expect(gateway.connection.probes == 1)
            #expect(gateway.sent("sys/sync").count == 1)
            gateway.reply(try gateway.untilSent("sys/sync", 1), inSync)
            gateway.pass(10_000)
            #expect(gateway.connections.value.count == 1)
            #expect(client.state == .connected)
        }
    }

    @Test
    func `resume replaces a connection on which no answer comes within 3 seconds`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            _ = try gateway.join(client)
            let states = Box<[ClientState]>()
            client.onStateChange { states.add($0) }
            gateway.answersProbes = false
            let dead = gateway.connection
            client.resume()
            client.resume()
            gateway.settle()
            #expect(dead.probes == 1)
            gateway.pass(2900)
            #expect(gateway.connections.value.count == 1)
            gateway.pass(100)
            #expect(dead.closedByClient)
            #expect(gateway.connections.value.count == 2)
            gateway.connection.accept()
            _ = try gateway.untilSent("sys/join", 2)
            #expect(states.value == [.reconnecting, .connected])
        }
    }

    @Test
    func `resume and pause do nothing on a closed client`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let adding = gateway.start { try await room.request("add") }
            client.close()
            client.resume()
            client.pause()
            client.close()
            gateway.pass(60_000)
            #expect(client.state == .disconnected)
            #expect(adding.isOutcomeUnknown)
            #expect(gateway.connections.value.count == 1)
        }
    }

    // MARK: - A device that slept without the app saying so

    @Test
    func `after a sleep the connection is checked when the client's timer comes late`() throws {
        try scripted { gateway in
            _ = try gateway.join(try gateway.connected())
            gateway.answersProbes = false
            gateway.pass(4000)
            gateway.time.sleep(600_000)
            #expect(gateway.connection.probes == 0)
            gateway.pass(11_000)  // the time of the next sync
            #expect(gateway.connections.value[0].probes == 1)
            gateway.pass(3000)
            #expect(gateway.connections.value.count == 2)
        }
    }

    @Test
    func `after a sleep the connection is checked as soon as the app does something`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.pass(1000)
            gateway.time.sleep(600_000)
            _ = gateway.start { try await room.request("add") }
            gateway.pass(10)
            #expect(gateway.connection.probes == 1)
            #expect(gateway.sent("sys/sync").count == 1)
        }
    }

    @Test
    func `after a short sleep the connection is not checked`() throws {
        try scripted { gateway in
            _ = try gateway.join(try gateway.connected())
            gateway.pass(1000)
            gateway.time.sleep(3000)
            gateway.pass(20_000)
            #expect(gateway.connection.probes == 0)
        }
    }

    // MARK: - A quiet client

    @Test
    func `a quiet client wakes once per sync interval for all of its rooms`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            for index in 1...20 {
                let joining = gateway.start { try await client.join("counter", id: "q\(index)") }
                gateway.deliver(snapshot() + ["room": .string("counter/q\(index)")])
                gateway.reply(try gateway.untilSent("sys/join", index), joinedReply, room: "counter/q\(index)")
                _ = try joining.value
            }

            var wakes: Set<Int> = []
            var answered = 0
            for _ in 0..<6000 {
                gateway.pass(10)
                for sync in gateway.sent("sys/sync").dropFirst(answered) {
                    answered += 1
                    wakes.insert(sync.at)
                    let room = sync.topic.dropFirst("rooms/".count).dropLast("/sys/sync".count)
                    gateway.reply(sync, inSync, room: String(room))
                }
            }
            #expect(60...80 ~= answered)
            #expect(wakes.count <= 4)
        }
    }
}
