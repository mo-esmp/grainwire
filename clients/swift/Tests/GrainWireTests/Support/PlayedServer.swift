import Foundation
import NIOCore
import NIOHTTP1
import NIOPosix
import NIOWebSocket

/// A server that the test plays itself: the client's connections, as MQTT packets over WebSockets. It never ends a connection
/// that the client ends: the client must do without its help.
final class PlayedServer: Sendable {
    private let listener: any Channel
    private let connections: Box<[PlayedConnection]>

    var url: URL { URL(string: "ws://127.0.0.1:\(listener.localAddress?.port ?? 0)/mqtt")! }

    init() async throws {
        let connections = Box<[PlayedConnection]>()
        self.connections = connections
        listener = try await ServerBootstrap(group: .singletonMultiThreadedEventLoopGroup)
            .childChannelOption(.allowRemoteHalfClosure, value: true)
            .childChannelInitializer { channel in
                let connection = PlayedConnection(channel)
                let upgrader = NIOWebSocketServerUpgrader(
                    shouldUpgrade: { channel, _ in channel.eventLoop.makeSucceededFuture(["Sec-WebSocket-Protocol": "mqtt"]) },
                    upgradePipelineHandler: { channel, _ in
                        channel.eventLoop.makeCompletedFuture {
                            try channel.pipeline.syncOperations.addHandler(Packets(connection))
                            connections.add(connection)
                        }
                    })
                return channel.eventLoop.makeCompletedFuture {
                    let pipeline = channel.pipeline.syncOperations
                    try pipeline.addHandler(Network(), name: PlayedConnection.network)
                    try pipeline.configureHTTPServerPipeline(withServerUpgrade: ([upgrader], { _ in }))
                }
            }
            .bind(host: "127.0.0.1", port: 0).get()
    }

    /// The connection with this number, once it has sent its CONNECT.
    func connection(_ number: Int) async throws -> PlayedConnection {
        try await until("connection \(number)") {
            connections.value.count >= number && !connections.value[number - 1].packets.isEmpty
        }
        return connections.value[number - 1]
    }

    func close() {
        listener.close(promise: nil)
        for connection in connections.value { connection.close() }
    }

    /// The end of a connection's pipeline that is nearest to the network.
    private final class Network: ChannelOutboundHandler {
        typealias OutboundIn = ByteBuffer
    }

    /// Reads the client's packets. All of them are short here, with a length of one byte, but a frame can hold several.
    private final class Packets: ChannelInboundHandler {
        typealias InboundIn = WebSocketFrame

        private let connection: PlayedConnection

        init(_ connection: PlayedConnection) {
            self.connection = connection
        }

        func channelRead(context: ChannelHandlerContext, data: NIOAny) {
            let frame = unwrapInboundIn(data)
            var data = frame.unmaskedData
            if frame.opcode == .pong { connection.answered.add(Array(data.readableBytesView)) }
            while frame.opcode == .binary, let length = data.getInteger(at: data.readerIndex + 1, as: UInt8.self),
                let packet = data.readBytes(length: 2 + Int(length))
            {
                connection.received.add(packet)
            }
        }

        func userInboundEventTriggered(context: ChannelHandlerContext, event: Any) {
            if case ChannelEvent.inputClosed = event { connection.isOver.value = true }
        }

        func channelInactive(context: ChannelHandlerContext) { connection.isOver.value = true }

        func errorCaught(context: ChannelHandlerContext, error: any Error) { context.close(promise: nil) }
    }
}

/// One connection: the MQTT packets the client has sent, and a way to send it bytes.
final class PlayedConnection: Sendable {
    fileprivate static let network = "network"
    fileprivate let received = Box<[[UInt8]]>()
    fileprivate let answered = Box<[[UInt8]]>()
    fileprivate let isOver = Box(false)
    private let channel: any Channel

    fileprivate init(_ channel: any Channel) {
        self.channel = channel
    }

    var packets: [[UInt8]] { received.value }

    /// What the client answered to WebSocket pings.
    var pongs: [[UInt8]] { answered.value }

    /// Whether the client has ended the connection.
    var ended: Bool { isOver.value }

    /// Sends bytes as one WebSocket frame, or the start of a frame that has `length` bytes. The first byte of the
    /// frame says what is in it: a whole message of binary data unless told otherwise.
    func send(_ bytes: [UInt8], of length: Int? = nil, first: UInt8 = 0x82) {
        let length = length ?? bytes.count
        var frame = ByteBuffer(bytes: [first])
        switch length {
        case ..<126: frame.writeInteger(UInt8(length))
        case ...0xffff: frame.writeMultipleIntegers(126 as UInt8, UInt16(length))
        default: frame.writeMultipleIntegers(127 as UInt8, UInt64(length))
        }
        frame.writeBytes(bytes)
        channel.eventLoop.execute { [channel, frame] in
            guard let network = try? channel.pipeline.syncOperations.context(name: Self.network) else { return }
            network.writeAndFlush(NIOAny(frame), promise: nil)
        }
    }

    func close() { channel.close(promise: nil) }
}
