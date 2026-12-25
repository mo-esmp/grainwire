import Foundation
import NIOCore
import NIOPosix
import Testing
#if os(macOS) || os(Linux)
import NIOSSL
#endif
#if canImport(Network)
import Network
import Security
#endif

@testable import GrainWire

/// The client's connections, against tests/GrainWire.TestHost: what the scripted tests take for granted.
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
            connectTimeout: .seconds(5), largestPacket: 1_048_576, onMessages: { _, handled in handled() }, onClosed: onClosed)
    }

    private func open(_ connection: any TransportConnection, _ request: TransportRequest) async throws -> Accepted {
        try await connection.open(inbox: Wire.inboxTopic(request.clientID), qos: 0) { _ in }
    }

    @Test
    func `the reason the server gives for closing arrives, once`() async throws {
        try await live { app in
            let closed = Box<[UInt8?]>()
            let request = request(app.host.url, password: "expires-in-ms:700") { closed.add($0) }
            let connection = MQTTTransport().makeConnection(request)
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
            let connection = MQTTTransport().makeConnection(first)
            _ = try await open(connection, first)
            connection.close()
            // Goes nowhere, and does no harm.
            _ = connection.publish("rooms/counter/x/cmd/add", Data(), qos: 1, limit: 1, patience: nil)

            await withTaskGroup { group in
                for wait in 0..<20 {
                    let request = request(app.host.url) { closed.add($0) }
                    let attempt = MQTTTransport().makeConnection(request)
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
            let connection = MQTTTransport().makeConnection(query)
            let accepted = try await open(connection, query)
            #expect(accepted.properties.filter { $0.name == "gw-format" }.map(\.value) == ["msgpack"])
            connection.close()

            let refused = MQTTTransport().makeConnection(request(app.host.url))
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
            let connection = MQTTTransport().makeConnection(request(app.host.url))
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
            request.onMessages = { messages, handled in
                for message in messages {
                    guard let json = try? JSON(message), let cmd = json["cmd"]?.string else { continue }
                    replies.change { $0[cmd] = json["code"]?.string ?? json["status"]?.string ?? "" }
                }
                handled()
            }
            let connection = MQTTTransport().makeConnection(request)
            _ = try await open(connection, request)
            defer { connection.close() }
            let room = newRoom()
            func send(_ path: String, _ cmd: String) {
                let body: JSON = ["cmd": .string(cmd), "create": true, "d": ["amount": 1]]
                #expect(connection.publish("rooms/counter/\(room)/\(path)", body.data, qos: qos, limit: 1000, patience: nil))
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
            let connection = MQTTTransport().makeConnection(request)
            _ = try await open(connection, request)
            defer { connection.close() }
            func publish(limit: Int) -> Bool {
                connection.publish("rooms/counter/x/sys/leave", Data(#"{"cmd":"c"}"#.utf8), qos: 1, limit: limit, patience: nil)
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
        options.maxIncomingMessageBytes = 70_000
        async let connecting = GrainWireClient.connect(url: server.url, options: options)
        let first = try await server.connection(1)
        // The Maximum Packet Size property of the CONNECT.
        #expect(first.packets[0].contains([0x27, 0, 1, 0x11, 0x70]))
        try await accept(first)
        let client = try await connecting
        defer { client.close() }
        let states = Box<[ClientState]>()
        client.onStateChange { states.add($0) }

        // One of exactly that size, which the client acknowledges.
        first.send(message(70_000))
        try await until("the acknowledgement") { first.packets.contains { $0[0] == 0x40 && $0[3] == 9 } }
        #expect(states.value.isEmpty)

        // Of a larger one only the start arrives.
        first.send(Array(message(70_001).prefix(10)), of: 70_001)
        let second = try await server.connection(2)
        try await accept(second)
        try await until("the new connection") { states.value.count == 2 }
        #expect(states.value == [.reconnecting, .connected])
        try await until("the end of the first connection") { first.ended }

        // Nor does one that comes in small frames get further.
        second.send(Array(message(70_001).prefix(2)), first: 0x02)
        second.send(Array(message(70_001).dropFirst(2).prefix(2)), first: 0x00)
        try await accept(try await server.connection(3))
        try await until("the end of the second connection") { second.ended }
        try await until("the next connection") { states.value.count == 4 }
    }

    @Test
    func `C42 a server that goes over the largest message at once cannot be connected to`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        var options = GrainWireOptions()
        options.maxIncomingMessageBytes = 70_000
        async let connecting = GrainWireClient.connect(url: server.url, options: options)
        try await server.connection(1).send(Array(message(70_001).prefix(10)), of: 70_001)
        do {
            _ = try await connecting
            Issue.record("it connected")
        } catch GrainWireError.connectFailed {}
    }

    // MARK: - A server that the test plays

    @Test
    func `the client reads on for as long as it deals with what arrives`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        async let connecting = GrainWireClient.connect(url: server.url)
        let peer = try await server.connection(1)
        try await accept(peer)
        let client = try await connecting
        defer { client.close() }

        // Four times as much as the connection takes in without a word from the client.
        let count = 1_048_576 / 40_000
        for _ in 0..<count { peer.send(message(40_000)) }
        try await until("the acknowledgements") { peer.packets.filter { $0[0] == 0x40 }.count == count }
    }

    /// A connection to a played server, open.
    private func opened(
        _ server: PlayedServer, _ request: TransportRequest
    ) async throws -> (any TransportConnection, PlayedConnection) {
        let connection = MQTTTransport().makeConnection(request)
        async let opening = connection.open(inbox: "clients/c1/inbox", qos: 0) { _ in }
        let peer = try await server.connection(1)
        try await accept(peer)
        _ = try await opening
        return (connection, peer)
    }

    @Test
    func `a client that is busy is not sent more than it can keep, and gets all of it later`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        let arrived = Box<[Int]>()
        let handled = Box<[@Sendable () -> Void]>()
        let isBusy = Box(true)
        var request = request(server.url)
        request.onMessages = { payloads, done in
            for payload in payloads { arrived.add(Int(payload.first ?? 0) << 8 | Int(payload.dropFirst().first ?? 0)) }
            if isBusy.value { handled.add(done) } else { done() }
        }
        let (connection, peer) = try await opened(server, request)
        defer { connection.close() }

        // 40 MB in all, which is more than the network in between holds.
        for number in 0..<1000 {
            var message = message(40_000)
            message.replaceSubrange(25..<27, with: [UInt8(number >> 8), UInt8(number & 0xff)])
            peer.send(message)
        }
        try await until("the first ones") { !arrived.value.isEmpty }
        var count = -1
        while count != arrived.value.count {
            count = arrived.value.count
            try await Task.sleep(for: .milliseconds(300))
        }
        // 256 KB, and what is read at once.
        #expect(count < 40)

        isBusy.value = false
        for done in handled.value { done() }
        try await until("the others") { arrived.value.count == 1000 }
        #expect(arrived.value == Array(0..<1000))
    }

    @Test
    func `many small packets in one frame may be more than the largest packet`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        var small = request(server.url)
        small.largestPacket = 4096
        let (connection, peer) = try await opened(server, small)
        defer { connection.close() }
        peer.send(Array(repeatElement([0x40, 2, 0, 1] as [UInt8], count: 16_383).joined()))
        peer.send([1], first: 0x89)
        try await until("the answer to the ping") { peer.pongs == [[1]] }
        #expect(!peer.ended)
    }

    @Test
    func `a WebSocket ping is answered, and the connection goes on`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        let (connection, peer) = try await opened(server, request(server.url))
        peer.send([1, 2, 3], first: 0x89)
        try await until("the answer") { peer.pongs == [[1, 2, 3]] }

        async let probe: Void = connection.probe()
        try await until("the ping") { peer.packets.last == [0xc0, 0] }
        peer.send([0xd0, 0])
        try await probe

        // The server gets the goodbye, and the connection ends although it does nothing about it.
        connection.close()
        try await until("the end") { peer.ended }
        #expect(peer.packets.last == [0xe0, 0])
    }

    @Test
    func `closing sends what was given to the connection before`() async throws {
        let server = try await PlayedServer()
        defer { server.close() }
        let (connection, peer) = try await opened(server, request(server.url))
        for _ in 0..<500 { #expect(connection.publish("t", Data(count: 50), qos: 1, limit: 1000, patience: nil)) }
        connection.close()
        try await until("the goodbye") { peer.packets.last == [0xe0, 0] }
        #expect(peer.packets.count == 2 + 500 + 1)
    }

    @Test
    func `a server that is not there or speaks something else is a connect error`() async throws {
        try await live { app in
            // The test server speaks HTTP at any other path.
            let page = try #require(URL(string: "ws://127.0.0.1:\(app.host.port)/health"))
            let nobody = try #require(URL(string: "ws://127.0.0.1:1/mqtt"))
            for (url, start) in [(page, "There is no WebSocket for MQTT at the address."), (nobody, "Could not connect: ")] {
                let error = await #expect(throws: GrainWireError.self) {
                    try await open(MQTTTransport().makeConnection(request(url)), request(url))
                }
                guard case .connectFailed(let message, nil) = error else {
                    return #expect(Bool(false), "\(String(describing: error))")
                }
                #expect(message.hasPrefix(start))
            }
        }
    }

    @Test
    func `closing a connection that is being made ends it`() async throws {
        // It takes connections, and never says anything.
        let peers = Box<[any Channel]>()
        let server = try await ServerBootstrap(group: .singletonMultiThreadedEventLoopGroup)
            .childChannelInitializer { channel in
                peers.add(channel)
                return channel.eventLoop.makeSucceededVoidFuture()
            }
            .bind(host: "127.0.0.1", port: 0).get()
        defer { server.close(promise: nil) }

        let port = try #require(server.localAddress?.port)
        let request = request(try #require(URL(string: "ws://127.0.0.1:\(port)/mqtt")))
        let connection = MQTTTransport().makeConnection(request)
        async let opening = #expect(throws: GrainWireError.self) { try await open(connection, request) }
        try await until("the connection") { !peers.value.isEmpty }
        #expect(peers.value[0].isActive)
        connection.close()
        _ = await opening
        try await until("the end of the connection") { !peers.value[0].isActive }
    }

    @Test
    func `a token that MQTT cannot carry is a connect error`() async throws {
        let long = request(URL(string: "ws://127.0.0.1:1/mqtt")!, password: String(repeating: "x", count: 65_536))
        await #expect(
            throws: GrainWireError.connectFailed(
                "The token has more than the 65535 bytes that MQTT can carry.", reasonCode: nil)
        ) { try await open(MQTTTransport().makeConnection(long), long) }

        // The longest name for which the topic of the inbox is too long, although the name itself is not.
        var named = request(URL(string: "ws://127.0.0.1:1/mqtt")!)
        named.clientID = String(repeating: "x", count: 65_535)
        await #expect(
            throws: GrainWireError.connectFailed(
                "The inbox's topic, which has the clientID in it, has more than the 65535 bytes that MQTT can carry.",
                reasonCode: nil)
        ) { try await open(MQTTTransport().makeConnection(named), named) }
    }

    // MARK: - TLS

    #if os(macOS) || os(Linux)
    /// Connects over TLS to the server behind a certificate for `name`.
    private func connect(to host: String, certified name: String = "DNS:localhost", trusted: Bool) async throws {
        try await live { app in
            let certificate = try Certificate(name)
            defer { certificate.delete() }
            // The test server itself does not speak TLS.
            let tls = try certificate.server()
            let network = try await Network(to: app.host) { client in
                try client.pipeline.syncOperations.addHandler(NIOSSLServerHandler(context: tls))
            }
            defer { network.close() }
            var transport = MQTTTransport()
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
    func `connects over TLS to an address that the certificate names`() async throws {
        try await connect(to: "127.0.0.1", certified: "IP:127.0.0.1", trusted: true)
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
/// A certificate for one host, made for one test.
private struct Certificate {
    private let directory: URL
    private var certificate: String { directory.appending(path: "certificate.pem").path() }
    private var key: String { directory.appending(path: "key.pem").path() }

    init(_ name: String) throws {
        directory = FileManager.default.temporaryDirectory.appending(path: "grainwire-\(newID())")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let openssl = try run(
            "openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-days", "2",
            "-subj", "/CN=localhost", "-addext", "subjectAltName=\(name)", "-addext", "extendedKeyUsage=serverAuth",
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
    #if canImport(Network)
    func trust() throws -> @Sendable () -> NWProtocolTLS.Options {
        let roots = try NIOSSLCertificate.fromPEMFile(certificate).map { Data(try $0.toDERBytes()) }
        return {
            let options = NWProtocolTLS.Options()
            sec_protocol_options_set_verify_block(
                options.securityProtocolOptions,
                { _, trust, complete in
                    let trust = sec_trust_copy_ref(trust).takeRetainedValue()
                    let anchors = roots.compactMap { SecCertificateCreateWithData(nil, $0 as CFData) }
                    SecTrustSetAnchorCertificates(trust, anchors as CFArray)
                    complete(SecTrustEvaluateWithError(trust, nil))
                },
                .global())
            return options
        }
    }
    #else
    func trust() throws -> TLSConfiguration {
        var configuration = TLSConfiguration.makeClientConfiguration()
        configuration.trustRoots = .file(certificate)
        return configuration
    }
    #endif
}
#endif
