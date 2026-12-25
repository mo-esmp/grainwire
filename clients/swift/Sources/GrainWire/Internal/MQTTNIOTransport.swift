#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif
import Logging
import MQTTNIO
import NIOCore
import Synchronization
#if canImport(Network)
import NIOTransportServices
#else
import NIOPosix
import NIOSSL
#endif

/// Opens connections with mqtt-nio.
struct MQTTNIOTransport: Transport {
    typealias TLS = MQTTConnectionConfiguration.Transport.TLS.Configuration

    /// How `wss://` connections trust a server: as the system does.
    var tls: TLS = {
        #if canImport(Network)
        .ts(TSTLSConfiguration())
        #else
        .niossl(.makeClientConfiguration())
        #endif
    }()

    func makeConnection(_ request: TransportRequest) -> any TransportConnection {
        MQTTNIOConnection(request, tls)
    }
}

private final class MQTTNIOConnection: TransportConnection {
    fileprivate struct Message: Sendable {
        var topic: String
        var payload: Data
        var qos: MQTTQoS
    }

    private struct State {
        /// Waits for the connection to be open; nil when it is, or has ended.
        var opening: CheckedContinuation<Accepted, any Error>?
        var isOpen = false
        /// True once `close()` was called: nothing reaches the client any more.
        var isClosed = false
        /// How many messages wait to be sent, or for the server to acknowledge them.
        var waiting = 0
        /// The task that runs the connection.
        var task: Task<Void, Never>?
        var connection: MQTTConnection?
    }

    /// How long an answer of the server may take before the library gives the connection up. For the login it is the client's
    /// own connect timeout that counts.
    private static let timeout = Duration.seconds(15)

    /// The library's log tells of every message and names the password. What an app has to know, it learns from the client.
    private static let logger = Logger(label: "dev.grainwire.mqtt") { _ in SwiftLogNoOpLogHandler() }

    private let request: TransportRequest
    private let tls: MQTTNIOTransport.TLS
    private let state = Mutex(State())
    private let outgoing: AsyncStream<Message>
    private let outgoingContinuation: AsyncStream<Message>.Continuation

    init(_ request: TransportRequest, _ tls: MQTTNIOTransport.TLS) {
        self.request = request
        self.tls = tls
        (outgoing, outgoingContinuation) = AsyncStream.makeStream()
    }

    func open(inbox topic: String, qos: Int, accept: @escaping @Sendable (Accepted) throws -> Void) async throws -> Accepted {
        try await withCheckedThrowingContinuation { continuation in
            let isClosed = state.withLock { state in
                if state.isClosed { return true }
                state.opening = continuation
                state.task = Task {
                    do {
                        try await self.run(inbox: topic, qos: MQTTQoS(rawValue: UInt8(qos)) ?? .atMostOnce, accept: accept)
                        self.ended(MQTTError.connectionClosed)
                    } catch {
                        self.ended(error)
                    }
                }
                return false
            }
            if isClosed { continuation.resume(throwing: connectError(MQTTError.connectionClosed)) }
        }
    }

    func publish(_ topic: String, _ payload: Data, qos: Int, limit: Int) -> Bool {
        let isTaken = state.withLock { state in
            if state.waiting >= limit { return false }
            state.waiting += 1
            return true
        }
        if !isTaken { return false }
        outgoingContinuation.yield(Message(topic: topic, payload: payload, qos: MQTTQoS(rawValue: UInt8(qos)) ?? .atLeastOnce))
        return true
    }

    func probe() async throws {
        guard let connection = state.withLock({ $0.isClosed ? nil : $0.connection }) else { throw MQTTError.connectionClosed }
        try await connection.ping()
    }

    func close() {
        let (opening, task, connection) = state.withLock { state in
            defer {
                state.isClosed = true
                state.opening = nil
                state.task = nil
                state.connection = nil
            }
            return (state.opening, state.task, state.connection)
        }
        outgoingContinuation.finish()
        // The library ends a connection by itself once `run` is over. Asked to close, it says goodbye to the server first.
        if let connection { connection.close() } else { task?.cancel() }
        opening?.resume(throwing: connectError(MQTTError.connectionClosed))
    }

    /// Makes the connection, and returns when it has ended.
    private func run(inbox: String, qos: MQTTQoS, accept: @Sendable (Accepted) throws -> Void) async throws {
        try await MQTTConnection.withConnection(
            address: .hostname(host, port: request.url.port ?? (isSecure ? 443 : 80)),
            configuration: configuration,
            identifier: request.clientID,
            eventLoop: Self.eventLoop,
            logger: Self.logger
        ) { connection in
            let accepted = Accepted(await connection.connackProperties)
            try accept(accepted)
            let isClosed = state.withLock { state in
                if !state.isClosed { state.connection = connection }
                return state.isClosed
            }
            if isClosed { return }

            try await connection.v5.subscribe(to: [MQTTSubscribeInfoV5(topicFilter: inbox, qos: qos)]) { messages in
                if case .v5_0(let answer) = messages.suback, let reason = answer.reasons.first, reason.rawValue >= 0x80 {
                    throw GrainWireError.connectFailed(
                        "The server refused the subscription (\(reason)).", reasonCode: reason.rawValue)
                }
                let sending = Task { await connection.publish(all: outgoing) { self.state.withLock { $0.waiting -= 1 } } }
                defer { sending.cancel() }
                opened(accepted)
                for try await message in messages {
                    if state.withLock({ $0.isClosed }) { return }
                    if message.payload.readableBytes > request.largestPacket {
                        // It came in several frames, none of them too large. The library waits for an answer of the server
                        // before it is done with the connection; the client does not.
                        connection.close()
                        return ended(MQTTError.packetTooLarge)
                    }
                    request.onMessage(Data(message.payload.readableBytesView))
                }
            }
        }
    }

    private func opened(_ accepted: Accepted) {
        let opening = state.withLock { state in
            defer { state.opening = nil }
            state.isOpen = !state.isClosed
            return state.opening
        }
        opening?.resume(returning: accepted)
    }

    private func ended(_ error: any Error) {
        let (opening, wasOpen) = state.withLock { state in
            defer {
                state.opening = nil
                state.isOpen = false
                state.task = nil
                state.connection = nil
            }
            return (state.opening, state.isOpen && !state.isClosed)
        }
        outgoingContinuation.finish()
        opening?.resume(throwing: connectError(error))
        if wasOpen {
            let reason: UInt8? = if case MQTTError.serverDisconnection(let answer) = error { answer.reason.rawValue } else { nil }
            request.onClosed(reason)
        }
    }

    // MARK: - Settings of the library

    private var isSecure: Bool { request.url.scheme?.lowercased() == "wss" }

    /// The host, without the brackets of an IPv6 address.
    private var host: String {
        let host = request.url.host() ?? ""
        return host.hasPrefix("[") ? String(host.dropFirst().dropLast()) : host
    }

    private var configuration: MQTTConnectionConfiguration {
        var path = request.url.path(percentEncoded: true)
        if path.isEmpty { path = "/" }
        if let query = request.url.query(percentEncoded: true) { path += "?\(query)" }
        // GrainWire's gateway sends each packet in a frame of its own. The library ends the connection when the length of a
        // larger one arrives. It has no limit for a packet in several frames, which is looked at once it is there.
        let webSocket = MQTTConnectionConfiguration.Transport.WebSocketConfiguration(
            urlPath: path, maxFrameSize: request.largestPacket)
        return MQTTConnectionConfiguration(
            versionConfiguration: .v5_0(connectProperties: [.maximumPacketSize(UInt32(request.largestPacket))]),
            keepAliveInterval: request.keepAlive,
            connectTimeout: request.connectTimeout,
            timeout: Self.timeout,
            userName: request.username,
            password: request.password,
            transport: .webSocket(webSocket, tls: isSecure ? .enable(tls, tlsServerName: nil) : .disable))
    }

    // One set of threads for all connections of the app, which the libraries share.
    #if canImport(Network)
    private static var eventLoop: any EventLoop { NIOTSEventLoopGroup.singleton.any() }
    #else
    private static var eventLoop: any EventLoop { MultiThreadedEventLoopGroup.singleton.any() }
    #endif
}

extension MQTTConnection {
    /// Publishes the messages in order, without waiting for the server's answer to one before the next is sent. A message
    /// that cannot be sent is lost: the client sends what matters again.
    ///
    /// - Parameter over: Called for each message once it is acknowledged or lost.
    fileprivate func publish(
        all messages: AsyncStream<MQTTNIOConnection.Message>, over: @escaping @Sendable () -> Void
    ) async {
        for await message in messages {
            // One at a time, because tasks may start in any order: a join must not overtake the leave before it. This loop and
            // the task share the actor, so the loop goes on only when the task waits for the first time, for the server's answer.
            // Its message is written by then.
            await withCheckedContinuation { started in
                Task {
                    started.resume()
                    try? await self.publish(
                        to: message.topic, payload: ByteBuffer(bytes: message.payload), qos: message.qos)
                    over()
                }
            }
        }
    }
}

extension Accepted {
    fileprivate init(_ properties: MQTTProperties) {
        self.init(properties: [], maximumQoS: 2)
        for property in properties {
            switch property {
            case .userProperty(let name, let value): self.properties.append((name, value))
            case .maximumQoS(let qos): maximumQoS = Int(qos.rawValue)
            default: break
            }
        }
    }
}

private func connectError(_ error: any Error) -> any Error {
    switch error {
    case is GrainWireError: return error
    case MQTTError.reasonError(let answer), MQTTError.serverDisconnection(let answer):
        var message = "The server refused the connection (\(answer.reason))"
        for case .reasonString(let reason) in answer.properties { message += ": \(reason)" }
        return GrainWireError.connectFailed(message + ".", reasonCode: answer.reason.rawValue)
    default:
        return GrainWireError.connectFailed("Could not connect: \(error)", reasonCode: nil)
    }
}
