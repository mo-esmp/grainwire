import Foundation
import Testing

@testable import GrainWire

/// The real client against a real GrainWire server (tests/GrainWire.TestHost), which also loses messages and cuts connections on
/// purpose.
@Suite(.serialized, .enabled(if: TestHost.isAvailable), .timeLimit(.minutes(1)))
struct LiveTests {
    // Some of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both at QoS 2,
    // which the gateway honours in both directions.

    @Test(arguments: [(1, 0), (2, 2)])
    func `C01 joins, sends commands and receives events in order`(commandQoS: Int, inboxQoS: Int) async throws {
        struct View: Decodable {
            var value: Int
            var viewer: String
        }

        try await live { app in
            let id = newRoom()
            func open(_ player: String) async throws -> GrainWireClient {
                try await app.open(player) { ($0.commandQoS, $0.inboxQoS) = (commandQoS, inboxQoS) }
            }
            let (alice, bob) = (try await open("alice"), try await open("bob"))
            #expect(alice.playerID == "alice")

            let aliceRoom = try await alice.join("counter", id: id, create: true, options: ["start": 10])
            #expect(try aliceRoom.view(as: View.self).value == 10)
            #expect(try aliceRoom.view(as: View.self).viewer == "alice")
            #expect(aliceRoom.you == Member(player: "alice", role: "owner", status: .online))
            let bobRoom = try await bob.join("counter", id: id, data: ["role": "spectator"])
            #expect(bobRoom.you?.role == "spectator")
            #expect(Set(bobRoom.members.map(\.player)) == ["alice", "bob"])
            try await until("alice sees bob join") { aliceRoom.members.count == 2 }

            let seen = Seen(bobRoom)
            for number in 1...20 { #expect(try await aliceRoom.add() == 10 + number) }
            try await until("bob receives 20 events") { seen.seqs.value.count == 20 }
            #expect(seen.seqs.value == Array(1...20))
            #expect(seen.values.value == Array(10...30))

            // Joining again returns the same room.
            #expect(try await bob.join("counter", id: id) == bobRoom)
        }
    }

    @Test
    func `C42 reconnects and goes on after a message larger than it accepts`() async throws {
        try await live { app in
            let player = "user-\(newID())"
            let client = try await app.open(player) { $0.maxIncomingMessageBytes = 4_096 }
            let room = try await client.join("counter", id: newRoom(), create: true)
            let states = Box<[ClientState]>()
            client.onStateChange { states.add($0) }

            // The server does not keep it. One that it keeps would come again with every snapshot.
            #expect(try await app.host.notify(player, "g1", keep: false, pad: 5_000) == "Sent")
            try await until("a new connection") { states.value.count == 2 }
            #expect(states.value == [.reconnecting, .connected])
            #expect(try await room.add() == 1)
        }
    }

    @Test(arguments: [(1, 0), (2, 2)])
    func `C05 reconnects by itself, gets the state back, and goes on without duplicates`(
        commandQoS: Int, inboxQoS: Int
    ) async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice") { ($0.commandQoS, $0.inboxQoS) = (commandQoS, inboxQoS) }
            let bob = try await app.open("bob") { ($0.commandQoS, $0.inboxQoS) = (commandQoS, inboxQoS) }
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let bobSees = Seen(try await bob.join("counter", id: id))
            let aliceSees = Seen(aliceRoom)
            let states = Box<[ClientState]>()
            bob.onStateChange { states.add($0) }

            try await aliceRoom.add()
            try await app.host.disconnect(bob)
            try await until("bob notices the drop") { states.value.contains(.reconnecting) }
            try await aliceRoom.add()  // bob misses this one, or gets it right after he is back
            try await until("bob reconnects") { states.value.last == .connected }
            try await until("bob gets a new snapshot") { bobSees.snapshots.value.count >= 2 }
            try await until("bob has the missed change") { bobSees.values.value.last == 2 }
            try await until("alice sees bob back") { aliceSees.saw("bob", .online) }
            try await aliceRoom.add()
            try await until("bob receives the next event") { bobSees.values.value.last == 3 }

            // What the app saw never went backwards and never repeated an event.
            #expect(bobSees.values.value == bobSees.values.value.sorted())
            #expect(Set(bobSees.seqs.value).count == bobSees.seqs.value.count)
            #expect(!aliceSees.saw("bob", .left))
        }
    }

    @Test(arguments: [(1, 0), (2, 2)])
    func `C08 sends a request again whose reply was lost, and the command still runs once`(
        commandQoS: Int, inboxQoS: Int
    ) async throws {
        try await live { app in
            let alice = try await app.open("alice") {
                ($0.commandQoS, $0.inboxQoS) = (commandQoS, inboxQoS)
                $0.retryInterval = .milliseconds(300)
            }
            let room = try await alice.join("pcounter", id: newRoom(), create: true)
            try await app.host.drop(alice, "$reply", 1)
            #expect(try await room.add(5) == 5)
            #expect(try await room.add(0) == 5)
        }
    }

    @Test
    func `C02 completes a join only once the room has its first snapshot, even when that snapshot is lost`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            try await app.host.drop(alice, "$snapshot", 1)

            // Two callers at once share the join and get the same, ready room.
            async let first = alice.join("counter", id: id, create: true, options: ["start": 4])
            async let second = alice.join("counter", id: id, create: true, options: ["start": 4])
            let room = try await first
            #expect(try await second == room)
            #expect(try room.view(as: Counter.self).value == 4)
            #expect(room.you?.role == "owner")
            #expect(try await room.add() == 5)
        }
    }

    @Test
    func `C03 reports refusals and failures as different errors`() async throws {
        try await live { app in
            let alice = try await app.open("alice")
            func code(_ call: () async throws -> Void) async -> String? {
                do { try await call() } catch GrainWireError.failed(let code, _) { return code } catch {}
                return nil
            }
            #expect(await code { _ = try await alice.join("counter", id: newRoom()) } == "room-not-found")
            #expect(await code { _ = try await alice.join("no-such-type", id: newRoom(), create: true) } != nil)
            await #expect(throws: GrainWireError.rejected(code: "create-denied", reason: "creation denied")) {
                _ = try await alice.join("counter", id: newRoom(), create: true, options: ["deny": true])
            }

            let room = try await alice.join("counter", id: newRoom(), create: true)
            await #expect(throws: GrainWireError.rejected(code: "custom-code", reason: "nope")) {
                try await room.request("add-then-reject", Amount(amount: 5))
            }
            #expect(await code { try await room.request("add-then-throw", Amount(amount: 5)) } == "handler-error")
            await #expect(throws: GrainWireError.self) { try await room.request("no-such-command") }
            #expect(try await room.add() == 1)  // none of the above changed anything

            let refusal = await #expect(throws: GrainWireError.self) { try await app.open("x") { $0.clientID = "short" } }
            guard case .connectFailed(_, reasonCode: 0x85) = refusal else {
                return #expect(Bool(false), "\(String(describing: refusal))")
            }
        }
    }

    @Test
    func `fails to connect with an error of its own when nobody answers`() async throws {
        let error = await #expect(throws: GrainWireError.self) {
            try await GrainWireClient.connect(url: #require(URL(string: "ws://127.0.0.1:1/mqtt")))
        }
        guard case .connectFailed(_, reasonCode: nil) = error else { return #expect(Bool(false), "\(String(describing: error))") }
    }

    @Test
    func `C04 follows presence, reconnecting and leaving`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("short-grace", id: id, create: true)
            let seen = Seen(aliceRoom)
            _ = try await bob.join("short-grace", id: id)
            try await until("bob online") { seen.saw("bob", .online) }

            bob.close()
            try await until("bob reconnecting") { seen.saw("bob", .reconnecting) }
            #expect(aliceRoom.members.first { $0.player == "bob" }?.status == .reconnecting)
            try await until("bob left") { seen.saw("bob", .left) }
            #expect(aliceRoom.members.map(\.player) == ["alice"])
        }
    }

    @Test
    func `C06 converges when the last event is lost and the room goes quiet`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob") { $0.syncInterval = .milliseconds(800) }
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let seen = Seen(try await bob.join("counter", id: id))
            try await app.host.drop(bob, "changed", 1)
            try await aliceRoom.add(7)
            try await until("bob catches up through a sync", within: .seconds(6)) { seen.snapshots.value.contains(7) }
            // The event itself was never delivered; its effect arrived with the snapshot.
            #expect(seen.seqs.value.isEmpty)
            try await aliceRoom.add()
            try await until("events continue after the snapshot") { seen.values.value.last == 8 }
        }
    }

    @Test
    func `C07 repairs a gap in the middle of the stream`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let seen = Seen(try await bob.join("counter", id: id))
            try await aliceRoom.add()
            try await app.host.drop(bob, "changed", 1)
            try await aliceRoom.add()  // lost
            try await aliceRoom.add()  // arrives, but cannot be placed yet
            try await until("bob ends on the right value") { seen.values.value.last == 3 }
            #expect(seen.values.value == seen.values.value.sorted())
            #expect(seen.snapshots.value.count >= 2)  // the first one, and the one that closed the gap
            try await aliceRoom.add()
            try await until("and keeps following") { seen.values.value.last == 4 }
        }
    }

    @Test
    func `C09 reports an unknown outcome, not a rejection, when no reply ever arrives`() async throws {
        try await live { app in
            let alice = try await app.open("alice") {
                $0.retryInterval = .milliseconds(200)
                $0.requestTimeout = .seconds(1)
            }
            let room = try await alice.join("counter", id: newRoom(), create: true)
            try await app.host.drop(alice, "$reply", 1000)
            let error = await #expect(throws: GrainWireError.self) { try await room.add(5) }
            guard case .outcomeUnknown = error else { return #expect(Bool(false), "\(String(describing: error))") }
            try await app.host.drop(alice, "$reply", 0)
            #expect(try await room.add(0) == 5)  // it was applied, exactly once
        }
    }

    @Test
    func `C10 finishes a request that was in flight when the connection dropped`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let room = try await alice.join("counter", id: id, create: true)
            let bobSees = Seen(try await bob.join("counter", id: id))

            // The command is applied, but its reply is lost and then the connection goes too.
            try await app.host.drop(alice, "$reply", 1)
            async let inFlight = room.request("add-async", Amount(amount: 3), as: Int.self)
            try await until("the command to be applied") { bobSees.values.value.last == 3 }
            try await app.host.disconnect(alice)

            // After the reconnect it is sent again under the same command id, and the room answers from its memory.
            #expect(try await inFlight == 3)
            #expect(try await room.add(0) == 3)
        }
    }

    @Test
    func `C11 fails fast instead of queueing while there is no connection`() async throws {
        try await live { app in
            let alice = try await app.open("alice") {
                $0.reconnectDelay = .seconds(2)
                $0.maxReconnectDelay = .seconds(2)
            }
            let room = try await alice.join("counter", id: newRoom(), create: true)
            try await app.host.disconnect(alice)
            try await until("alice notices the drop") { alice.state == .reconnecting }
            await #expect(throws: GrainWireError.notConnected) { try await room.add() }
            await #expect(throws: GrainWireError.notConnected) { try await room.send("add", Amount(amount: 1)) }
            try await until("alice reconnects") { alice.state == .connected }
            #expect(try await room.add() == 1)
        }
    }

    @Test
    func `C12 keeps a player with two clients online while both reconnect`() async throws {
        try await live { app in
            let id = newRoom()
            let watcherRoom = try await app.open("watcher").join("seconds-grace", id: id, create: true)
            let watcherSees = Seen(watcherRoom)
            let clients = [try await app.open("alice"), try await app.open("alice")]
            var sees: [Seen] = []
            for client in clients { sees.append(Seen(try await client.join("seconds-grace", id: id))) }
            let drops = Box([0, 0])
            for (index, client) in clients.enumerated() {
                client.onStateChange { state in if state == .reconnecting { drops.change { $0[index] += 1 } } }
            }
            for client in clients { try await app.host.disconnect(client) }
            try await until("both reconnect") {
                drops.value == [1, 1] && clients.allSatisfy { $0.state == .connected }
            }
            try await Task.sleep(for: .milliseconds(3500))  // longer than this room type's grace period

            try await watcherRoom.add(4)
            // The sequence number is what the handler records last.
            try await until("both receive the event") { sees.allSatisfy { $0.seqs.value.count == 1 } }
            #expect(sees.allSatisfy { $0.values.value.last == 4 })
            #expect(sees[0].seqs.value.last == sees[1].seqs.value.last)
            #expect(!watcherSees.saw("alice", .left))
            #expect(watcherRoom.members.first { $0.player == "alice" }?.status == .online)
        }
    }

    @Test
    func `C13 reconnects with a new token when the server closes for an expired one, and keeps its seat`() async throws {
        try await live { app in
            let id = newRoom()
            let tokens = Box(0)
            let bob = try await app.open("bob")
            let alice = try await app.open("alice") {
                $0.token = { "expires-in-ms:\(tokens.next() <= 2 ? 1500 : 60_000)" }
                // Longer than a connection lasts here, so that lasting does not start the back-off again.
                $0.maxReconnectDelay = .seconds(10)
            }
            let states = Box<[ClientState]>()
            alice.onStateChange { states.add($0) }
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let bobRoom = try await bob.join("counter", id: id)
            let aliceSees = Seen(aliceRoom)
            let bobSees = Seen(bobRoom)

            try await until("alice's token expires twice") { tokens.value == 3 && states.value.count == 4 }
            #expect(states.value == [.reconnecting, .connected, .reconnecting, .connected])
            try await until("alice joins her room again") { aliceSees.snapshots.value.count >= 2 }
            #expect(try await aliceRoom.add() == 1)
            try await until("bob receives alice's change") { bobSees.values.value.last == 1 }
            #expect(aliceRoom.you?.role == "owner")
            #expect(!bobSees.saw("alice", .left))
        }
    }

    @Test
    func `C14 closes a room whose rejoin cannot be read, and does not try again`() async throws {
        try await live { app in
            let alice = try await app.open("alice")
            let room = try await alice.join("strict-return", id: newRoom(), create: true, data: "nonsense")
            let closed = Box<[ClosedInfo]>()
            room.onClosed { closed.add($0) }
            try await app.host.disconnect(alice)
            try await until("the room closes because its rejoin cannot be read") { !closed.value.isEmpty }
            #expect(closed.value[0].reason == .removed)
            #expect(closed.value[0].message?.hasPrefix("The payload could not be read") == true)
            #expect(alice.state == .connected)
            try await Task.sleep(for: .milliseconds(300))  // a rejoin tried again would come within a few reconnect delays
            #expect(closed.value.count == 1)
            #expect(alice.state == .connected)
        }
    }

    @Test
    func `C15 tells the app when it is kicked, when the room closes, and when the room is lost`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let bobRoom = try await bob.join("counter", id: id)
            let closed = Box<[String]>()
            aliceRoom.onClosed { closed.add("alice \($0.reason) \($0.message ?? "")") }
            bobRoom.onClosed { closed.add("bob \($0.reason) \($0.message ?? "")") }
            try await aliceRoom.request("kick", ["player": "bob"])
            try await until("bob is told") { closed.value.count == 1 }
            await #expect(throws: GrainWireError.roomClosed(.kicked)) { try await bobRoom.add() }
            try await aliceRoom.request("close")
            try await until("alice is told") { closed.value.count == 2 }
            #expect(closed.value == ["bob kicked bye", "alice closed done"])

            // An in-memory room whose server-side state disappears.
            let lost = try await alice.join("counter", id: newRoom(), create: true)
            try await lost.request("deactivate")
            try await until("alice learns the room is lost") { lost.isClosed }
            #expect(lost.closedReason == .lost)
        }
    }

    @Test
    func `C16 follows a room with storage that restarted, without the app doing anything`() async throws {
        try await live { app in
            let room = try await app.open("alice").join("pcounter", id: newRoom(), create: true)
            let seen = Seen(room)
            try await room.add(9)
            try await room.request("deactivate")
            try await until("a snapshot from the restarted room") { seen.snapshots.value.contains(9) }
            #expect(try await room.add() == 10)
            try await until("events flow in the new epoch") { seen.values.value.last == 10 }
            #expect(!room.isClosed)
        }
    }

    @Test
    func `C17 stops following a room after leaving it`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let bobRoom = try await bob.join("counter", id: id)
            let seen = Seen(bobRoom)
            try await bobRoom.leave()
            try await aliceRoom.add()
            try await Task.sleep(for: .milliseconds(300))
            #expect(seen.seqs.value.isEmpty)
            #expect(bobRoom.closedReason == .left)
            await #expect(throws: GrainWireError.roomClosed(.left)) { try await bobRoom.add() }
        }
    }

    @Test
    func `C18 gets every kept event once and in order across a reconnect, and pages back to older ones`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            try await aliceRoom.say("before bob")
            let bobRoom = try await bob.join("counter", id: id)
            let seen = Seen(bobRoom)
            try await aliceRoom.say("one")
            try await until("bob receives the first kept event") { seen.said.value.count == 1 }
            try await app.host.disconnect(bob)
            try await until("bob notices the drop") { bob.state == .reconnecting }
            try await aliceRoom.say("two")  // bob misses these, or gets them right after joining again
            try await aliceRoom.request("typing")
            try await aliceRoom.say("three")
            try await until("bob has the kept events he missed") { seen.said.value.count == 3 }
            try await aliceRoom.say("four")
            try await until("bob has every kept event") { seen.said.value.count == 4 }

            // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
            let said = seen.said.value.map { $0.replacing(" (replayed)", with: "") }
            #expect(said == ["one", "two", "three", "four"])
            #expect(seen.positions.value == [2, 3, 4, 5])

            // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
            let page = try await bobRoom.history()
            #expect(page.events.map(\.name) == ["said"])
            #expect(page.events.map(\.position) == [1])
            #expect(try page.events.first?.data.decode(Said.self).text == "before bob")
            #expect(!page.more)
            #expect(try await bobRoom.history().events.isEmpty)

            // A named position reads from there, however often.
            let named = try await bobRoom.history(limit: 2, before: 5)
            #expect(named.events.map(\.position) == [3, 4])
            #expect(named.more)
        }
    }

    @Test
    func `C19 replays kept events that were lost on the way before the snapshot that repairs the gap`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob")
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let bobRoom = try await bob.join("counter", id: id)
            let seen = Box<[String]>()
            bobRoom.onSnapshot { (_: RawJSON, info) in seen.add(info.historyGap ? "snapshot with a gap" : "snapshot") }
            bobRoom.on("said", as: Said.self) { data, meta in seen.add(data.text + (meta.replayed ? " (replayed)" : "")) }

            // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's
            // answer to bob's place brings the two that were lost, and the third again, which is not given twice.
            try await app.host.drop(bob, "said", 2)
            for text in ["one", "two", "three"] { try await aliceRoom.say(text) }
            try await until("bob has the kept events that were lost") { seen.value.count == 5 }
            try await aliceRoom.say("four")
            try await until("bob receives the next kept event") { seen.value.contains("four") }
            #expect(seen.value == ["snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"])
        }
    }

    @Test
    func `C20 gets what was kept while it was out, after it was removed before anything was kept`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.openAwayForLong("bob")

            // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
            let aliceRoom = try await alice.join("quiet", id: id, create: true)
            let aliceSees = Seen(aliceRoom)
            let seen = Seen(try await bob.join("quiet", id: id))
            try await aliceRoom.add()
            try await until("bob receives an event") { seen.values.value.last == 1 }
            try await app.host.disconnect(bob)
            try await until("bob is removed") { aliceSees.saw("bob", .left) }
            try await aliceRoom.say("one")
            try await aliceRoom.say("two")
            try await until("bob has what was kept while he was out", within: .seconds(15)) { seen.said.value.count == 2 }
            #expect(seen.said.value == ["one (replayed)", "two (replayed)"])
            try await aliceRoom.say("three")
            try await until("bob receives the next kept event") { seen.said.value.count == 3 }
            #expect(seen.said.value.last == "three")
        }
    }

    @Test
    func `C21 follows the room again after it was removed while away`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.openAwayForLong("bob")
            let aliceRoom = try await alice.join("quick", id: id, create: true)
            let aliceSees = Seen(aliceRoom)
            let bobRoom = try await bob.join("quick", id: id)
            let seen = Seen(bobRoom)
            for _ in 1...3 { try await aliceRoom.add() }
            try await until("bob receives three events") { seen.values.value.last == 3 }
            try await app.host.disconnect(bob)
            try await until("bob is removed") { aliceSees.saw("bob", .left) }
            try await aliceRoom.add(10)
            try await aliceRoom.say("while bob was out")

            // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
            try await until("bob is back", within: .seconds(15)) { aliceSees.count("bob", .online) == 2 }
            try await until("bob has the state as it is now") { seen.snapshots.value.last == 13 }
            #expect(seen.said.value == ["while bob was out (replayed)"])

            // and the events after it, none of them dropped as one he already has.
            try await aliceRoom.add()
            try await until("bob receives the next event") { seen.values.value.last == 14 }
            #expect(!bobRoom.isClosed)
        }
    }

    private struct Invite: Decodable, Sendable {
        var game: String
    }

    @Test
    func `C22 gets notices from server code on every client of its user from the moment it is connected`() async throws {
        try await live { app in
            let player = "user-\(newRoom())"
            let seen = [Box<[String]>(), Box<[String]>()]
            func next(_ seen: Box<[String]>) async throws -> GrainWireClient {
                try await app.open(player) {
                    $0.onUserChannel = { $0.on("invite", as: Invite.self) { invite, _ in seen.add(invite.game) } }
                }
            }
            let first = try await next(seen[0])

            // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
            #expect(try await app.host.notify(player, "g1", keep: false) == "Sent")
            let second = try await next(seen[1])
            #expect(try await app.host.notify(player, "g2", keep: true) == "Sent")
            try await until("both get the notices") { seen[0].value.count == 2 && seen[1].value.count == 1 }
            #expect(seen.map(\.value) == [["g1", "g2"], ["g2"]])
            #expect(first.user != nil && second.user != nil)
        }
    }

    @Test
    func `C23 gives a new client the notices kept while the user had nothing open, before live ones`() async throws {
        try await live { app in
            let player = "user-\(newRoom())"
            #expect(try await app.host.notify(player, "g1", keep: true) == "Kept")
            #expect(try await app.host.notify(player, "lost", keep: false) == "Dropped")
            let seen = Box<[String]>()
            _ = try await app.open(player) {
                $0.onUserChannel = {
                    $0.on("invite", as: Invite.self) { invite, meta in
                        seen.add(invite.game + (meta.replayed ? " (replayed)" : ""))
                    }
                }
            }
            try await until("the kept notice") { seen.value.count == 1 }
            #expect(try await app.host.notify(player, "g2", keep: false) == "Sent")
            try await until("the live notice") { seen.value.count == 2 }
            #expect(seen.value == ["g1 (replayed)", "g2"])
        }
    }

    @Test
    func `C24 pages the history of a new client on from its catch-up, however early the app asks`() async throws {
        try await live { app in
            let player = "user-\(newRoom())"

            // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
            for game in ["g1", "g2", "g3"] {
                #expect(try await app.host.notify(player, game, keep: true, pad: 20_000) == "Kept")
            }

            let user = try #require(try await app.open(player).user)
            #expect(try await user.history(limit: 1).events.map(\.position) == [2])
            let second = try await user.history(limit: 1).events
            #expect(second.map(\.position) == [1])
            #expect(try second.first?.data.decode(Invite.self).game == "g1")
        }
    }

    @Test
    func `comes back with its rooms after pause and resume, and keeps its seat`() async throws {
        try await live { app in
            let id = newRoom()
            let alice = try await app.open("alice")
            let bob = try await app.open("bob") {
                $0.reconnectDelay = .seconds(5)
                $0.maxReconnectDelay = .seconds(5)
            }
            let aliceRoom = try await alice.join("counter", id: id, create: true)
            let aliceSees = Seen(aliceRoom)
            let bobRoom = try await bob.join("counter", id: id)
            let seen = Seen(bobRoom)
            bob.pause()
            try await until("bob is paused") { bob.state == .paused }
            try await until("alice sees bob away") { aliceSees.saw("bob", .reconnecting) }
            try await aliceRoom.add()
            try await aliceRoom.say("hello")
            await #expect(throws: GrainWireError.notConnected) { try await bobRoom.add() }

            let resumed = ContinuousClock.now
            bob.resume()
            try await until("bob has caught up") { !seen.said.value.isEmpty && seen.snapshots.value.last == 1 }
            #expect(ContinuousClock.now - resumed < .seconds(3))  // not after the back-off of 5 s
            #expect(seen.said.value == ["hello (replayed)"])
            #expect(try await bobRoom.add() == 2)
            #expect(!aliceSees.saw("bob", .left))

            // On a connection that is there, resume() only looks.
            let states = Box<[ClientState]>()
            bob.onStateChange { states.add($0) }
            bob.resume()
            try await Task.sleep(for: .milliseconds(500))
            #expect(states.value.isEmpty)
            #expect(try await bobRoom.add() == 3)
        }
    }

    @Test
    func `sends and reads text and numbers as they are`() async throws {
        try await live { app in
            let room = try await app.open("alice").join("counter", id: newRoom(), create: true)
            let seen = Seen(room)
            let text = "Zürich 🎲 \0 \"quoted\""
            try await room.say(text)
            try await until("the text comes back") { !seen.said.value.isEmpty }
            #expect(seen.said.value == [text])
            #expect(try await room.request("stamp", ["at": 9_007_199_254_740_993], as: Int.self) == 9_007_199_254_740_993)
        }
    }

    @Test
    func `a handler on the main actor is called there`() async throws {
        try await live { app in
            let board = Board()
            let room = try await app.open("alice").join("counter", id: newRoom(), create: true) { room in
                room.on("changed", as: Counter.self) { @MainActor data, _ in
                    MainActor.assertIsolated()
                    board.value = data.value
                }
            }
            try await room.add(3)
            for _ in 0..<500 where await board.value != 3 { try await Task.sleep(for: .milliseconds(20)) }
            #expect(await board.value == 3)
        }
    }
}

@MainActor
private final class Board {
    var value = 0
}
