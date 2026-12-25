import Foundation
import NIOCore
import NIOEmbedded
import NIOWebSocket
import Testing

@testable import GrainWire

/// How the client speaks MQTT, with a channel and a time that the tests play themselves.
struct MQTTHandlerTests {
    /// The client's end of a connection.
    private final class Peer: MQTTHandler.Listener {
        var payloads: [String] = []
        /// How many calls brought them.
        var calls = 0
        var hasTime = true
        var settledCount = 0
        var endings: [UInt8?] = []

        func received(_ payloads: [Data]) {
            #expect(endings.isEmpty)
            self.payloads += payloads.map { String(decoding: $0, as: UTF8.self) }
            calls += 1
        }
        func settled() { settledCount += 1 }
        func ended(_ reasonCode: UInt8?) { endings.append(reasonCode) }
    }

    /// Counts how often the channel is asked for more.
    private final class Reads: ChannelOutboundHandler {
        typealias OutboundIn = WebSocketFrame
        var count = 0
        func read(context: ChannelHandlerContext) {
            count += 1
            context.read()
        }
    }

    private struct Connection {
        let peer = Peer()
        let reads = Reads()
        let channel = EmbeddedChannel()
        let handler: MQTTHandler

        /// Not logged in yet.
        init(largestPacket: Int = 1000) throws {
            handler = MQTTHandler(largestPacket: largestPacket, listener: peer, eventLoop: channel.eventLoop)
            try channel.pipeline.syncOperations.addHandlers([reads, handler])
            channel.connect(to: try SocketAddress(ipAddress: "127.0.0.1", port: 1), promise: nil)
        }

        /// Logged in and subscribed, to a server with these properties. The subscription had the packet id 1.
        static func opened(_ properties: [UInt8] = [], largestPacket: Int = 1000) throws -> Self {
            let connection = try Self(largestPacket: largestPacket)
            let accepted = connection.logIn()
            try connection.receive([0x20, UInt8(3 + properties.count), 0, 0, UInt8(properties.count)] + properties)
            _ = try accepted.wait()
            let subscribed = connection.handler.subscribe(to: "in", qos: 0)
            try connection.receive([0x90, 4, 0, 1, 0, 0])
            #expect(try subscribed.wait() == 0)
            _ = try connection.sent()
            return connection
        }

        func logIn() -> EventLoopFuture<ServerAnswer> {
            handler.connect(clientID: "c1", username: "u", password: nil, keepAlive: .seconds(60))
        }

        /// Bytes arrive in one frame.
        func receive(_ bytes: [UInt8], _ opcode: WebSocketOpcode = .binary, fin: Bool = true) throws {
            try channel.writeInbound(WebSocketFrame(fin: fin, opcode: opcode, data: ByteBuffer(bytes: bytes)))
        }

        /// The frames that were sent since the last call.
        func frames() throws -> [WebSocketFrame] {
            var frames: [WebSocketFrame] = []
            while let frame = try channel.readOutbound(as: WebSocketFrame.self) {
                #expect(frame.fin && frame.maskKey != nil)
                frames.append(frame)
            }
            return frames
        }

        func sent() throws -> [[UInt8]] { try frames().map { Array($0.data.readableBytesView) } }

        func publish(_ text: String, qos: Int = 1, deadline: ContinuousClock.Instant? = nil) {
            handler.publish(.init(topic: "t", payload: Data(text.utf8), qos: qos, deadline: deadline))
        }

        /// What the client makes of ``publish(_:qos:deadline:)``.
        func message(_ text: String, _ id: UInt8, qos: UInt8 = 1) -> [UInt8] {
            [0x30 | qos << 1, UInt8(6 + text.utf8.count), 0, 1, UInt8(ascii: "t"), 0, id, 0] + text.utf8
        }

        /// A message from the server.
        func notice(_ text: String, qos: UInt8 = 0, id: UInt8 = 0) -> [UInt8] {
            let id = qos == 0 ? [] : [0, id]
            return [0x30 | qos << 1, UInt8(4 + id.count + text.utf8.count), 0, 1, 97] + id + [0] + text.utf8
        }

        func advance(_ seconds: Int64) { channel.embeddedEventLoop.advanceTime(by: .seconds(seconds)) }
    }

    @Test
    func `a login names the client, and the answer is given on`() throws {
        let connection = try Connection()
        let accepted = connection.logIn()
        #expect(
            try connection.sent() == [
                [0x10, 23, 0, 4] + "MQTT".utf8 + [5, 0x82, 0, 60, 5, 0x27, 0, 0, 3, 0xe8, 0, 2] + "c1".utf8 + [0, 1]
                    + "u".utf8
            ])
        try connection.receive([0x20, 5, 0, 0, 2, 0x24, 1])
        #expect(try accepted.wait() == ServerAnswer(maximumQoS: 1))
    }

    @Test
    func `a server that refuses the client says why, also with a DISCONNECT`() throws {
        let refused = try Connection()
        let answer = refused.logIn()
        try refused.receive([0x20, 3, 0, 0x87, 0])
        #expect(try answer.wait().reasonCode == 0x87)

        let error = GrainWireError.connectFailed("The server refused the connection: server busy (0x89).", reasonCode: 0x89)
        let ended = try Connection()
        let first = ended.logIn()
        try ended.receive([0xe0, 1, 0x89])
        #expect(throws: error) { try first.wait() }

        // Between the login and the subscription.
        let late = try Connection()
        _ = late.logIn()
        try late.receive([0x20, 3, 0, 0, 0])
        let subscribed = late.handler.subscribe(to: "in", qos: 0)
        try late.receive([0xe0, 1, 0x89])
        #expect(throws: error) { try subscribed.wait() }
        for connection in [ended, late] {
            #expect(!connection.channel.isActive)
            #expect(connection.peer.endings.isEmpty)
            #expect(throws: error) { try connection.handler.ping().wait() }
        }
    }

    @Test(arguments: [
        (WebSocketOpcode.text, [0x30, 4, 0, 1, 97, 0]), (.connectionClose, [3, 0xe8]), (.binary, [0x30, 1, 0]),
        (.binary, [0x30, 0xff, 0xff, 0xff, 0xff, 1]), (.continuation, [0x20, 0]),
    ])
    func `what is not MQTT ends the connection, once`(opcode: WebSocketOpcode, bytes: [UInt8]) throws {
        let connection = try Connection.opened()
        let ping = connection.handler.ping()
        try connection.receive(bytes, opcode)
        try connection.receive(connection.notice("late"))
        #expect(!connection.channel.isActive)
        #expect(connection.peer.endings == [nil])
        #expect(connection.peer.payloads.isEmpty)
        #expect(throws: (any Error).self) { try ping.wait() }
    }

    @Test
    func `what arrived before the server's goodbye comes first`() throws {
        let connection = try Connection.opened()
        try connection.receive(connection.notice("a") + connection.notice("b") + [0xe0, 1, 0xa0] + connection.notice("c"))
        #expect(connection.peer.payloads == ["a", "b"])
        #expect(connection.peer.endings == [0xa0])
        #expect(!connection.channel.isActive)
    }

    @Test
    func `C42 a packet that is too large ends the connection at its length, in however many frames it comes`() throws {
        let connection = try Connection.opened()
        let start = connection.notice("") + [0x30, 0xe6, 7, 0, 1, 97, 0]  // 1,001 bytes

        // The largest one that is taken comes in frames of one byte.
        let largest = [0x30, 0xe5, 7, 0, 1, 97, 0] + [UInt8](repeating: 120, count: 993)
        for (number, byte) in largest.enumerated() {
            try connection.receive([byte], number == 0 ? .binary : .continuation, fin: number == largest.count - 1)
        }
        #expect(connection.peer.payloads.map(\.count) == [993])

        try connection.receive(Array(start.prefix(7)), fin: false)
        #expect(connection.channel.isActive)
        try connection.receive([start[7]], .continuation, fin: false)
        #expect(connection.channel.isActive)
        try connection.receive([start[8]], .continuation, fin: false)
        #expect(!connection.channel.isActive)
        #expect(connection.peer.endings == [nil])
    }

    @Test
    func `nothing more is read while the client has no time`() throws {
        let connection = try Connection.opened()
        let before = connection.reads.count
        connection.channel.read()
        #expect(connection.reads.count == before + 1)
        connection.handler.resume()
        #expect(connection.reads.count == before + 1)

        connection.peer.hasTime = false
        connection.channel.read()
        connection.channel.read()
        connection.handler.resume()
        #expect(connection.reads.count == before + 1)
        connection.peer.hasTime = true
        connection.handler.resume()
        connection.handler.resume()
        #expect(connection.reads.count == before + 2)

        // A connection that is closed reads on until its end, whether anybody has time or not.
        connection.peer.hasTime = false
        connection.channel.read()
        connection.handler.close()
        #expect(connection.reads.count == before + 3)
        connection.channel.read()
        #expect(connection.reads.count == before + 4)
    }

    @Test
    func `messages are acknowledged and given once, those of one frame together`() throws {
        let connection = try Connection.opened()
        try connection.receive(
            connection.notice("a") + connection.notice("b", qos: 1, id: 7) + connection.notice("c", qos: 2, id: 8))
        #expect(connection.peer.payloads == ["a", "b", "c"])
        #expect(connection.peer.calls == 1)
        #expect(try connection.sent() == [[0x40, 2, 0, 7, 0x50, 2, 0, 8]])
        try connection.receive([0x62, 2, 0, 8])
        #expect(try connection.sent() == [[0x70, 2, 0, 8]])
        #expect(connection.peer.calls == 1)
    }

    @Test
    func `no more messages are on their way than the server allows`() throws {
        let connection = try Connection.opened([0x21, 0, 2])
        for text in ["a", "b", "c", "d"] { connection.publish(text) }
        #expect(try connection.sent() == [connection.message("a", 2), connection.message("b", 3)])

        // Answers that nobody asked for change nothing.
        try connection.receive([0x40, 2, 0, 9, 0x90, 4, 0, 9, 0, 0, 0xd0, 0, 0x20, 3, 0, 0, 0])
        #expect(try connection.sent() == [])
        #expect(connection.peer.settledCount == 0)
        try connection.receive([0x40, 2, 0, 3])
        #expect(try connection.sent() == [connection.message("c", 4)])
        #expect(connection.peer.settledCount == 1)
        try connection.receive([0x40, 2, 0, 2, 0x40, 2, 0, 4])
        #expect(try connection.sent() == [connection.message("d", 5)])
        #expect(connection.peer.settledCount == 3)
    }

    @Test
    func `a message gets an id that is free, also after the last one`() throws {
        let connection = try Connection.opened()
        connection.publish("stays")
        _ = try connection.sent()
        for number in 3...65_535 {
            connection.publish("")
            let id = [UInt8(number >> 8), UInt8(number & 0xff)]
            let packet = try #require(try connection.channel.readOutbound(as: WebSocketFrame.self)?.data)
            if Array(packet.readableBytesView.dropFirst(5).prefix(2)) != id { Issue.record("not \(number)"); return }
            try connection.receive([0x40, 2] + id)
        }
        // 0 is no id, 1 is free again, and 2 is taken.
        connection.publish("x")
        connection.publish("y")
        #expect(try connection.sent() == [connection.message("x", 1), connection.message("y", 3)])
    }

    @Test
    func `a message at QoS 2 is over when the server has completed or refused it`() throws {
        let connection = try Connection.opened()
        connection.publish("a", qos: 2)
        connection.publish("b", qos: 2)
        #expect(try connection.sent() == [connection.message("a", 2, qos: 2), connection.message("b", 3, qos: 2)])
        try connection.receive([0x50, 2, 0, 2, 0x50, 3, 0, 3, 0x97])
        #expect(try connection.sent() == [[0x62, 2, 0, 2]])
        #expect(connection.peer.settledCount == 1)
        try connection.receive([0x70, 2, 0, 2])
        #expect(connection.peer.settledCount == 2)
    }

    @Test
    func `C35 a message whose time is up when its turn comes is not sent`() throws {
        // It waits for the server, which takes one message at a time.
        let connection = try Connection.opened([0x21, 0, 1])
        connection.publish("a", deadline: .now + .seconds(100))
        connection.publish("late", deadline: .now)
        connection.publish("b", deadline: .now + .seconds(100))
        #expect(try connection.sent() == [connection.message("a", 2)])
        try connection.receive([0x40, 2, 0, 2])
        #expect(try connection.sent() == [connection.message("b", 3)])
        #expect(connection.peer.settledCount == 2)

        // It waits for the network.
        let slow = try Connection.opened()
        slow.channel.isWritable = false
        slow.publish("late", deadline: .now)
        slow.publish("c")
        #expect(try slow.sent() == [])
        slow.channel.isWritable = true
        slow.channel.pipeline.fireChannelWritabilityChanged()
        #expect(try slow.sent() == [slow.message("c", 2)])
        #expect(slow.peer.settledCount == 1)
    }

    @Test
    func `answers go out before messages, and those that waited as one`() throws {
        let connection = try Connection.opened()
        connection.channel.isWritable = false
        connection.publish("a")
        for id in 1...3 as ClosedRange<UInt8> { try connection.receive(connection.notice("", qos: 1, id: id)) }
        try connection.receive([1], .ping)
        try connection.receive([2], .ping)
        try connection.receive([3], .pong)
        #expect(try connection.sent() == [])
        connection.channel.isWritable = true
        connection.channel.pipeline.fireChannelWritabilityChanged()
        let frames = try connection.frames()
        #expect(frames.map(\.opcode) == [.pong, .binary, .binary])
        #expect(
            frames.map { Array($0.data.readableBytesView) } == [
                [2], [0x40, 2, 0, 1, 0x40, 2, 0, 2, 0x40, 2, 0, 3], connection.message("a", 2),
            ])
    }

    @Test
    func `a server that sends and does not read the answers loses the connection`() throws {
        let connection = try Connection.opened(largestPacket: 1000)
        connection.channel.isWritable = false
        let thousand = (0..<1000).flatMap { _ in connection.notice("", qos: 1, id: 1) }
        for _ in 0..<100 { try connection.receive(thousand) }
        #expect(connection.channel.isActive)
        try connection.receive(connection.notice("", qos: 1, id: 1))
        #expect(!connection.channel.isActive)
        #expect(connection.peer.endings == [nil])
    }

    @Test
    func `the keep-alive is the server's, and finds a server that does not answer`() throws {
        let connection = try Connection.opened([0x13, 0, 20])
        connection.advance(14)
        #expect(try connection.sent() == [])
        connection.advance(1)
        #expect(try connection.sent() == [[0xc0, 0]])
        connection.advance(10)
        try connection.receive([0xd0, 0])
        connection.advance(14)
        #expect(try connection.sent() == [])
        connection.advance(1)
        #expect(try connection.sent() == [[0xc0, 0]])
        connection.advance(14)
        #expect(connection.channel.isActive)
        connection.advance(1)
        #expect(!connection.channel.isActive)
        #expect(connection.peer.endings == [nil])

        // Without one of the server it is the client's own.
        let own = try Connection.opened()
        own.advance(44)
        #expect(try own.sent() == [])
        own.advance(1)
        #expect(try own.sent() == [[0xc0, 0]])

        // A server can ask for none.
        let none = try Connection.opened([0x13, 0, 0])
        none.advance(10_000)
        #expect(try none.sent() == [])
        #expect(none.channel.isActive)
    }

    @Test
    func `the keep-alive waits for an answer that the client had no time to read`() throws {
        let connection = try Connection.opened()
        connection.peer.hasTime = false
        connection.channel.read()
        connection.advance(200)
        #expect(connection.channel.isActive)
        #expect(try connection.sent() == [[0xc0, 0]])

        // Once it reads again the answer has as long as any.
        connection.peer.hasTime = true
        connection.handler.resume()
        try connection.receive([0xd0, 0])
        connection.advance(44)
        #expect(try connection.sent() == [])
        connection.advance(1)
        #expect(try connection.sent() == [[0xc0, 0]])
        connection.advance(45)
        #expect(!connection.channel.isActive)
    }

    @Test
    func `closing sends what waits, then the goodbye, and gives the server a second`() throws {
        let connection = try Connection.opened([0x21, 0, 2])
        connection.channel.isWritable = false
        for text in ["a", "b", "c"] { connection.publish(text) }
        let ping = connection.handler.ping()
        connection.handler.close()
        connection.handler.close()
        #expect(throws: GrainWireError.notConnected) { try ping.wait() }
        connection.publish("too late")
        connection.channel.isWritable = true
        connection.channel.pipeline.fireChannelWritabilityChanged()
        // The server takes two messages at a time, so the third would never be acknowledged.
        #expect(
            try connection.sent() == [[0xc0, 0], connection.message("a", 2), connection.message("b", 3), [0xe0, 0]])

        try connection.receive([0x40, 2, 0, 2] + connection.notice("x"))
        #expect(try connection.sent() == [])
        #expect(connection.channel.isActive)
        connection.advance(1)
        #expect(!connection.channel.isActive)
        #expect(connection.peer.payloads.isEmpty)
        #expect(connection.peer.endings.isEmpty)
    }

    @Test
    func `a connection that is closed before its login ends at once`() throws {
        let connection = try Connection()
        let accepted = connection.logIn()
        connection.handler.close()
        #expect(throws: GrainWireError.notConnected) { try accepted.wait() }
        #expect(!connection.channel.isActive)
        #expect(connection.peer.endings.isEmpty)
    }
}
