import Foundation
import Synchronization
import Testing

@testable import GrainWire

/// The room of most scripted tests.
let roomKey = "counter/r1"

func value(_ value: Int) -> JSON { ["value": .integer(value)] }

/// A snapshot of a counter. A room that keeps events has `h`; the snapshot has a catch-up when `after` is given. `missed` are the
/// events of the catch-up: the position of each in the history, and its value.
func snapshot(
    at: Int = 0,
    value number: Int = 0,
    se: String = "e1",
    h: Int? = nil,
    after: Int? = nil,
    missed: [(h: Int, value: Int)]? = nil,
    gap: Bool = false
) -> JSON {
    JSON([
        "t": "$snapshot",
        "room": .string(roomKey),
        "ri": "i1",
        "se": .string(se),
        "at": .integer(at),
        "d": value(number),
        "members": [],
        "you": ["player": "alice", "status": "online"],
        "h": h.map(JSON.integer),
        "after": after.map(JSON.integer),
        "missed": missed.map { .array($0.map { ["t": "changed", "h": .integer($0.h), "d": value($0.value)] }) },
        "gap": gap ? true : nil as JSON?,
    ])
}

func changed(_ seq: Int, _ number: Int, se: String = "e1", h: Int? = nil) -> JSON {
    JSON([
        "t": "changed",
        "room": .string(roomKey),
        "ri": "i1",
        "se": .string(se),
        "seq": .integer(seq),
        "h": h.map(JSON.integer),
        "d": value(number),
    ])
}

/// A message that has this many bytes, with something in it that the client ignores.
func sized(_ message: JSON, _ bytes: Int) -> Data {
    let length = (message + ["pad": ""]).data.count
    return (message + ["pad": .string(String(repeating: "x", count: bytes - length))]).data
}

// The answers a gateway gives most often.
let joinedReply: JSON = ["status": "ok", "code": "joined"]
let resynced: JSON = ["status": "ok", "code": "resynced"]
let inSync: JSON = ["status": "ok", "code": "in-sync"]
let unavailable: JSON = ["status": "error", "code": "unavailable"]

func ok(_ data: JSON) -> JSON { ["status": "ok", "d": data] }

/// What the client has published.
struct Published {
    let topic: String
    let body: JSON
    let qos: Int
    let at: Int
    /// How long it may wait for the network.
    let patience: Duration?

    var cmd: String { body["cmd"]?.string ?? "" }
}

/// A connection the client asked for. The test decides what comes of it.
final class ScriptedConnection: TransportConnection {
    struct State {
        var subscribed: [(topic: String, qos: Int)] = []
        var probes = 0
        var closedByClient = false
    }

    private unowned let gateway: ScriptedGateway
    private let opened = Promise<Accepted>()
    private let state = Mutex(State())
    let request: TransportRequest

    /// When the client asked for it.
    let at: Int

    init(_ gateway: ScriptedGateway, _ request: TransportRequest, at: Int) {
        self.gateway = gateway
        self.request = request
        self.at = at
    }

    var subscribed: [(topic: String, qos: Int)] { state.withLock { $0.subscribed } }
    var probes: Int { state.withLock { $0.probes } }
    var closedByClient: Bool { state.withLock { $0.closedByClient } }

    /// The server accepts the connection. It names each of `versions` as its protocol version, in a property of its own.
    func accept(_ properties: [String: String] = ["gw-player": "alice"], versions: [String] = [], maximumQoS: Int = 2) {
        let properties = properties.map { ($0.key, $0.value) } + versions.map { ("gw-protocol", $0) }
        opened.complete(.success(Accepted(properties: properties, maximumQoS: maximumQoS)))
        gateway.settle()
    }

    func refuse(_ message: String = "Nobody there.", reasonCode: UInt8? = nil) {
        opened.complete(.failure(GrainWireError.connectFailed(message, reasonCode: reasonCode)))
        gateway.settle()
    }

    /// The connection ends, as the server's DISCONNECT says when it has a reason code.
    func end(_ reasonCode: UInt8? = nil) {
        request.onClosed(reasonCode)
        gateway.settle()
    }

    /// The client says when it has dealt with a message, since the connection reads on only then.
    func deliver(_ payload: Data) {
        let handled = Box(false)
        request.onMessages([payload]) { handled.value = true }
        #expect(!handled.value, "a message is dealt with on the client's own thread")
        gateway.settle()
        #expect(handled.value, "the client has not said that it has dealt with a message")
    }

    func open(inbox topic: String, qos: Int, accept: @escaping @Sendable (Accepted) throws -> Void) async throws -> Accepted {
        let accepted = try await opened.value()
        try accept(accepted)
        state.withLock { $0.subscribed.append((topic, qos)) }
        if gateway.endsOnceSubscribed { request.onClosed(nil) }
        return accepted
    }

    func publish(_ topic: String, _ payload: Data, qos: Int, limit: Int, patience: Duration?) -> Bool {
        if gateway.unsent >= limit { return false }
        gateway.published.add(Published(topic: topic, body: try! JSON(payload), qos: qos, at: gateway.now, patience: patience))
        return true
    }

    func probe() async throws {
        state.withLock { $0.probes += 1 }
        if !gateway.answersProbes { _ = try await Promise<Void>().value() }
    }

    func close() {
        state.withLock { $0.closedByClient = true }
        opened.complete(.failure(GrainWireError.connectFailed("Closed.", reasonCode: nil)))
    }
}

/// What a call that was started comes to: pending until it has a value or an error.
final class Call<Value: Sendable>: Sendable {
    private let task = Box<Task<Void, Never>?>(nil)
    private let result = Box<Result<Value, any Error>?>(nil)

    /// Starts a call that runs when the gateway next settles.
    static func started(on gateway: ScriptedGateway, _ body: @escaping @Sendable () async throws -> Value) -> Call {
        let call = Call()
        call.task.value = Task(executorPreference: gateway.time) {
            do { call.result.value = .success(try await body()) } catch { call.result.value = .failure(error) }
        }
        return call
    }

    var isPending: Bool { result.value == nil }

    /// What the call returned. The test ends when it is pending, or failed.
    var value: Value {
        get throws { try #require(result.value, "the call is not over").get() }
    }

    /// What the call failed with.
    var error: (any Error)? {
        if case .failure(let error) = result.value { error } else { nil }
    }

    /// What the call failed with, when it is one of the client's own errors.
    var failure: GrainWireError? { error as? GrainWireError }

    var isOutcomeUnknown: Bool { if case .outcomeUnknown = failure { true } else { false } }

    func cancel() { task.value?.cancel() }
}

/// How a client of a test connects: its options, and what else `connect` takes.
@dynamicMemberLookup
struct Setup: Sendable {
    var options = GrainWireOptions()
    var token: GrainWireClient.TokenProvider?
    var onUserChannel: @Sendable (UserChannel) -> Void = { _ in }

    /// Where the app's handlers run. Unless it is given, where everything else does.
    var handlers: (any TaskExecutor)?

    subscript<Value>(dynamicMember option: WritableKeyPath<GrainWireOptions, Value>) -> Value {
        get { options[keyPath: option] }
        set { options[keyPath: option] = newValue }
    }
}

/// A gateway the test scripts: it records what the client does, and the test decides what comes back. Time stands still until
/// the test lets it pass.
final class ScriptedGateway: Transport {
    let time = VirtualTime()
    let connections = Box<[ScriptedConnection]>()
    let published = Box<[Published]>()
    private let answers = Box(true)
    private let ends = Box(false)
    private let stuck = Box(0)
    private let client = Box<GrainWireClient?>(nil)

    var answersProbes: Bool {
        get { answers.value }
        set { answers.value = newValue }
    }

    /// Whether a connection ends right after its inbox was subscribed, before the client has seen that it was.
    var endsOnceSubscribed: Bool {
        get { ends.value }
        set { ends.value = newValue }
    }

    /// How many messages wait on the connection, as far as the client is told.
    var unsent: Int {
        get { stuck.value }
        set { stuck.value = newValue }
    }

    var now: Int { time.now() }

    /// The newest connection.
    var connection: ScriptedConnection { connections.value.last! }

    func makeConnection(_ request: TransportRequest) -> any TransportConnection {
        let connection = ScriptedConnection(self, request, at: now)
        connections.add(connection)
        return connection
    }

    // MARK: - Time

    func settle() { time.settle() }

    func pass(_ milliseconds: Int) { time.pass(milliseconds) }

    // MARK: - The app

    /// Starts a call, and runs it as far as it gets without time passing.
    func start<Value: Sendable>(_ body: @escaping @Sendable () async throws -> Value) -> Call<Value> {
        let call = Call.started(on: self, body)
        settle()
        return call
    }

    /// The value of a call that is over without time passing.
    @discardableResult
    func got<Value: Sendable>(_ body: @escaping @Sendable () async throws -> Value) throws -> Value {
        try start(body).value
    }

    /// Starts to connect. The random spread of the back-off is in its middle: every wait is exactly the delay.
    func connecting(_ configure: (inout Setup) -> Void = { _ in }) -> Call<GrainWireClient> {
        var setup = Setup()
        setup.clientID = "c1"
        configure(&setup)
        return start { [setup] in
            let url = URL(string: "ws://gateway.test/mqtt")!
            let core = ClientCore(
                settings: try Settings(url: url, token: setup.token, options: setup.options), transport: self,
                lane: self.time, appExecutor: self.time, handlerExecutor: setup.handlers, jitter: { 0.5 })
            let client = try await GrainWireClient.connect(core, onUserChannel: setup.onUserChannel)
            self.client.value = client
            return client
        }
    }

    /// A connected client.
    func connected(maximumQoS: Int = 2, _ configure: (inout Setup) -> Void = { _ in }) throws -> GrainWireClient {
        let connecting = connecting(configure)
        connection.accept(maximumQoS: maximumQoS)
        return try connecting.value
    }

    /// Joins the room, and answers with a first snapshot.
    func join(_ client: GrainWireClient, _ first: JSON = snapshot()) throws -> Room {
        let joins = sent("sys/join").count
        let joining = start { try await client.join("counter", id: "r1") }
        deliver(first)
        reply(try untilSent("sys/join", joins + 1), joinedReply)
        return try joining.value
    }

    /// The connection drops and the next one is accepted. The client then joins its rooms again.
    func reconnected(_ properties: [String: String] = ["gw-player": "alice"], maximumQoS: Int = 2) {
        let before = connections.value.count
        connection.end()
        pass(1000)
        #expect(connections.value.count == before + 1, "the client reconnects within a second")
        connection.accept(properties, maximumQoS: maximumQoS)
    }

    // MARK: - The server

    /// What the client has published to topics ending in `path`, oldest first.
    func sent(_ path: String) -> [Published] { published.value.filter { $0.topic.hasSuffix("/\(path)") } }

    func deliver(_ message: JSON) { connection.deliver(message.data) }

    /// Delivers a message that has this many bytes.
    func deliver(_ message: JSON, bytes: Int) { connection.deliver(sized(message, bytes)) }

    func reply(_ to: Published, _ answer: JSON, room: String = roomKey) {
        deliver(["t": "$reply", "room": .string(room), "cmd": .string(to.cmd)] + answer)
    }

    /// Lets time pass until the client has published `count` messages to `path`.
    func untilSent(_ path: String, _ count: Int) throws -> Published {
        for _ in 0..<2000 where sent(path).count < count { pass(10) }
        return try #require(
            sent(path).dropFirst(count - 1).first, "the client did not publish \(path) number \(count) within 20 s")
    }

    /// Closes the client and lets go of it. Returns whether nothing else keeps it.
    func isReleased(_ core: () -> ClientCore?) -> Bool {
        client.value?.close()
        settle()
        client.value = nil
        connections.value = []
        return core() == nil
    }

    func finish() {
        if let client = client.value {
            client.close()
            settle()
            #expect(client.state == .disconnected)
        }
        #expect(time.hasNoTimers(), "a closed client leaves no timer behind")
    }
}

/// Runs a test against a scripted gateway, in time that the test controls.
func scripted(_ body: (ScriptedGateway) throws -> Void) throws {
    let gateway = ScriptedGateway()
    try body(gateway)
    gateway.finish()
}

extension Room {
    /// Records what a room shows the app: "S5" is a snapshot with value 5, "E6#2" an event with sequence number 2, "E6h9r" a
    /// replayed one at history position 9, and "S5!" a snapshot that tells of a gap.
    @discardableResult
    func watch(_ seen: Box<[String]> = Box()) -> Box<[String]> {
        onSnapshot { (view: Counter, info) in seen.add("S\(view.value)\(info.historyGap ? "!" : "")") }
        on("changed") { (data: Counter, meta) in
            let place = meta.replayed ? "" : "#\(meta.seq)"
            let position = meta.historyPosition.map { "h\($0)" } ?? ""
            seen.add("E\(data.value)\(place)\(position)\(meta.replayed ? "r" : "")")
        }
        return seen
    }
}

struct Counter: Codable, Sendable, Equatable {
    var value: Int
}
