import NIOCore
import Testing

@testable import GrainWire

/// The bytes of MQTT 5, without a connection.
struct MQTTPacketsTests {
    private func written(_ write: (inout ByteBuffer) -> Void) -> [UInt8] {
        var buffer = ByteBuffer()
        write(&buffer)
        return Array(buffer.readableBytesView)
    }

    /// The packets in `bytes`, which arrive in parts of `size`.
    private func read(_ bytes: [UInt8], inPartsOf size: Int = .max, largest: Int = .max) throws -> [ServerPacket] {
        var reader = PacketReader(largestPacket: largest)
        var packets: [ServerPacket] = []
        for start in stride(from: 0, to: bytes.count, by: min(size, bytes.count)) {
            reader.add(ByteBuffer(bytes: bytes[start...].prefix(size)))
            while let packet = try reader.next() { packets.append(packet) }
        }
        return packets
    }

    private func bytes(_ parts: Any...) -> [UInt8] {
        parts.flatMap { part in (part as? String).map { Array($0.utf8) } ?? [UInt8(part as! Int)] }
    }

    @Test
    func `the packets are written as MQTT says`() {
        #expect(
            written { $0.writeConnect(clientID: "c1", username: "token", password: nil, keepAlive: 60, largestPacket: 4096) }
                == bytes(
                    0x10, 27, 0, 4, "MQTT", 5, 0x82, 0, 60, 5, 0x27, 0, 0, 0x10, 0, 0, 2, "c1", 0, 5, "token"))
        #expect(
            written { $0.writeConnect(clientID: "c1", username: "ü", password: "p", keepAlive: 258, largestPacket: 1) }
                == bytes(
                    0x10, 27, 0, 4, "MQTT", 5, 0xc2, 1, 2, 5, 0x27, 0, 0, 0, 1, 0, 2, "c1", 0, 2, "ü", 0, 1, "p"))
        #expect(written { $0.writeSubscribe(258, topic: "a/b", qos: 2) } == bytes(0x82, 9, 1, 2, 0, 0, 3, "a/b", 2))
        #expect(
            written { $0.writePublish(3, topic: "a", payload: Array("hi".utf8), qos: 1) }
                == bytes(0x32, 8, 0, 1, "a", 0, 3, 0, "hi"))
        #expect(written { $0.writePublish(3, topic: "a", payload: [], qos: 2) } == bytes(0x34, 6, 0, 1, "a", 0, 3, 0))
        #expect(written { $0.writePuback(1) } == [0x40, 2, 0, 1])
        #expect(written { $0.writePubrec(1) } == [0x50, 2, 0, 1])
        #expect(written { $0.writePubrel(1) } == [0x62, 2, 0, 1])
        #expect(written { $0.writePubcomp(1) } == [0x70, 2, 0, 1])
        #expect(written { $0.writePingreq() } == [0xc0, 0])
        #expect(written { $0.writeDisconnect() } == [0xe0, 0])
    }

    @Test(arguments: [
        (120, [0x7e]), (121, [0x7f]), (122, [0x80, 1]), (16_377, [0xff, 0x7f]), (16_378, [0x80, 0x80, 1]),
        (2_097_146, [0x80, 0x80, 0x80, 1]),
    ])
    func `the length of a packet takes one to four bytes`(size: Int, length: [UInt8]) throws {
        let payload = [UInt8](repeating: 7, count: size)
        let packet = written { $0.writePublish(1, topic: "a", payload: payload, qos: 1) }
        #expect(Array(packet.prefix(1 + length.count)) == [0x32] + length)
        #expect(try read(packet) == [.publish(qos: 1, id: 1, payload: ByteBuffer(bytes: payload))])
    }

    @Test
    func `packets are read however they are cut`() throws {
        let data = bytes(
            0x20, 3, 0, 0, 0, 0x90, 4, 0, 1, 0, 2, 0x30, 6, 0, 1, "a", 0, "hi", 0x32, 7, 0, 1, "a", 0, 5, 0, "x",
            0x40, 2, 0, 1, 0x50, 3, 0, 2, 0x87, 0x62, 2, 0, 3, 0x70, 3, 0, 4, 0, 0xd0, 0, 0xf0, 0, 0xe0, 1, 0x8b, 0xe0, 0)
        let packets: [ServerPacket] = [
            .connack(ServerAnswer()), .suback(1, reasonCode: 2),
            .publish(qos: 0, id: 0, payload: ByteBuffer(string: "hi")),
            .publish(qos: 1, id: 5, payload: ByteBuffer(string: "x")), .puback(1), .pubrec(2, reasonCode: 0x87), .pubrel(3),
            .pubcomp(4), .pingresp, .other, .disconnect(ServerAnswer(reasonCode: 0x8b)), .disconnect(ServerAnswer()),
        ]
        for size in 1...data.count { #expect(try read(data, inPartsOf: size) == packets, "parts of \(size)") }
    }

    @Test(arguments: [1, 100, 307])
    func `C42 a packet larger than the client accepts is refused once its length is there`(size: Int) throws {
        let packet = written { $0.writePublish(1, topic: "a", payload: [UInt8](repeating: 7, count: 300), qos: 1) }
        #expect(packet.count == 309)
        #expect(try read(packet, inPartsOf: size, largest: 309).count == 1)

        // Its length is there with the third byte.
        #expect(try read(Array(packet.prefix(2)), inPartsOf: size, largest: 308) == [])
        #expect(throws: MalformedPacket()) { try read(Array(packet.prefix(3)), inPartsOf: size, largest: 308) }
    }

    @Test
    func `the properties the client needs are found among all the others`() throws {
        let properties = bytes(
            0x01, 1, 0x02, 0, 0, 0, 1, 0x03, 0, 1, "x", 0x08, 0, 1, "x", 0x09, 0, 1, "x", 0x0b, 0x81, 1, 0x11, 0, 0, 0, 1,
            0x12, 0, 1, "x", 0x13, 0, 30, 0x15, 0, 1, "x", 0x16, 0, 1, "x", 0x17, 1, 0x18, 0, 0, 0, 1, 0x19, 1,
            0x1a, 0, 1, "x", 0x1c, 0, 1, "x", 0x1f, 0, 4, "full", 0x21, 0, 10, 0x22, 0, 1, 0x23, 0, 1, 0x24, 1, 0x25, 1,
            0x26, 0, 1, "a", 0, 1, "b", 0x27, 0, 0, 0, 1, 0x28, 1, 0x29, 1, 0x2a, 1, 0x26, 0, 1, "a", 0, 2, 0xff, "c")
        let body = [0, 0x97, UInt8(properties.count)] + properties
        let answer = ServerAnswer(
            reasonCode: 0x97, serverKeepAlive: 30, receiveMaximum: 10, maximumQoS: 1, reason: "full",
            userProperties: [.init(name: "a", value: "b"), .init(name: "a", value: "\u{fffd}c")])
        #expect(try read([0x20, UInt8(body.count)] + body) == [.connack(answer)])
    }

    @Test(
        arguments: [
            [0x30, 0xff, 0xff, 0xff, 0xff, 1],  // a length of five bytes
            [0x20, 0],  // a CONNACK without anything
            [0x20, 1, 0],  // and without a reason code
            [0x20, 4, 0, 0, 1, 0x7f],  // an unknown property
            [0x20, 3, 0, 0, 5],  // properties longer than the packet
            [0x20, 5, 0, 0, 2, 0x21, 1],  // a property that is cut off
            [0x20, 5, 0, 0, 2, 0x0b, 0x80],
            [0x30, 1, 0],  // a topic that is cut off
            [0x30, 3, 0, 5, 97],
            [0x32, 3, 0, 1, 97],  // no packet id
            [0x30, 4, 0, 1, 97, 5],  // properties longer than the packet
            [0x90, 3, 0, 1, 0],  // a SUBACK without a reason code
            [0x40, 1, 0],  // an acknowledgement of nothing
        ] as [[UInt8]])
    func `what is not MQTT is refused`(data: [UInt8]) {
        #expect(throws: MalformedPacket()) { try read(data) }
    }

    @Test
    func `whatever else arrives ends in one way or the other`() {
        var state: UInt32 = 1
        for _ in 0..<5000 {
            let data = (0..<12).map { _ in
                state = state &* 1_664_525 &+ 1_013_904_223
                return UInt8(state >> 24)
            }
            for first in [0x20, 0x30, 0x32, 0x50, 0x90, 0xe0] as [UInt8] { _ = try? read([first, 12] + data) }
        }
    }

    @Test
    func `a reason is given in the server's words or in those of MQTT`() {
        #expect(MQTT.describe(0x87, nil) == "not authorized (0x87)")
        #expect(MQTT.describe(0x87, "") == "not authorized (0x87)")
        #expect(MQTT.describe(0x87, "go away") == "go away (0x87)")
        #expect(MQTT.describe(0xb1, nil) == "0xB1")
        #expect(MQTT.describe(0x04, nil) == "0x04")
    }
}
