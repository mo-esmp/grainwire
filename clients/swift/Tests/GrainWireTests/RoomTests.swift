import Foundation
import Testing

@testable import GrainWire

/// A room against a gateway the test scripts, in time the test controls. What needs a real server is in `LiveTests`.
struct RoomTests {
    private static let notJoined: JSON = ["status": "error", "code": "not-joined"]

    // MARK: - A room whose server restarted

    @Test
    func `a late snapshot of an epoch the room has left is not shown to the app`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = room.watch()
            gateway.deliver(changed(1, 1))
            // The room restarted on the server, and the client follows the new epoch.
            gateway.deliver(snapshot(value: 10, se: "e2"))
            gateway.deliver(changed(1, 11, se: "e2"))
            // What was still on its way from the old epoch: its snapshot, and an event the app already has.
            gateway.deliver(snapshot())
            gateway.deliver(changed(1, 1))
            gateway.deliver(changed(2, 12, se: "e2"))
            #expect(seen.value == ["S0", "E1#1", "S10", "E11#1", "E12#2"])
            #expect(try JSON(room.view) == value(10))
        }
    }

    @Test
    func `a room returns from a late snapshot of an older epoch when the server answers its sync`() throws {
        try scripted { gateway in
            // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
            let room = try gateway.join(try gateway.connected(), snapshot(at: 4, value: 4, se: "e2"))
            let seen = room.watch()
            gateway.deliver(snapshot(at: 7, value: 70))

            // The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which
            // snapshot that was. The room follows e2 again.
            let syncing = gateway.start { try await room.sync() }
            let sync = try gateway.untilSent("sys/sync", 1)
            gateway.deliver(snapshot(at: 5, value: 5, se: "e2"))
            gateway.reply(sync, resynced + ["ri": "i1", "se": "e2", "at": 5])
            try syncing.value
            gateway.deliver(changed(6, 6, se: "e2"))
            #expect(seen.value == ["S4", "S70", "S5", "E6#6"])
        }
    }

    @Test
    func `C32 a room stays on its epoch when a sync's own snapshot is lost and a late one of an older epoch comes`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = room.watch()
            gateway.deliver(changed(1, 1))
            gateway.deliver(snapshot(value: 10, se: "e2"))
            gateway.deliver(changed(1, 11, se: "e2"))

            // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the
            // reply is a snapshot of e1 that was still on its way.
            let syncing = gateway.start { try await room.sync() }
            let sync = try gateway.untilSent("sys/sync", 1)
            gateway.deliver(snapshot())
            gateway.reply(sync, resynced + ["ri": "i1", "se": "e2", "at": 3])
            try syncing.value
            // The room is still on e2: nothing of e1 is shown a second time.
            gateway.deliver(changed(1, 1))
            #expect(seen.value == ["S0", "E1#1", "S10", "E11#1"])
            #expect(try JSON(room.view) == value(10))
        }
    }

    @Test
    func `a snapshot is asked for once a missing event has had its time`() throws {
        try scripted { gateway in
            let seen = try gateway.join(try gateway.connected()).watch()
            gateway.deliver(changed(2, 2))
            gateway.pass(200)
            #expect(gateway.sent("sys/sync").isEmpty)
            gateway.pass(200)
            #expect(gateway.sent("sys/sync").map { $0.body["seq"] } == [0])

            // The event comes after all.
            gateway.deliver(changed(1, 1))
            #expect(seen.value == ["S0", "E1#1", "E2#2"])
        }
    }

    // MARK: - A room the server put the player out of

    @Test(arguments: [(ClosedReason.kicked, "bye", "not-member"), (.closed, "done", "room-not-found")])
    func `a room keeps the reason it was given when the reply to a request comes behind the notice`(
        reason: ClosedReason, message: String, code: String
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let closed = Box<[ClosedInfo]>()
            room.onClosed { closed.add($0) }
            let adding = gateway.start { try await room.request("add") }
            let command = try gateway.untilSent("cmd/add", 1)

            // The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
            let info: JSON = ["reason": .string("\(reason)"), "message": .string(message)]
            gateway.deliver(["t": "$closed", "room": .string(roomKey), "ri": "i1", "d": info])
            gateway.reply(command, ["status": "error", "code": .string(code)])

            #expect(adding.failure == .failed(code: code, reason: nil))
            #expect(closed.value == [ClosedInfo(reason: reason, message: message)])
            #expect(room.isClosed)
            #expect(gateway.start { try await room.send("add") }.failure == .roomClosed(reason))
        }
    }

    // MARK: - Joining

    @Test
    func `handlers given to join get what arrives before the caller goes on`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let seen = Box<[String]>()
            let joining = gateway.start { try await client.join("counter", id: "r1") { $0.watch(seen) } }
            gateway.deliver(snapshot())
            gateway.deliver(changed(1, 1))
            gateway.reply(try gateway.untilSent("sys/join", 1), joinedReply)
            gateway.deliver(changed(2, 2))
            #expect(seen.value == ["S0", "E1#1", "E2#2"])
            #expect(try joining.value.view(as: Counter.self) == Counter(value: 0))
        }
    }

    @Test
    func `two callers at once share a join and get the same room, and so does a later one`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let seen = Box<[String]>()
            let first = gateway.start { try await client.join("counter", id: "r1") }
            let second = gateway.start { try await client.join("counter", id: "r1") { $0.watch(seen) } }
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 1), joinedReply)
            let room = try first.value
            #expect(try second.value == room)
            #expect(try gateway.got { try await client.join("counter", id: "r1") { $0.watch(seen) } } == room)
            #expect(gateway.sent("sys/join").count == 1)
            #expect(seen.value == ["S0", "S0"])
        }
    }

    @Test
    func `C31 a join is followed by a leave when the server accepted it and only the reply was lost`() throws {
        try scripted { gateway in
            let client = try gateway.connected { $0.requestTimeout = .seconds(1) }
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            _ = try gateway.untilSent("sys/join", 1)
            // The snapshot shows that the server has this connection in the room. The reply never comes.
            gateway.deliver(snapshot())
            gateway.pass(1100)
            #expect(joining.isOutcomeUnknown)
            #expect(gateway.sent("sys/leave").count == 1)
        }
    }

    @Test
    func `C36 a leave is not sent again once the app has joined the room anew`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)

            // The server let the player go, but its reply is lost. The app joins again at once.
            let leaving = gateway.start { try await room.leave() }
            #expect(gateway.sent("sys/leave").count == 1)
            let again = try gateway.join(client)
            #expect(!leaving.isPending)
            let seen = again.watch()

            // A second copy of the leave would take the new membership with it. None is sent, and the room goes on.
            gateway.pass(6000)
            gateway.deliver(changed(1, 1))
            #expect(gateway.sent("sys/leave").count == 1)
            #expect(seen.value == ["S0", "E1#1"])
        }
    }

    @Test
    func `C31 a join is followed by a leave when no snapshot follows the reply`() throws {
        try scripted { gateway in
            let client = try gateway.connected { $0.requestTimeout = .seconds(1) }
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            let join = try gateway.untilSent("sys/join", 1)
            gateway.reply(join, joinedReply)
            gateway.pass(1100)
            #expect(joining.failure == .outcomeUnknown(commandID: join.cmd))
            #expect(gateway.sent("sys/leave").count == 1)
        }
    }

    @Test
    func `the leave after a failed join is sent again while no reply to it arrives`() throws {
        try scripted { gateway in
            let client = try gateway.connected { $0.requestTimeout = .seconds(1) }
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            gateway.pass(1100)
            #expect(joining.isOutcomeUnknown)
            #expect(try gateway.untilSent("sys/leave", 1).cmd == gateway.untilSent("sys/leave", 2).cmd)
        }
    }

    @Test
    func `the leave after a failed join is not sent again once the app has joined the room anew`() throws {
        try scripted { gateway in
            let client = try gateway.connected { $0.requestTimeout = .seconds(1) }
            let failed = gateway.start { try await client.join("counter", id: "r1") }
            gateway.pass(1100)
            #expect(failed.isOutcomeUnknown)
            #expect(gateway.sent("sys/leave").count == 1)

            // The server did the cleanup, but its reply is lost too. The app joins again at once, and this time it works.
            let seen = try gateway.join(client).watch()

            // A second copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
            gateway.pass(6000)
            gateway.deliver(changed(1, 1))
            #expect(gateway.sent("sys/leave").count == 1)
            #expect(seen.value == ["S0", "E1#1"])
        }
    }

    @Test
    func `a join the server refused leaves nothing to clean up`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            gateway.reply(try gateway.untilSent("sys/join", 1), ["status": "rejected", "code": "room-full"])
            gateway.pass(1000)
            #expect(joining.failure == .rejected(code: "room-full", reason: nil))
            #expect(gateway.sent("sys/leave").isEmpty)
        }
    }

    @Test
    func `a join whose caller is cancelled is given up, unless somebody else waits for it too`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let first = gateway.start { try await client.join("counter", id: "r1") }
            let second = gateway.start { try await client.join("counter", id: "r1") }
            let join = try gateway.untilSent("sys/join", 1)
            first.cancel()
            gateway.settle()
            #expect(first.error is CancellationError)
            #expect(gateway.sent("sys/leave").isEmpty)
            gateway.deliver(snapshot())
            gateway.reply(join, joinedReply)
            #expect(try second.value.view(as: Counter.self).value == 0)

            let alone = gateway.start { try await client.join("counter", id: "r2") }
            _ = try gateway.untilSent("sys/join", 2)
            alone.cancel()
            gateway.settle()
            #expect(gateway.sent("sys/leave").map(\.topic) == ["rooms/counter/r2/sys/leave"])
        }
    }

    @Test
    func `callers that ask for a room with different arguments get the join of the first, with all of its handlers`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let seen = Box<[String]>()
            let second = Box<Call<Room>?>(nil)
            let first = gateway.start {
                try await client.join("counter", id: "r1", create: true, options: value(1), data: value(2)) { room in
                    // Another caller asks for the room while this one still adds its handlers, and gets as far as it can.
                    second.value = Call.started(on: gateway) {
                        try await client.join("counter", id: "r1", options: value(3), data: value(4))
                    }
                    gateway.pass(100)
                    #expect(gateway.sent("sys/join").isEmpty)
                    room.watch(seen)
                }
            }

            // What goes out is what the first caller asked for, and nothing of the second.
            let join = try gateway.untilSent("sys/join", 1)
            #expect(join.body == ["cmd": .string(join.cmd), "create": true, "options": value(1), "data": value(2)])
            gateway.deliver(snapshot())
            gateway.reply(join, joinedReply)
            #expect(try second.value?.value == first.value)
            #expect(seen.value == ["S0"])
            #expect(gateway.sent("sys/join").count == 1)
        }
    }

    @Test
    func `a caller that is cancelled while it adds its handlers does not take the room from another one`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let second = Box<Call<Room>?>(nil)
            let first = gateway.start {
                try await client.join("counter", id: "r1") { _ in
                    second.value = Call.started(on: gateway) { try await client.join("counter", id: "r1") }
                    withUnsafeCurrentTask { $0?.cancel() }
                }
            }
            gateway.settle()
            #expect(first.error is CancellationError)
            #expect(gateway.sent("sys/leave").isEmpty)
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 1), joinedReply)
            #expect(try second.value?.value.isClosed == false)

            // With nobody else, nothing is sent, and the next one joins as if nothing had been there.
            let alone = gateway.start {
                try await client.join("counter", id: "r2") { _ in withUnsafeCurrentTask { $0?.cancel() } }
            }
            #expect(alone.error is CancellationError)
            #expect(gateway.sent("sys/join").count == 1)
            _ = gateway.start { try await client.join("counter", id: "r2") }
            #expect(gateway.sent("sys/join").count == 2)
        }
    }

    @Test
    func `a name the server does not take is refused before anything is sent`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let long = String(repeating: "x", count: 129)
            let names = [("", "r1"), ("counter", "a/b"), ("counter", "a\n"), ("counter", long), ("counter", "é"), ("$user", "me")]
            for (type, id) in names {
                let joining = gateway.start { try await client.join(type, id: id) }
                guard case .invalidArgument = joining.failure else { return #expect(Bool(false), "\(type)/\(id) was taken") }
            }
            #expect(gateway.published.value.isEmpty)
            let room = try gateway.join(client)
            guard case .invalidArgument = gateway.start({ try await room.request("a b") }).failure,
                case .invalidArgument = gateway.start({ try await room.send("") }).failure
            else { return #expect(Bool(false), "a command's name was taken") }
            #expect(gateway.published.value.count == 1)
        }
    }

    // MARK: - A command answered with not-joined

    @Test
    func `a command waits while the join it needs cannot be done yet, and goes out again once the room is back`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)
            gateway.reply(first, Self.notJoined)
            // The join the command needs fails for a passing reason, twice.
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.reply(try gateway.untilSent("sys/join", 3), unavailable)

            // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
            let last = try gateway.untilSent("sys/join", 4)
            #expect(gateway.sent("cmd/add").count == 1)
            #expect(adding.isPending)
            let joins = gateway.sent("sys/join").map(\.at)
            #expect(500...600 ~= joins[2] - joins[1])
            #expect(1000...1100 ~= joins[3] - joins[2])

            // Back in the room: the command goes out again at once, and not when its retry comes round, under its own id.
            gateway.deliver(snapshot())
            gateway.reply(last, joinedReply)
            #expect(gateway.sent("cmd/add").map(\.cmd) == [first.cmd, first.cmd])
            gateway.reply(first, ok(5))
            #expect(try adding.value == 5)
            #expect(gateway.sent("sys/join").count == 4)
        }
    }

    @Test
    func `no join is started before the one that is already waiting for its next try`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", as: Int.self) }
            let add = try gateway.untilSent("cmd/add", 1)
            gateway.reply(add, Self.notJoined)
            gateway.reply(try gateway.untilSent("sys/join", 2), unavailable)

            // A second command, made while the room waits to join again, waits for that join.
            let subtracting = gateway.start { try await room.request("subtract", as: Int.self) }
            #expect(gateway.sent("sys/join").count == 2)

            // Both commands go out once the room is back, each once.
            let rejoin = try gateway.untilSent("sys/join", 3)
            gateway.deliver(snapshot())
            gateway.reply(rejoin, joinedReply)
            #expect(gateway.sent("cmd/add").map(\.cmd) == [add.cmd, add.cmd])
            #expect(gateway.sent("cmd/subtract").count == 1)
            gateway.reply(add, ok(5))
            gateway.reply(try gateway.untilSent("cmd/subtract", 1), ok(4))
            #expect(try adding.value == 5)
            #expect(try subtracting.value == 4)
            #expect(gateway.sent("sys/join").count == 3)
        }
    }

    @Test
    func `a command is not sent again by its retry while the room is still waiting to join`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", as: Int.self) }
            let first = try gateway.untilSent("cmd/add", 1)
            gateway.reply(first, Self.notJoined)

            // The join keeps failing for longer than the retry interval (3 s): 0.5 s, 1 s, 2 s, then 4 s.
            for attempt in 2...5 { gateway.reply(try gateway.untilSent("sys/join", attempt), unavailable) }
            let last = try gateway.untilSent("sys/join", 6)
            #expect(last.at - first.at > 3000)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.deliver(snapshot())
            gateway.reply(last, joinedReply)
            #expect(gateway.sent("cmd/add").count == 2)
            gateway.reply(first, ok(5))
            #expect(try adding.value == 5)
        }
    }

    // MARK: - A rejoin

    @Test
    func `a rejoin that the room cannot read ends the room as removed and is not tried again`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let closed = Box<[ClosedInfo]>()
            room.onClosed { closed.add($0) }
            gateway.reconnected()
            let reason = "The payload could not be read."
            let answer: JSON = ["status": "rejected", "code": "bad-payload", "reason": .string(reason)]
            gateway.reply(try gateway.untilSent("sys/join", 2), answer)
            #expect(room.closedReason == .removed)
            #expect(closed.value == [ClosedInfo(reason: .removed, message: reason)])
            gateway.pass(60_000)
            #expect(gateway.sent("sys/join").count == 2)
        }
    }

    @Test
    func `a rejoin of a room that is gone ends it as lost`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), ["status": "error", "code": "room-not-found"])
            gateway.pass(30_000)
            #expect(room.closedReason == .lost)
            #expect(gateway.sent("sys/join").count == 2)
        }
    }

    @Test
    func `a rejoin is tried less and less often while the room cannot be reached`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            gateway.reconnected()
            for attempt in 2...9 { gateway.reply(try gateway.untilSent("sys/join", attempt), unavailable) }
            #expect(!room.isClosed)
            let joins = gateway.sent("sys/join").dropFirst().map(\.at)
            #expect(zip(joins, joins.dropFirst()).map { $1 - $0 } == [500, 1000, 2000, 4000, 8000, 15000, 15000])
        }
    }

    // MARK: - Messages

    @Test
    func `a message that cannot be read is dropped, and the next one is not`() throws {
        try scripted { gateway in
            let seen = try gateway.join(try gateway.connected()).watch()
            let messages = [
                "",
                "{",
                "null",
                "[]",
                #"{"t":"changed"}"#,
                #"{"t":"changed","room":"counter/r1"}"#,
                #"{"t":1,"room":"counter/r1"}"#,
                #"{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":3}"#,
                #"{"t":"$presence","room":"counter/r1","ri":"i1","se":"e1","seq":1,"d":null}"#,
                #"{"t":"changed","room":"counter/other","ri":"i1","se":"e1","seq":1}"#,
                #"{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":99999999999999999999}"#,
                String(repeating: "[", count: 100_000),
            ]
            for message in messages { gateway.connection.deliver(Data(message.utf8)) }

            // The presence event names no player: it is not shown, and the stream goes on behind it.
            gateway.connection.deliver(Data([0xff, 0xfe]))
            gateway.deliver(changed(2, 2))
            #expect(seen.value == ["S0", "E2#2"])
        }
    }

    @Test
    func `a request whose data has no form in JSON fails, and sends nothing`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let before = gateway.published.value.count
            #expect(gateway.start { try await room.request("add", Double.nan) }.error is EncodingError)
            #expect(gateway.start { try await room.send("add", Double.nan) }.error is EncodingError)
            #expect(gateway.published.value.count == before)
        }
    }

    @Test
    func `a request is not sent when 1,000 are waiting already`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let waiting = (0..<1000).map { _ in gateway.start { try await room.request("add", json: nil) } }
            guard case .notSent = gateway.start({ try await room.request("add") }).failure else {
                return #expect(Bool(false), "one more was sent")
            }
            gateway.reply(gateway.sent("cmd/add")[0], ["status": "ok"])
            #expect(try waiting[0].value.isNull)
            _ = gateway.start { try await room.request("last") }
            #expect(gateway.sent("cmd/last").count == 1)
        }
    }

    @Test
    func `a message is not sent when 1,000 wait on the connection, and the caller is told`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let waiting = gateway.start { try await room.request("early") }
            gateway.unsent = 1000
            let before = gateway.published.value.count
            for call in [
                gateway.start { try await room.send("add") }, gateway.start { try await room.request("add") },
            ] {
                guard case .notSent = call.failure else { return #expect(Bool(false), "\(String(describing: call.error))") }
            }
            // One that was taken before keeps waiting, although it cannot be sent again just now.
            gateway.pass(3500)
            #expect(waiting.isPending)
            #expect(gateway.published.value.count == before)

            // The client's own messages still have places. Without one they are tried again.
            gateway.unsent = 2000
            let leaving = gateway.start { try await room.leave() }
            #expect(gateway.sent("sys/leave").isEmpty)
            gateway.unsent = 1999
            gateway.pass(3500)
            gateway.reply(try #require(gateway.sent("sys/leave").first), ["status": "ok"])
            #expect(!leaving.isPending)

            gateway.unsent = 0
            gateway.reply(gateway.sent("cmd/early")[0], ["status": "ok"])
            try waiting.value
        }
    }

    @Test
    func `events that wait for a missing one are limited by their size too`() throws {
        try scripted { gateway in
            let seen = try gateway.join(try gateway.connected { $0.maxIncomingMessageBytes = 4_096 }).watch()

            // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
            for seq in 2...18 { gateway.deliver(changed(seq, seq), bytes: 4_000) }
            gateway.deliver(changed(1, 1))
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body["seq"] == 1)
            gateway.deliver(snapshot(at: 2, value: 2))
            gateway.reply(sync, resynced)
            #expect(seen.value == ["S0", "E1#1", "S2"] + (3...18).map { "E\($0)#\($0)" })
        }
    }

    @Test
    func `C43 no more members are kept than a snapshot could list`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected { $0.maxIncomingMessageBytes = 4_096 })
            let told = Box(0)
            room.onPresence { _ in _ = told.next() }
            func name(_ number: Int) -> String { "p\(number / 10)\(number % 10)" }
            func player(_ number: Int) -> JSON { .string(name(number) + String(repeating: "x", count: 97)) }
            var seq = 0
            func present(_ number: Int, _ status: String = "online") {
                seq += 1
                gateway.deliver([
                    "t": "$presence", "room": .string(roomKey), "ri": "i1", "se": "e1", "seq": .integer(seq),
                    "d": ["player": player(number), "status": .string(status), "role": "abcdefgh"],
                ])
            }
            func names() -> [String] { room.members.map { String($0.player.prefix(3)) } }

            // Each takes 128 bytes at least, so 32 of them fill a message.
            for number in 0..<40 { present(number) }
            #expect(told.value == 40)
            #expect(names() == (0..<32).map(name))

            // One that is there changes, one leaves, and another one takes the place.
            present(5, "reconnecting")
            present(0, "left")
            present(50)
            present(51)
            #expect(told.value == 44)
            #expect(names().count == 32)
            #expect(names().suffix(2) == ["p05", "p50"])

            // A snapshot counts anew.
            seq = 50
            let member: JSON = ["player": player(1), "role": "abcdefgh", "status": "online"]
            gateway.deliver(snapshot(at: 50) + ["members": [member]])
            for number in 2..<40 { present(number) }
            #expect(names() == (1...32).map(name))
        }
    }

    @Test
    func `messages that have arrived are limited by their size while the client has no time for them`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected { $0.maxIncomingMessageBytes = 4_096 })
            let seen = room.watch()
            gateway.settle()

            // They all arrive before the client does anything. The rest is lost, as on a bad network, and the room makes up
            // for it.
            for seq in 1...30 { gateway.connection.request.onMessage(sized(changed(seq, seq), 4_000)) }
            gateway.settle()
            #expect(seen.value == ["S0"] + (1...15).map { "E\($0)#\($0)" })
            gateway.deliver(changed(31, 31))
            let sync = try gateway.untilSent("sys/sync", 1)
            #expect(sync.body["seq"] == 15)
            gateway.deliver(snapshot(at: 31, value: 31))
            gateway.reply(sync, resynced)
            #expect(seen.value.last == "S31")

            // What was worked off makes room again.
            for seq in 32...60 { gateway.deliver(changed(seq, seq), bytes: 4_000) }
            #expect(seen.value.last == "E60#60")
        }
    }

    @Test
    func `a sync that one caller gives up goes on for the others`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let givenUp = gateway.start { try await room.sync() }
            let waiting = gateway.start { try await room.sync() }
            givenUp.cancel()
            gateway.settle()
            #expect(givenUp.error is CancellationError)
            #expect(try gateway.got { await room.waitingCalls } == 1)

            gateway.reply(try gateway.untilSent("sys/sync", 1), inSync)
            try waiting.value
            #expect(gateway.sent("sys/sync").count == 1)
        }
    }

    @Test
    func `C39 a sync of an earlier connection is not sent on the next one, and does not end the sync made there`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let first = gateway.start { try await room.sync() }
            #expect(gateway.sent("sys/sync").count == 1)
            gateway.reconnected()
            #expect(!first.isPending)
            gateway.deliver(snapshot(se: "e2"))
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)

            let second = gateway.start { try await room.sync() }
            #expect(gateway.sent("sys/sync").count == 2)
            // Past the first one's time, and not past the second one's.
            gateway.pass(4500)
            #expect(second.isPending)
            let syncs = gateway.sent("sys/sync")
            #expect(syncs.dropFirst().allSatisfy { $0.cmd == syncs[1].cmd })
            gateway.reply(syncs[1], inSync)
            try second.value
        }
    }

    // MARK: - Memory

    @Test
    func `a client is released once it is closed, whatever its handlers hold`() throws {
        let gateway = ScriptedGateway()
        weak var core: ClientCore?
        func use() throws {
            let client = try gateway.connected()
            core = client.core
            let room = try gateway.join(client)
            room.on("changed") { (_: Counter, _) in }
            room.onSnapshot { (_: Counter, _) in }
            room.on("changed") { (_: Counter, _) in _ = room.isClosed }
            room.onPresence { _ in _ = client.state }
            client.onStateChange { _ in _ = client.state }
            gateway.deliver(changed(1, 1))
        }
        try use()
        #expect(gateway.isReleased { core })
    }

    @Test
    func `the handlers of the user channel do not keep the client`() throws {
        let gateway = ScriptedGateway()
        weak var core: ClientCore?
        func use() throws {
            let seen = Box<[Counter]>()
            let connecting = gateway.connecting {
                $0.onUserChannel = { user in user.on("invite") { (data: Counter, _) in seen.add(data) } }
            }
            gateway.connection.accept()
            core = try connecting.value.core
        }
        try use()
        #expect(gateway.isReleased { core })
    }

    @Test
    func `requests that are refused at once are released`() throws {
        let gateway = ScriptedGateway()
        weak var core: ClientCore?
        func use() throws {
            let client = try gateway.connected()
            core = client.core
            let room = try gateway.join(client)
            let waiting = (0..<1000).map { _ in gateway.start { try await room.request("add") } }
            for _ in 0..<3 {
                #expect(gateway.start { try await room.request("add") }.failure != nil)
                #expect(gateway.start { try await room.history() }.failure != nil)
            }
            #expect(waiting.allSatisfy { $0.isPending })
        }
        try use()
        #expect(gateway.isReleased { core })
    }

    @Test
    func `a request whose caller is cancelled is not sent again, and its late reply changes nothing`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add") }
            let first = try gateway.untilSent("cmd/add", 1)
            adding.cancel()
            gateway.pass(10_000)
            #expect(adding.error is CancellationError)
            #expect(gateway.sent("cmd/add").count == 1)
            gateway.reply(first, ["status": "error", "code": "not-member"])
            #expect(!room.isClosed)
        }
    }

    // MARK: - Types

    private struct Add: Codable, Sendable {
        var amount: Int
    }

    @Test
    func `views, events, requests and results are converted to the app's own types`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = Box<[Counter]>()
            room.onSnapshot(as: Counter.self) { view, _ in seen.add(view) }
            room.on("changed", as: Counter.self) { data, _ in seen.add(data) }
            gateway.deliver(changed(1, 1))
            #expect(seen.value.map(\.value) == [0, 1])
            #expect(try room.view(as: Counter.self) == Counter(value: 0))

            let adding = gateway.start { try await room.request("add", Add(amount: 5), as: Int.self) }
            #expect(gateway.sent("cmd/add").map { $0.body["d"] } == [["amount": 5]])
            gateway.reply(gateway.sent("cmd/add")[0], ok(6))
            #expect(try adding.value == 6)

            // Whoever asks for nothing gets nothing, whatever the handler on the server returns.
            let ignored = gateway.start { try await room.request("add") }
            #expect(gateway.sent("cmd/add")[1].body["d"] == nil)
            gateway.reply(try gateway.untilSent("cmd/add", 2), ok(7))
            try ignored.value
            let nothing = gateway.start { try await room.request("add", as: Int?.self) }
            gateway.reply(try gateway.untilSent("cmd/add", 3), ["status": "ok"])
            #expect(try nothing.value == nil)
            let wrong = gateway.start { try await room.request("add", as: Int.self) }
            gateway.reply(try gateway.untilSent("cmd/add", 4), ok("many"))
            #expect(wrong.error is DecodingError)

            // A field the app's type does not have does no harm.
            gateway.deliver(changed(2, 2) + ["d": ["value": 2, "new": true]])
            #expect(seen.value.last == Counter(value: 2))
        }
    }

    @Test
    func `the app's own coders read and write its data`() throws {
        struct Note: Codable, Sendable, Equatable {
            var sentAt: Int
        }

        try scripted { gateway in
            let client = try gateway.connected {
                $0.encoder.keyEncodingStrategy = .convertToSnakeCase
                $0.decoder.keyDecodingStrategy = .convertFromSnakeCase
            }
            let room = try gateway.join(client)
            let seen = Box<[Note]>()
            room.on("noted", as: Note.self) { note, _ in seen.add(note) }
            gateway.deliver(changed(1, 1) + ["t": "noted", "d": ["sent_at": 7]])
            #expect(seen.value == [Note(sentAt: 7)])
            try gateway.got { try await room.send("note", Note(sentAt: 8)) }
            #expect(gateway.sent("cmd/note").map { $0.body["d"] } == [["sent_at": 8]])
        }
    }

    // MARK: - Handlers

    @Test
    func `a handler that throws stops neither the others nor the client, and the app is told`() throws {
        struct AppBug: Error {}

        try scripted { gateway in
            let errors = Box<[any Error]>()
            let room = try gateway.join(try gateway.connected { $0.onHandlerError = { errors.add($0) } })
            room.on("changed") { (_: RawJSON, _) in throw AppBug() }
            room.on("changed", as: Add.self) { _, _ in Issue.record("the data has no amount") }
            let seen = room.watch()
            gateway.deliver(changed(1, 1))
            gateway.deliver(changed(2, 2))
            #expect(seen.value == ["S0", "E1#1", "E2#2"])
            #expect(errors.value.map { $0 is AppBug } == [true, false, true, false])
            #expect(errors.value[1] is DecodingError)
        }
    }

    @Test
    func `a handler is not called any more once it is removed, also while handlers are being called`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let calls = Box(0)
            let added = Box<HandlerRegistration?>(nil)
            added.value = room.on("changed") { (_: RawJSON, _) in
                calls.value += 1
                added.value?.remove()
            }
            gateway.deliver(changed(1, 1))
            gateway.deliver(changed(2, 2))
            #expect(calls.value == 1)
        }
    }

    @Test
    func `the next handler is called when the one before it has returned`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = Box<[String]>()
            let first = Promise<Void>()
            room.on("changed", as: Counter.self) { data, _ in
                seen.add("\(data.value) begins")
                if data.value == 1 { try await first.value() }
                seen.add("\(data.value) ends")
            }
            gateway.deliver(changed(1, 1))
            gateway.deliver(changed(2, 2))
            #expect(seen.value == ["1 begins"])
            first.complete(.success(()))
            gateway.settle()
            #expect(seen.value == ["1 begins", "1 ends", "2 begins", "2 ends"])
        }
    }

    @Test
    func `a handler for every event gets their names, and not the protocol's own events`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = Box<[String]>()
            let added = room.onAny { name, data, meta in seen.add("\(name) \(data) \(meta.seq)") }
            gateway.deliver(presence(1, "bob", "online"))
            gateway.deliver(changed(2, 7))
            added.remove()
            gateway.deliver(changed(3, 8))
            #expect(seen.value == [#"changed {"value":7} 2"#])
        }
    }

    @Test
    func `presence tells of joins, drops, returns and leaves, and members follow`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = Box<[String]>()
            room.onPresence { seen.add("\($0.player) \($0.role ?? "") \($0.status) of \(room.members.count)") }
            for (index, status) in ["online", "reconnecting", "online", "left"].enumerated() {
                gateway.deliver(presence(index + 1, "bob", status, role: "black"))
            }
            let expected = [
                "bob black online of 1", "bob black reconnecting of 1", "bob black online of 1", "bob black left of 0",
            ]
            #expect(seen.value == expected)
            gateway.deliver(presence(5, "alice", "online", role: "white"))
            #expect(room.you?.role == "white")
        }
    }

    // MARK: - Leaving

    @Test
    func `leave tells the server, ends the room for the app, and calls no handler`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let closed = Box<[ClosedInfo]>()
            room.onClosed { closed.add($0) }
            let seen = room.watch()
            let leaving = gateway.start { try await room.leave() }
            #expect(room.closedReason == .left)
            gateway.deliver(changed(1, 1))
            gateway.reply(try gateway.untilSent("sys/leave", 1), ["status": "ok", "code": "left"])
            try leaving.value
            try gateway.got { try await room.leave() }
            #expect(gateway.sent("sys/leave").count == 1)
            #expect(seen.value == ["S0"])
            #expect(closed.value.isEmpty)
        }
    }

    private func presence(_ seq: Int, _ player: String, _ status: String, role: String? = nil) -> JSON {
        [
            "t": "$presence",
            "room": .string(roomKey),
            "ri": "i1",
            "se": "e1",
            "seq": .integer(seq),
            "d": JSON(["player": .string(player), "status": .string(status), "role": role.map(JSON.string)]),
        ]
    }
}
