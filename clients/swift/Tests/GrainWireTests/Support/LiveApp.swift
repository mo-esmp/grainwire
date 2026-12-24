import Foundation
import Testing

@testable import GrainWire

/// The apps of a test that talk to the real server.
struct LiveApp: Sendable {
    let host: TestHost
    private let opened = Box<[GrainWireClient]>()

    func open(
        _ player: String, url: URL? = nil, _ configure: (inout Setup) -> Void = { _ in }
    ) async throws -> GrainWireClient {
        var setup = Setup()
        setup.username = player
        setup.reconnectDelay = .milliseconds(100)
        setup.maxReconnectDelay = .milliseconds(500)
        configure(&setup)
        let client = try await GrainWireClient.connect(
            url: url ?? host.url, token: setup.token, options: setup.options, onUserChannel: setup.onUserChannel)
        opened.add(client)
        return client
    }

    /// A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half a second
    /// of grace after the room hears of the lost connection, which it does at once or, when that call is lost, when the
    /// gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
    func openAwayForLong(_ player: String) async throws -> GrainWireClient {
        try await open(player) {
            $0.reconnectDelay = .seconds(3)
            $0.maxReconnectDelay = .seconds(4)
        }
    }

    fileprivate init(_ host: TestHost) {
        self.host = host
    }

    fileprivate func close() {
        for client in opened.value { client.close() }
    }
}

/// Runs a test against the real server. Its clients are closed afterwards.
func live(_ body: (LiveApp) async throws -> Void) async throws {
    let app = LiveApp(try await TestHost.shared)
    defer { app.close() }
    try await body(app)
}

struct TimedOut: Error, CustomStringConvertible {
    var description: String
}

/// Waits until `condition` is true. The test ends when that takes too long.
func until(
    _ what: String, within: Duration = .seconds(10), _ condition: () throws -> Bool
) async throws {
    let deadline = ContinuousClock.now + within
    while try !condition() {
        if ContinuousClock.now > deadline { throw TimedOut(description: "timed out waiting for: \(what)") }
        try await Task.sleep(for: .milliseconds(20))
    }
}

/// An id for a room, or a user, that no other test uses.
func newRoom() -> String { UUID().uuidString.lowercased() }

/// What a room of the test server shows the app.
struct Seen: Sendable {
    let values = Box<[Int]>()
    let seqs = Box<[Int]>()
    let snapshots = Box<[Int]>()
    let said = Box<[String]>()
    let positions = Box<[Int]>()
    let presence = Box<[Member]>()

    init(_ room: Room) {
        room.onSnapshot { [snapshots, values] (view: Counter, _) in
            snapshots.add(view.value)
            values.add(view.value)
        }
        room.on("changed") { [values, seqs] (data: Counter, meta) in
            values.add(data.value)
            seqs.add(meta.seq)
        }
        room.on("said") { [said, positions] (data: Said, meta) in
            positions.add(meta.historyPosition ?? 0)
            said.add(meta.replayed ? "\(data.text) (replayed)" : data.text)
        }
        room.onPresence { [presence] in presence.add($0) }
    }

    func count(_ player: String, _ status: PresenceStatus) -> Int {
        presence.value.count { $0.player == player && $0.status == status }
    }

    func saw(_ player: String, _ status: PresenceStatus) -> Bool { count(player, status) > 0 }
}

struct Said: Codable, Sendable {
    var text: String
}

struct Amount: Codable, Sendable {
    var amount: Int
}

extension Room {
    @discardableResult
    func add(_ amount: Int = 1) async throws -> Int { try await request("add", Amount(amount: amount), as: Int.self) }

    func say(_ text: String) async throws { try await request("say", Said(text: text)) }
}
