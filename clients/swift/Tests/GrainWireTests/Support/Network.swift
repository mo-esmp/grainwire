import NIOCore
import NIOPosix
import Synchronization

/// Passes TCP connections on to the test server, and can go silent like a network that is gone.
final class Network: Sendable {
    fileprivate struct State {
        var opened = 0
        var closed = 0
        var silent = 0
        var channels: [any Channel] = []
    }

    fileprivate let state = Mutex(State())
    private let listener: any Channel

    /// Connections made so far, and how many of them the client has closed.
    var opened: Int { state.withLock { $0.opened } }
    var closed: Int { state.withLock { $0.closed } }
    var port: Int { listener.localAddress?.port ?? 0 }

    /// - Parameter prepare: Called for each connection a client makes, before anything is read from it.
    init(to server: TestHost, prepare: @escaping @Sendable (any Channel) throws -> Void = { _ in }) async throws {
        let network = Box<Network?>(nil)
        listener = try await ServerBootstrap(group: .singletonMultiThreadedEventLoopGroup)
            .childChannelInitializer { client in
                // The client is not read from before this is over, and the server does not speak first.
                client.eventLoop.makeCompletedFuture {
                    try prepare(client)
                }.flatMap {
                    ClientBootstrap(group: client.eventLoop)
                        .connect(host: "127.0.0.1", port: server.port)
                }.flatMapThrowing { server in
                    guard let network = network.value else { throw ChannelError.ioOnClosedChannel }
                    try network.join(client, server)
                }
            }
            .bind(host: "127.0.0.1", port: 0).get()
        network.value = self
    }

    private func join(_ client: any Channel, _ server: any Channel) throws {
        let number = state.withLock { state in
            state.opened += 1
            state.channels += [client, server]
            return state.opened
        }
        try client.pipeline.syncOperations.addHandler(
            Passing(self, number, to: server) { [self] in state.withLock { $0.closed += 1 } })
        try server.pipeline.syncOperations.addHandler(Passing(self, number, to: client) {})
    }

    /// The connections that are there pass nothing on any more. New ones work.
    func loseConnections() { state.withLock { $0.silent = $0.opened } }

    /// Whether anything is passed on. What is sent meanwhile waits, and nothing is lost.
    func flow(_ isFlowing: Bool) {
        for channel in state.withLock({ $0.channels }) {
            channel.setOption(.autoRead, value: isFlowing).whenComplete { _ in }
        }
    }

    func close() {
        listener.close(promise: nil)
        for channel in state.withLock({ $0.channels }) { channel.close(promise: nil) }
    }
}

private final class Passing: ChannelInboundHandler {
    typealias InboundIn = ByteBuffer
    typealias OutboundOut = ByteBuffer

    private let network: Network
    private let number: Int
    private let other: any Channel
    private let ended: () -> Void

    init(_ network: Network, _ number: Int, to other: any Channel, ended: @escaping () -> Void) {
        self.network = network
        self.number = number
        self.other = other
        self.ended = ended
    }

    func channelRead(context: ChannelHandlerContext, data: NIOAny) {
        if number > network.state.withLock({ $0.silent }) { other.writeAndFlush(unwrapInboundIn(data), promise: nil) }
    }

    func channelInactive(context: ChannelHandlerContext) {
        ended()
        other.close(promise: nil)
    }

    /// With TLS, one side may not trust the other.
    func errorCaught(context: ChannelHandlerContext, error: any Error) { context.close(promise: nil) }
}
