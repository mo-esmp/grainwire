#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif
import NIOCore
import NIOHTTP1
import NIOWebSocket
import Synchronization
#if canImport(Network)
import Network
import NIOTransportServices
#else
import NIOPosix
import NIOSSL
#endif

/// Opens MQTT connections over WebSockets, with SwiftNIO.
struct MQTTTransport: Transport {
    // How `wss://` connections trust a server: as the system does.
    #if canImport(Network)
    var tls: @Sendable () -> NWProtocolTLS.Options = { NWProtocolTLS.Options() }
    #else
    var tls = TLSConfiguration.makeClientConfiguration()
    #endif

    func makeConnection(_ request: TransportRequest) -> any TransportConnection {
        MQTTConnection(self, request)
    }
}

private final class MQTTConnection: TransportConnection, MQTTHandler.Listener {
    private struct State {
        /// Nil before the connection is made, and once it is over.
        var channel: (any Channel)?
        /// Nil before the WebSocket is there, and once the connection is over.
        var handler: NIOLoopBound<MQTTHandler>?
        /// True once ``close()`` was called: nothing reaches the client any more.
        var isClosed = false
        /// How many messages wait to be sent, or for the server to acknowledge them.
        var waiting = 0
        /// How many bytes have arrived that the client has not dealt with.
        var unhandled = 0
    }

    /// How many bytes may arrive that the client has not dealt with before nothing more is read.
    private static let mostUnhandled = 256 * 1024
    /// What a message takes in memory beside its bytes, about.
    private static let messageOverhead = 256

    private let transport: MQTTTransport
    private let request: TransportRequest
    private let state = Mutex(State())

    init(_ transport: MQTTTransport, _ request: TransportRequest) {
        self.transport = transport
        self.request = request
    }

    // MARK: - What the client asks for

    @concurrent
    func open(inbox topic: String, qos: Int, accept: @escaping @Sendable (Accepted) throws -> Void) async throws -> Accepted {
        do {
            return try await logIn(inbox: topic, qos: qos, accept: accept)
        } catch {
            close()
            throw error is GrainWireError
                ? error : GrainWireError.connectFailed("Could not connect: \(error)", reasonCode: nil)
        }
    }

    private func logIn(inbox: String, qos: Int, accept: @Sendable (Accepted) throws -> Void) async throws -> Accepted {
        let strings = [
            ("clientID", request.clientID), ("username", request.username), ("token", request.password ?? ""),
            ("inbox's topic, which has the clientID in it,", inbox),
        ]
        for (name, string) in strings where string.utf8.count > MQTT.longestString {
            throw GrainWireError.connectFailed(
                "The \(name) has more than the \(MQTT.longestString) bytes that MQTT can carry.", reasonCode: nil)
        }

        let handler = try await connect()
        // If the client has closed the connection meanwhile, its channel closes, and so the login fails.
        state.withLock { if !$0.isClosed { $0.handler = handler } }
        let answer = try await handler.eventLoop.flatSubmit { [request] in
            handler.value.connect(
                clientID: request.clientID, username: request.username, password: request.password,
                keepAlive: request.keepAlive)
        }.get()
        if answer.reasonCode >= MQTT.firstRefusal { throw GrainWireError.refused("connection", answer) }
        let accepted = Accepted(
            properties: answer.userProperties.map { ($0.name, $0.value) }, maximumQoS: Int(answer.maximumQoS ?? 2))
        try accept(accepted)
        let reasonCode = try await handler.eventLoop.flatSubmit { handler.value.subscribe(to: inbox, qos: qos) }.get()
        if reasonCode >= MQTT.firstRefusal {
            throw GrainWireError.refused("subscription", ServerAnswer(reasonCode: reasonCode))
        }
        return accepted
    }

    func publish(_ topic: String, _ payload: Data, qos: Int, limit: Int, patience: Duration?) -> Bool {
        let (isTaken, handler) = state.withLock { state in
            if state.waiting >= limit { return (false, nil as NIOLoopBound<MQTTHandler>?) }
            state.waiting += 1
            return (true, state.handler)
        }
        if isTaken, let handler {
            let message = MQTTHandler.Message(
                topic: topic, payload: payload, qos: qos, deadline: patience.map { .now + $0 })
            handler.eventLoop.execute { handler.value.publish(message) }
        }
        return isTaken
    }

    func probe() async throws {
        guard let handler = state.withLock({ $0.handler }) else { throw ChannelError.ioOnClosedChannel }
        try await handler.eventLoop.flatSubmit { handler.value.ping() }.get()
    }

    func close() {
        let (channel, handler) = state.withLock { state in
            defer {
                state.isClosed = true
                state.channel = nil
                state.handler = nil
            }
            return (state.channel, state.handler)
        }
        if let handler {
            handler.eventLoop.execute { handler.value.close() }
        } else {
            channel?.close(promise: nil)
        }
    }

    // MARK: - What the handler tells

    var hasTime: Bool { state.withLock { $0.unhandled < Self.mostUnhandled } }

    func received(_ payloads: [Data]) {
        let size = payloads.reduce(0) { $0 + $1.count + Self.messageOverhead }
        let handler = state.withLock { state in
            state.unhandled += size
            return state.isClosed ? nil : state.handler
        }
        guard let handler else { return }
        request.onMessages(payloads) {
            let hasTimeAgain = self.state.withLock { state in
                let hadTime = state.unhandled < Self.mostUnhandled
                state.unhandled -= size
                return !hadTime && state.unhandled < Self.mostUnhandled
            }
            if hasTimeAgain { handler.eventLoop.execute { handler.value.resume() } }
        }
    }

    func settled() { state.withLock { $0.waiting -= 1 } }

    func ended(_ reasonCode: UInt8?) {
        let isClosed = state.withLock { state in
            state.channel = nil
            state.handler = nil
            return state.isClosed
        }
        if !isClosed { request.onClosed(reasonCode) }
    }

    // MARK: - The network

    /// Connects, and makes a WebSocket of the connection.
    private func connect() async throws -> NIOLoopBound<MQTTHandler> {
        #if canImport(Network)
        // One set of threads for all connections of the app, which the libraries share.
        var bootstrap = NIOTSConnectionBootstrap(group: .singletonNIOTSEventLoopGroup)
        if isSecure { bootstrap = bootstrap.tlsOptions(transport.tls()) }
        #else
        let bootstrap = ClientBootstrap(group: .singletonMultiThreadedEventLoopGroup)
        let tls = isSecure ? try NIOSSLContext(configuration: transport.tls) : nil
        #endif
        let webSocket = try await bootstrap
            .connectTimeout(TimeAmount(request.connectTimeout))
            .channelOption(
                .writeBufferWaterMark, value: .init(low: MQTTHandler.mostUnsent / 2, high: MQTTHandler.mostUnsent)
            )
            .connect(host: host, port: request.url.port ?? (isSecure ? 443 : 80)) { channel in
                let isClosed = self.state.withLock { state in
                    if !state.isClosed { state.channel = channel }
                    return state.isClosed
                }
                return channel.eventLoop.makeCompletedFuture {
                    if isClosed { throw ChannelError.ioOnClosedChannel }
                    #if !canImport(Network)
                    if let tls {
                        // An address is not a name to ask for. The certificate has to name it all the same.
                        let isAddress = (try? SocketAddress(ipAddress: self.host, port: 0)) != nil
                        try channel.pipeline.syncOperations.addHandler(
                            NIOSSLClientHandler(context: tls, serverHostname: isAddress ? nil : self.host))
                    }
                    #endif
                    return try self.webSocket(on: channel)
                }
            }
        return try await webSocket.get()
    }

    private func webSocket(on channel: any Channel) throws -> EventLoopFuture<NIOLoopBound<MQTTHandler>> {
        // The handler ends the connection at the length of too large a packet, once the frame is there that has it. The
        // connection ends at the length of too large a frame. GrainWire's gateway has up to 64 KiB in a frame: a part of a
        // large packet, or many small ones, which can be more than the largest packet together.
        let upgrader = NIOTypedWebSocketClientUpgrader(
            maxFrameSize: max(request.largestPacket, 65_536), enableAutomaticErrorHandling: false
        ) { channel, _ in
            channel.eventLoop.makeCompletedFuture {
                let handler = MQTTHandler(
                    largestPacket: self.request.largestPacket, listener: self, eventLoop: channel.eventLoop)
                try channel.pipeline.syncOperations.addHandler(handler)
                return NIOLoopBound(handler, eventLoop: channel.eventLoop)
            }
        }
        var path = request.url.path(percentEncoded: true)
        if path.isEmpty { path = "/" }
        if let query = request.url.query(percentEncoded: true) { path += "?\(query)" }
        let name = host.contains(":") ? "[\(host)]" : host
        let headers: HTTPHeaders = [
            "Host": request.url.port.map { "\(name):\($0)" } ?? name,
            "Content-Length": "0",
            "Sec-WebSocket-Protocol": "mqtt",
        ]
        return try channel.pipeline.syncOperations.configureUpgradableHTTPClientPipeline(
            configuration: .init(
                upgradeConfiguration: .init(
                    upgradeRequestHead: HTTPRequestHead(version: .http1_1, method: .GET, uri: path, headers: headers),
                    upgraders: [upgrader],
                    notUpgradingCompletionHandler: { channel in
                        channel.eventLoop.makeFailedFuture(
                            GrainWireError.connectFailed("There is no WebSocket for MQTT at the address.", reasonCode: nil))
                    })))
    }

    private var isSecure: Bool { request.url.scheme?.lowercased() == "wss" }

    /// The host, without the brackets of an IPv6 address.
    private var host: String {
        let host = request.url.host() ?? ""
        return host.hasPrefix("[") ? String(host.dropFirst().dropLast()) : host
    }
}

extension GrainWireError {
    /// The server refused something, for the reason it gives.
    static func refused(_ what: String, _ answer: ServerAnswer) -> Self {
        .connectFailed(
            "The server refused the \(what): \(MQTT.describe(answer.reasonCode, answer.reason)).", reasonCode: answer.reasonCode)
    }
}
