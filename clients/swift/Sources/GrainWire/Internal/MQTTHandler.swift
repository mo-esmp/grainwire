#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif
import NIOCore
import NIOWebSocket

/// Speaks MQTT 5 in the frames of one WebSocket. It belongs to the event loop of its channel, where all of it runs.
final class MQTTHandler: ChannelDuplexHandler {
    typealias InboundIn = WebSocketFrame
    typealias OutboundIn = Never
    typealias OutboundOut = WebSocketFrame

    /// A message for the server, at QoS 1 or 2.
    struct Message: Sendable {
        var topic: String
        var payload: Data
        var qos: Int
        /// Past it the message is left out when its turn comes: the server may have forgotten its command by then, and would run
        /// it again. Nil for a message that is never late.
        var deadline: ContinuousClock.Instant?
    }

    /// What the handler tells its connection, on the event loop.
    protocol Listener: AnyObject {
        /// Messages have arrived together. ``MQTTHandler/resume()`` is to be called when ``hasTime`` is true again.
        func received(_ payloads: [Data])
        /// Whether the client keeps up with what arrives. Nothing more is read when it does not.
        var hasTime: Bool { get }
        /// One of the published messages is acknowledged, or was left out.
        func settled()
        /// The connection has ended, and the client did not ask for it. Called once, and only after the subscription.
        func ended(_ reasonCode: UInt8?)
    }

    /// The most bytes that wait in the channel for the network. What waits beyond them can still be left out when it is late.
    static let mostUnsent = 32 * 1024
    /// The most bytes of answers to the server that may wait for the network. A server that keeps to MQTT leaves at most 65,535
    /// messages unanswered, for which there are 4 bytes each. One that sends more and reads nothing ends the connection, and does
    /// not fill the memory.
    private static let mostUnsentAnswers = 400_000
    /// How long the last bytes may take to leave when the connection is closed.
    private static let goodbyeTimeout = TimeAmount.seconds(1)

    private let listener: any Listener
    private let eventLoop: any EventLoop
    /// Nil before the handler is in its channel, and once it is out of it.
    private var context: ChannelHandlerContext?

    /// Nil when the connection has not ended.
    private var end: (any Error)?
    private var isSubscribed = false
    /// The client has closed the connection: what arrives does not matter any more.
    private var isClosing = false
    private var hasSaidGoodbye = false

    /// Who waits for the CONNACK, for the SUBACK, and for the answers to pings, oldest first.
    private var connecting: EventLoopPromise<ServerAnswer>?
    private var subscribing: (id: UInt16, promise: EventLoopPromise<UInt8>)?
    private var pings: [EventLoopPromise<Void>] = []

    private var reader: PacketReader
    /// What arrived since the client was last given something.
    private var payloads: [Data] = []
    private var isReadHeld = false

    /// Packets other than messages, and the answer to a WebSocket ping. They go out before the messages.
    private var control = ByteBuffer()
    private var pong: ByteBuffer?
    private var messages = CircularBuffer<Message>()
    /// The packet ids of the messages the server has not acknowledged, and how many it takes at a time.
    private var unacknowledged: Set<UInt16> = []
    private var receiveMaximum = Int(UInt16.max)
    private var lastID: UInt16 = 0
    private var isSending = false

    init(largestPacket: Int, listener: any Listener, eventLoop: any EventLoop) {
        reader = PacketReader(largestPacket: largestPacket)
        self.listener = listener
        self.eventLoop = eventLoop
    }

    // MARK: - What the connection asks for

    /// Logs in. The strings are not longer than ``MQTT/longestString``.
    func connect(clientID: String, username: String, password: String?, keepAlive: Duration) -> EventLoopFuture<ServerAnswer> {
        if let end { return eventLoop.makeFailedFuture(end) }
        let promise = eventLoop.makePromise(of: ServerAnswer.self)
        connecting = promise
        self.keepAlive = keepAlive
        control.writeConnect(
            clientID: clientID, username: username, password: password,
            keepAlive: UInt16(clamping: keepAlive.components.seconds), largestPacket: reader.largestPacket)
        send()
        return promise.futureResult
    }

    /// Subscribes to the one topic there is. Returns the server's reason code.
    func subscribe(to topic: String, qos: Int) -> EventLoopFuture<UInt8> {
        if let end { return eventLoop.makeFailedFuture(end) }
        let promise = eventLoop.makePromise(of: UInt8.self)
        let id = nextID()
        subscribing = (id, promise)
        control.writeSubscribe(id, topic: topic, qos: qos)
        send()
        return promise.futureResult
    }

    /// Sends a message after those before it. It is lost when the connection has ended.
    func publish(_ message: Message) {
        if end != nil || isClosing { return }
        messages.append(message)
        send()
    }

    /// Asks the server for a sign of life.
    func ping() -> EventLoopFuture<Void> {
        if let end { return eventLoop.makeFailedFuture(end) }
        let promise = eventLoop.makePromise(of: Void.self)
        pings.append(promise)
        control.writePingreq()
        send()
        return promise.futureResult
    }

    /// Ends the connection once what waits has left, the DISCONNECT last. The server ends it when it has read everything.
    func close() {
        if end != nil || isClosing { return }
        isClosing = true
        payloads = []
        guard connecting == nil, isLoggedIn else { return close(GrainWireError.notConnected, nil) }
        failCalls(GrainWireError.notConnected)
        send()
        resume()
        after(Self.goodbyeTimeout) { $0.context?.close(promise: nil) }
    }

    /// Reads on when the client has time again.
    func resume() {
        guard isReadHeld, isClosing || listener.hasTime else { return }
        isReadHeld = false
        context?.read()
    }

    // MARK: - The channel

    func handlerAdded(context: ChannelHandlerContext) { self.context = context }

    func handlerRemoved(context: ChannelHandlerContext) {
        ended(ChannelError.ioOnClosedChannel, nil)
        self.context = nil
        timer?.cancel()
    }

    func channelInactive(context: ChannelHandlerContext) {
        ended(ChannelError.ioOnClosedChannel, nil)
        context.fireChannelInactive()
    }

    func errorCaught(context: ChannelHandlerContext, error: any Error) { close(error, nil) }

    func channelWritabilityChanged(context: ChannelHandlerContext) {
        send()
        context.fireChannelWritabilityChanged()
    }

    /// The channel asks for more after each read.
    func read(context: ChannelHandlerContext) {
        if isClosing || listener.hasTime { context.read() } else { isReadHeld = true }
    }

    func channelRead(context: ChannelHandlerContext, data: NIOAny) {
        if end != nil || isClosing { return }
        let frame = unwrapInboundIn(data)
        switch frame.opcode {
        case .binary, .continuation:
            reader.add(frame.unmaskedData)
            do {
                while end == nil, let packet = try reader.next() { received(packet) }
            } catch {
                close(error, nil)
            }
        case .ping:
            // Only the last of several needs an answer.
            pong = frame.unmaskedData
        case .pong:
            break
        default:
            // The end of the WebSocket, or something that is not MQTT.
            close(ChannelError.eof, nil)
        }
    }

    func channelReadComplete(context: ChannelHandlerContext) {
        deliver()
        send()
        context.fireChannelReadComplete()
    }

    // MARK: - What arrives

    private func received(_ packet: ServerPacket) {
        switch packet {
        case .publish(let qos, let id, let payload):
            // At QoS 2 too, and not only once the server has released it: a server sends nothing twice on the same connection.
            payloads.append(Data(payload.readableBytesView))
            if qos == 1 { control.writePuback(id) } else if qos > 1 { control.writePubrec(id) }
        case .puback(let id), .pubcomp(let id):
            acknowledged(id)
        case .pubrec(let id, let reasonCode):
            if reasonCode >= MQTT.firstRefusal { acknowledged(id) } else { control.writePubrel(id) }
        case .pubrel(let id):
            control.writePubcomp(id)
        case .pingresp:
            if !pings.isEmpty { pings.removeFirst().succeed() }
        case .connack(let answer):
            guard let promise = connecting else { return }
            connecting = nil
            if answer.reasonCode < MQTT.firstRefusal {
                isLoggedIn = true
                receiveMaximum = Int(answer.receiveMaximum ?? UInt16.max)
                stayAlive(every: (answer.serverKeepAlive.map { .seconds($0) } ?? keepAlive) * 3 / 4)
            }
            promise.succeed(answer)
        case .suback(let id, let reasonCode):
            guard let (asked, promise) = subscribing, asked == id else { return }
            subscribing = nil
            isSubscribed = reasonCode < MQTT.firstRefusal
            promise.succeed(reasonCode)
        case .disconnect(let answer):
            let isRefusal = answer.reasonCode >= MQTT.firstRefusal
            close(isRefusal ? GrainWireError.refused("connection", answer) : ChannelError.eof, answer.reasonCode)
        case .other:
            break
        }
        if control.readableBytes > Self.mostUnsentAnswers { close(ChannelError.eof, nil) }
    }

    private func acknowledged(_ id: UInt16) {
        if unacknowledged.remove(id) != nil { listener.settled() }
    }

    private func deliver() {
        if payloads.isEmpty { return }
        let arrived = payloads
        payloads = []
        listener.received(arrived)
    }

    // MARK: - What is sent

    /// Sends what waits, as far as the network takes it.
    private func send() {
        guard let context, !isSending else { return }
        isSending = true
        defer { isSending = false }
        var hasWritten = false
        while true {
            if context.channel.isWritable, let frame = nextFrame() {
                hasWritten = true
                context.write(wrapOutboundOut(frame), promise: nil)
            } else if hasWritten {
                hasWritten = false
                context.flush()
            } else {
                return
            }
        }
    }

    private func nextFrame() -> WebSocketFrame? {
        if hasSaidGoodbye { return nil }
        if let data = pong {
            pong = nil
            return WebSocketFrame(fin: true, opcode: .pong, maskKey: .random(), data: data)
        }
        if control.readableBytes > 0 {
            defer { control = ByteBuffer() }
            return Self.frame(control)
        }
        while unacknowledged.count < receiveMaximum, let message = messages.popFirst() {
            let isLate = message.deadline.map { $0 <= .now } ?? false
            let size = ByteBuffer.publishSize(topic: message.topic, payload: message.payload)
            if isLate || size > MQTT.longestBody {
                listener.settled()
                continue
            }
            let id = nextID()
            unacknowledged.insert(id)
            // With room for the header of the frame before the packet, and for that of the packet.
            var packet = ByteBuffer()
            packet.reserveCapacity(Self.frameHeader + 5 + size)
            packet.moveWriterIndex(to: Self.frameHeader)
            packet.moveReaderIndex(to: Self.frameHeader)
            packet.writePublish(id, topic: message.topic, payload: message.payload, qos: message.qos)
            return Self.frame(packet)
        }
        if !isClosing { return nil }
        hasSaidGoodbye = true
        var goodbye = ByteBuffer()
        goodbye.writeDisconnect()
        return Self.frame(goodbye)
    }

    /// The most bytes the header of a frame has. When they are free before its data, both are sent as one piece.
    private static let frameHeader = 14

    private static func frame(_ data: ByteBuffer) -> WebSocketFrame {
        WebSocketFrame(fin: true, opcode: .binary, maskKey: .random(), data: data)
    }

    private func nextID() -> UInt16 {
        repeat { lastID &+= 1 } while lastID == 0 || lastID == subscribing?.id || unacknowledged.contains(lastID)
        return lastID
    }

    // MARK: - Keep-alive

    private var isLoggedIn = false
    private var keepAlive = Duration.zero
    /// The next ping, or the end of a connection that was closed.
    private var timer: Scheduled<Void>?

    /// Sends a ping well before the server would miss the client, and ends the connection when it has no answer after as long
    /// again. A server that asks for no keep-alive gets none.
    private func stayAlive(every wait: Duration) {
        if wait <= .zero { return }
        after(TimeAmount(wait)) { handler in
            handler.ping().assumeIsolated().whenSuccess { [weak handler] in handler?.stayAlive(every: wait) }
            handler.awaitAnswer(for: TimeAmount(wait))
        }
    }

    /// While nothing is read, the answer may be there, unread.
    private func awaitAnswer(for wait: TimeAmount) {
        after(wait) { handler in
            if handler.isReadHeld { return handler.awaitAnswer(for: wait) }
            handler.close(ChannelError.connectTimeout(wait), nil)
        }
    }

    /// Runs `work` in a while, in place of what the timer was set for before.
    private func after(_ wait: TimeAmount, _ work: @escaping (MQTTHandler) -> Void) {
        timer?.cancel()
        timer = eventLoop.assumeIsolated().scheduleTask(in: wait) { [weak self] in
            if let self { work(self) }
        }
    }

    // MARK: - The end

    private func close(_ error: any Error, _ reasonCode: UInt8?) {
        ended(error, reasonCode)
        context?.close(promise: nil)
    }

    /// What arrived before the end reaches the client before it.
    private func ended(_ error: any Error, _ reasonCode: UInt8?) {
        if end != nil { return }
        end = error
        failCalls(error)
        messages = []
        if isClosing || !isSubscribed { return }
        deliver()
        listener.ended(reasonCode)
    }

    private func failCalls(_ error: any Error) {
        connecting?.fail(error)
        connecting = nil
        subscribing?.promise.fail(error)
        subscribing = nil
        for ping in pings { ping.fail(error) }
        pings = []
    }
}
