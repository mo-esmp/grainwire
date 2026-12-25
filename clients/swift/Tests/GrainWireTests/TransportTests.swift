import Foundation
import MQTTNIO
import Testing
#if os(macOS) || os(Linux)
import NIOCore
import NIOSSL
#endif
#if canImport(Security)
import Security
#endif

@testable import GrainWire

/// The MQTT library behind the client, against tests/GrainWire.TestHost: what the scripted tests take for granted.
@Suite(.serialized, .enabled(if: TestHost.isAvailable), .timeLimit(.minutes(1)))
struct TransportTests {
    @Test
    func `a network that went silent is found by resume, and its socket is closed`() async throws {
        try await live { app in
            let network = try await Network(to: app.host)
            defer { network.close() }
            let client = try await app.open("alice", url: app.host.url(port: network.port))
            let room = try await client.join("counter", id: newRoom(), create: true)
            #expect(try await room.add() == 1)

            network.loseConnections()
            let states = Box<[ClientState]>()
            client.onStateChange { states.add($0) }
            let start = ContinuousClock.now
            client.resume()
            async let inFlight = room.add()
            try await until("a new connection") { states.value.last == .connected }
            #expect(.milliseconds(2900) ... .seconds(5) ~= ContinuousClock.now - start)
            #expect(states.value == [.reconnecting, .connected])
            #expect(try await inFlight == 2)
            #expect(network.opened == 2)
            try await until("the old socket to be closed") { network.closed == 1 }
        }
    }

    private func request(
        _ url: URL,
        password: String? = nil,
        onClosed: @escaping @Sendable (UInt8?) -> Void = { _ in }
    ) -> TransportRequest {
        TransportRequest(
            url: url, clientID: newID(), username: "alice", password: password, keepAlive: .seconds(60),
            connectTimeout: .seconds(5), largestPacket: 1_048_576, onMessage: { _ in }, onClosed: onClosed)
    }

    private func open(_ connection: any TransportConnection, _ request: TransportRequest) async throws -> Accepted {
        try await connection.open(inbox: Wire.inboxTopic(request.clientID), qos: 0) { _ in }
    }

    @Test
    func `the reason the server gives for closing arrives, once`() async throws {
        try await live { app in
            let closed = Box<[UInt8?]>()
            let request = request(app.host.url, password: "expires-in-ms:700") { closed.add($0) }
            let connection = MQTTNIOTransport().makeConnection(request)
            let accepted = try await open(connection, request)
            #expect(accepted.properties.filter { $0.name == "gw-protocol" }.map(\.value) == ["1"])
            #expect(accepted.properties.filter { $0.name == "gw-player" }.map(\.value) == ["alice"])
            #expect(accepted.maximumQoS == 2)
            try await connection.probe()
            #expect(closed.value.isEmpty)
            try await until("the connection to end") { !closed.value.isEmpty }
            try await Task.sleep(for: .milliseconds(200))
            #expect(closed.value == [0xa0])
            await #expect(throws: (any Error).self) { try await connection.probe() }
        }
    }

    @Test
    func `a connection that is closed says nothing more, also when it was still being made`() async throws {
        try await live { app in
            let closed = Box<[UInt8?]>()
            let first = request(app.host.url) { closed.add($0) }
            let connection = MQTTNIOTransport().makeConnection(first)
            _ = try await open(connection, first)
            connection.close()
            _ = connection.publish("rooms/counter/x/cmd/add", Data(), qos: 1, limit: 1)  // goes nowhere, and does no harm

            await withTaskGroup { group in
                for wait in 0..<20 {
                    let request = request(app.host.url) { closed.add($0) }
                    let attempt = MQTTNIOTransport().makeConnection(request)
                    group.addTask { _ = try? await open(attempt, request) }
                    try? await Task.sleep(for: .milliseconds(wait))
                    attempt.close()
                }
            }
            try await Task.sleep(for: .milliseconds(500))
            #expect(closed.value.isEmpty)
        }
    }

    @Test
    func `the query of the address reaches the server, and a subscription the server refuses fails`() async throws {
        try await live { app in
            // Asked for in the address, as a client of a later protocol version would.
            let query = request(app.host.url.appending(queryItems: [URLQueryItem(name: "gw-format", value: "msgpack")]))
            let connection = MQTTNIOTransport().makeConnection(query)
            let accepted = try await open(connection, query)
            #expect(accepted.properties.filter { $0.name == "gw-format" }.map(\.value) == ["msgpack"])
            connection.close()

            let refused = MQTTNIOTransport().makeConnection(request(app.host.url))
            let error = await #expect(throws: GrainWireError.self) {
                try await refused.open(inbox: "clients/somebody-else/inbox", qos: 0) { _ in }
            }
            guard case .connectFailed(let message, _) = error else { return #expect(Bool(false), "\(String(describing: error))") }
            #expect(message.hasPrefix("The server refused the subscription"))
        }
    }

    @Test
    func `what the client says of a server's welcome ends the connection`() async throws {
        try await live { app in
            let connection = MQTTNIOTransport().makeConnection(request(app.host.url))
            await #expect(throws: GrainWireError.connectFailed("no", reasonCode: nil)) {
                try await connection.open(inbox: "x", qos: 0) { _ in throw GrainWireError.connectFailed("no", reasonCode: nil) }
            }
        }
    }

    @Test(arguments: [1, 2])
    func `C36 a leave and the join right behind it reach the server in that order`(qos: Int) async throws {
        try await live { app in
            let replies = Box<[String: String]>([:])
            var request = request(app.host.url)
            request.onMessage = { message in
                guard let json = try? JSON(message), let cmd = json["cmd"]?.string else { return }
                replies.change { $0[cmd] = json["code"]?.string ?? json["status"]?.string ?? "" }
            }
            let connection = MQTTNIOTransport().makeConnection(request)
            _ = try await open(connection, request)
            defer { connection.close() }
            let room = newRoom()
            func send(_ path: String, _ cmd: String) {
                let body: JSON = ["cmd": .string(cmd), "create": true, "d": ["amount": 1]]
                #expect(connection.publish("rooms/counter/\(room)/\(path)", body.data, qos: qos, limit: 1000))
            }
            send("sys/join", "join0")
            for round in 1...50 {
                send("sys/leave", "leave\(round)")
                send("sys/join", "join\(round)")
                send("cmd/add", "add\(round)")
                try await until("the replies of round \(round)") { replies.value.count == 1 + 3 * round }
                #expect(replies.value["add\(round)"] == "ok")
            }
        }
    }

    @Test
    func `a connection that stands still takes so many messages and no more, and sends all it took`() async throws {
        try await live { app in
            let network = try await Network(to: app.host)
            defer { network.close() }
            let closed = Box<[UInt8?]>()
            let request = request(app.host.url(port: network.port)) { closed.add($0) }
            let connection = MQTTNIOTransport().makeConnection(request)
            _ = try await open(connection, request)
            defer { connection.close() }
            func publish(limit: Int) -> Bool {
                connection.publish("rooms/counter/x/sys/leave", Data(#"{"cmd":"c"}"#.utf8), qos: 1, limit: limit)
            }

            network.flow(false)
            try await Task.sleep(for: .milliseconds(100))
            #expect((0..<100).allSatisfy { _ in publish(limit: 100) })
            #expect(!publish(limit: 100))
            try await Task.sleep(for: .milliseconds(300))
            #expect(!publish(limit: 100))
            // Those with a higher limit still have places.
            #expect(publish(limit: 200))

            // It takes one with a limit of 1 only when the server has acknowledged all of the others.
            network.flow(true)
            try await until("every message to be acknowledged") { publish(limit: 1) }
            #expect(closed.value.isEmpty)
            try await connection.probe()
        }
    }

    @Test
    func `messages are sent in order, and large ones arrive whole`() async throws {
        try await live { app in
            let room = try await app.open("alice").join("counter", id: newRoom(), create: true)
            let seen = Seen(room)
            for number in 1...500 {
                try await room.send("say", Said(text: "\(number)"))
                // The server drops commands of a client that has too many under way.
                if number.isMultiple(of: 20) { try await room.request("typing") }
            }
            try await until("every message") { seen.said.value.count == 500 }
            #expect(seen.said.value == (1...500).map(String.init))

            let large = String(repeating: "abcdefgh", count: 5000)
            try await room.say(large)
            try await until("the large one") { seen.said.value.count == 501 }
            #expect(seen.said.value.last == large)
        }
    }

    // MARK: - The largest message

    /// A message of this many bytes in all, for the inbox of the client "c1", at QoS 1 with packet id 9.
    private func message(_ size: Int) -> [UInt8] {
        let length = size - 4
        let header = [0x32, length & 0x7f | 0x80, length >> 7 & 0x7f | 0x80, length >> 14, 0, 16].map(UInt8.init)
        let start = header + "clients/c1/inbox".utf8 + [0, 9, 0]
        return start + [UInt8](repeating: 0, count: size - start.count)
    }

    /// Accepts a connection and its subscription to the inbox. Messages name their topic, and not the subscription's id.
    private func accept(_ connection: PlayedConnection) async throws {
        connection.send([0x20, 5, 0, 0, 2, 0x29, 0])
        try await until("the subscription") { connection.packets.count > 1 }
        connection.send([0x90, 4] + connection.packets[1][2...3] + [0, 0])
    }

    @Test
    func `C42 the largest message is announced, and a larger one ends the connection as soon as its length is there`()
        async throws
    {
        let server = try await PlayedServer()
        defer { server.close() }
        var options = GrainWireOptions()
        options.clientID = "c1"
        options.reconnectDelay = .milliseconds(10)
        options.maxIncomingMessageBytes = 20_000
        async let connecting = GrainWireClient.connect(url: server.url, options: options)
        let first = try await server.connection(1)
        // The Maximum Packet Size property of the CONNECT.
        #expect(first.packets[0].contains([0x27, 0, 0, 0x4e, 0x20]))
        try await accept(first)
        let client = try await connecting
        defer { client.close() }
        let states = Box<[ClientState]>()
        client.onStateChange { states.add($0) }

        // One of exactly that size, which the client acknowledges.
        first.send(message(20_000))
        try await until("the acknowledgement") { first.packets.contains { $0[0] == 0x40 && $0[3] == 9 } }
        #expect(states.value.isEmpty)

        // Of a larger one only the start arrives.
        first.send(Array(message(20_001).prefix(10)), of: 20_001)
        let second = try await server.connection(2)
        try await accept(second)
        try await until("the new connection") { states.value.count == 2 }
        #expect(states.value == [.reconnecting, .connected])
        try await until("the end of the first connection") { first.ended }

        // One that comes in several frames ends the connection too, once it is there.
        let parts = message(30_000)
        second.send(Array(parts.prefix(15_000)))
        second.send(Array(parts.dropFirst(15_000)))
        try await accept(try await server.connection(3))
        try await until("the next connection") { states.value.count == 4 }
    }

    @Test
    func `C42 a server that goes over the largest message at once cannot be connected to`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        var options = GrainWireOptions()
        options.maxIncomingMessageBytes = 20_000
        async let connecting = GrainWireClient.connect(url: server.url, options: options)
        try await server.connection(1).send(Array(message(20_001).prefix(10)), of: 20_001)
        do {
            _ = try await connecting
            Issue.record("it connected")
        } catch GrainWireError.connectFailed {}
    }

    // MARK: - TLS

    #if os(macOS) || os(Linux)
    /// Connects over TLS to the server behind a certificate for `localhost`.
    private func connect(to host: String, trusted: Bool) async throws {
        try await live { app in
            let certificate = try Certificate()
            defer { certificate.delete() }
            // The test server itself does not speak TLS.
            let tls = try certificate.server()
            let network = try await Network(to: app.host) { client in
                try client.pipeline.syncOperations.addHandler(NIOSSLServerHandler(context: tls))
            }
            defer { network.close() }
            var transport = MQTTNIOTransport()
            if trusted { transport.tls = try certificate.trust() }
            let url = try #require(URL(string: "wss://\(host):\(network.port)/mqtt"))
            let settings = try Settings(url: url, token: nil, options: GrainWireOptions())
            let core = ClientCore(settings: settings, transport: transport, lane: QueueLane())
            let client = try await GrainWireClient.connect(core)
            defer { client.close() }
            let room = try await client.join("counter", id: newRoom(), create: true)
            #expect(try await room.add(2) == 2)
        }
    }

    @Test
    func `connects over TLS to a host whose certificate is trusted`() async throws {
        try await connect(to: "localhost", trusted: true)
    }

    @Test
    func `refuses a certificate that nobody it trusts has signed`() async throws {
        await #expect(throws: GrainWireError.self) { try await connect(to: "localhost", trusted: false) }
    }

    @Test
    func `refuses a trusted certificate that is for another host`() async throws {
        await #expect(throws: GrainWireError.self) { try await connect(to: "127.0.0.1", trusted: true) }
    }
    #endif
}

#if os(macOS) || os(Linux)
/// A certificate for the host name `localhost`, made for one test.
private struct Certificate {
    private let directory: URL
    private var certificate: String { directory.appending(path: "certificate.pem").path() }
    private var key: String { directory.appending(path: "key.pem").path() }

    init() throws {
        directory = FileManager.default.temporaryDirectory.appending(path: "grainwire-\(newID())")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let openssl = try run(
            "openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-days", "2",
            "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost", "-addext", "extendedKeyUsage=serverAuth",
            "-keyout", key, "-out", certificate)
        openssl.waitUntilExit()
        try #require(openssl.terminationStatus == 0, "openssl could not make a certificate")
    }

    func delete() { try? FileManager.default.removeItem(at: directory) }

    func server() throws -> NIOSSLContext {
        try NIOSSLContext(
            configuration: .makeServerConfiguration(
                certificateChain: NIOSSLCertificate.fromPEMFile(certificate).map { .certificate($0) },
                privateKey: .privateKey(NIOSSLPrivateKey(file: key, format: .pem))))
    }

    /// The settings of a client that trusts this certificate only.
    func trust() throws -> MQTTNIOTransport.TLS {
        #if canImport(Network)
        let roots = try NIOSSLCertificate.fromPEMFile(certificate).compactMap {
            SecCertificateCreateWithData(nil, Data(try $0.toDERBytes()) as CFData)
        }
        return .ts(TSTLSConfiguration(trustRoots: roots))
        #else
        var configuration = TLSConfiguration.makeClientConfiguration()
        configuration.trustRoots = .file(certificate)
        return .niossl(configuration)
        #endif
    }
}
#endif
