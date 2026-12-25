import NIOCore

// The part of MQTT 5 the client needs: how its packets are written and read. Nothing here knows of a connection.
//
// A server's packets are read leniently: what the client has no use for is passed over, not checked.

/// What arrived is not MQTT 5, or is a packet larger than the client accepts.
struct MalformedPacket: Error, Equatable {}

/// A packet from the server.
enum ServerPacket: Equatable {
    case connack(ServerAnswer)
    /// The packet id is 0 at QoS 0.
    case publish(qos: Int, id: UInt16, payload: ByteBuffer)
    case puback(UInt16)
    case pubrec(UInt16, reasonCode: UInt8)
    case pubrel(UInt16)
    case pubcomp(UInt16)
    /// With the reason code of the one subscription there is.
    case suback(UInt16, reasonCode: UInt8)
    case pingresp
    case disconnect(ServerAnswer)
    /// One the client has no use for.
    case other
}

/// What the server says in a CONNACK or a DISCONNECT.
struct ServerAnswer: Equatable {
    var reasonCode: UInt8 = 0
    var serverKeepAlive: UInt16?
    var receiveMaximum: UInt16?
    var maximumQoS: UInt8?
    var reason: String?
    var userProperties: [UserProperty] = []

    struct UserProperty: Equatable {
        var name: String
        var value: String
    }
}

/// The names MQTT gives its numbers.
enum MQTT {
    fileprivate static let connect: UInt8 = 0x10
    fileprivate static let connack: UInt8 = 0x20
    fileprivate static let publish: UInt8 = 0x30
    fileprivate static let puback: UInt8 = 0x40
    fileprivate static let pubrec: UInt8 = 0x50
    fileprivate static let pubrel: UInt8 = 0x60
    fileprivate static let pubcomp: UInt8 = 0x70
    fileprivate static let subscribe: UInt8 = 0x82
    fileprivate static let suback: UInt8 = 0x90
    fileprivate static let pingreq: UInt8 = 0xc0
    fileprivate static let pingresp: UInt8 = 0xd0
    fileprivate static let disconnect: UInt8 = 0xe0

    fileprivate static let serverKeepAlive: UInt8 = 0x13
    fileprivate static let reasonString: UInt8 = 0x1f
    fileprivate static let receiveMaximum: UInt8 = 0x21
    fileprivate static let maximumQoS: UInt8 = 0x24
    fileprivate static let userProperty: UInt8 = 0x26
    fileprivate static let maximumPacketSize: UInt8 = 0x27

    /// How many bytes a string can have.
    static let longestString = 65_535
    /// How many bytes a packet can have after its length.
    static let longestBody = 268_435_455
    /// The first reason code that is a refusal.
    static let firstRefusal: UInt8 = 0x80

    /// A reason code in words, with the server's own if it gave any.
    static func describe(_ reasonCode: UInt8, _ reason: String?) -> String {
        let digits = String(reasonCode, radix: 16, uppercase: true)
        let code = "0x" + (digits.count < 2 ? "0" : "") + digits
        if let reason, !reason.isEmpty { return "\(reason) (\(code))" }
        let words: String? =
            switch reasonCode {
            case 0x81: "malformed packet"
            case 0x82: "protocol error"
            case 0x84: "unsupported protocol version"
            case 0x85: "client identifier not valid"
            case 0x86: "bad user name or password"
            case 0x87: "not authorized"
            case 0x88: "server unavailable"
            case 0x89: "server busy"
            case 0x8a: "banned"
            case 0x95: "packet too large"
            case 0x97: "quota exceeded"
            case 0x9f: "connection rate exceeded"
            default: nil
            }
        return words.map { "\($0) (\(code))" } ?? code
    }
}

// MARK: - Writing

extension ByteBuffer {
    /// None of the strings is longer than ``MQTT/longestString``.
    mutating func writeConnect(clientID: String, username: String, password: String?, keepAlive: UInt16, largestPacket: Int) {
        let strings = [clientID, username] + (password.map { [$0] } ?? [])
        writeHeader(MQTT.connect, size: 16 + strings.reduce(0) { $0 + 2 + $1.utf8.count })
        writeMQTTString("MQTT")
        writeInteger(5 as UInt8)
        // A clean start and no session: the server remembers nothing of the client between connections.
        writeInteger(0x80 | 0x02 | (password == nil ? 0 : 0x40) as UInt8)
        writeInteger(keepAlive)
        writeInteger(5 as UInt8)  // the length of the properties
        writeInteger(MQTT.maximumPacketSize)
        writeInteger(UInt32(largestPacket))
        for string in strings { writeMQTTString(string) }
    }

    mutating func writeSubscribe(_ id: UInt16, topic: String, qos: Int) {
        writeHeader(MQTT.subscribe, size: 6 + topic.utf8.count)
        writeInteger(id)
        writeInteger(0 as UInt8)
        writeMQTTString(topic)
        writeInteger(UInt8(qos))
    }

    /// At QoS 1 or 2, so there is a packet id. ``publishSize(topic:payload:)`` is ``MQTT/longestBody`` at most.
    mutating func writePublish(_ id: UInt16, topic: String, payload: some Collection<UInt8>, qos: Int) {
        writeHeader(MQTT.publish | UInt8(qos) << 1, size: Self.publishSize(topic: topic, payload: payload))
        writeMQTTString(topic)
        writeInteger(id)
        writeInteger(0 as UInt8)
        writeBytes(payload)
    }

    /// How many bytes a PUBLISH has after its length.
    static func publishSize(topic: String, payload: some Collection<UInt8>) -> Int { 5 + topic.utf8.count + payload.count }

    mutating func writePuback(_ id: UInt16) { writeAcknowledgement(MQTT.puback, id) }
    mutating func writePubrec(_ id: UInt16) { writeAcknowledgement(MQTT.pubrec, id) }
    mutating func writePubrel(_ id: UInt16) { writeAcknowledgement(MQTT.pubrel | 0x02, id) }
    mutating func writePubcomp(_ id: UInt16) { writeAcknowledgement(MQTT.pubcomp, id) }
    mutating func writePingreq() { writeInteger(UInt16(MQTT.pingreq) << 8) }
    mutating func writeDisconnect() { writeInteger(UInt16(MQTT.disconnect) << 8) }

    /// Says that all went well.
    private mutating func writeAcknowledgement(_ first: UInt8, _ id: UInt16) {
        writeMultipleIntegers(first, 2 as UInt8, id)
    }

    private mutating func writeHeader(_ first: UInt8, size: Int) {
        reserveCapacity(minimumWritableBytes: 5 + size)
        writeInteger(first)
        var size = size
        while size > 127 {
            writeInteger(UInt8(size & 127 | 128))
            size >>= 7
        }
        writeInteger(UInt8(size))
    }

    private mutating func writeMQTTString(_ string: String) {
        writeInteger(UInt16(string.utf8.count))
        writeString(string)
    }
}

// MARK: - Reading

/// Cuts what arrives into packets. A WebSocket frame can hold several of them, or a part of one.
struct PacketReader {
    /// A packet can have so many bytes, and no more.
    let largestPacket: Int
    private var buffer = ByteBuffer()

    init(largestPacket: Int) {
        self.largestPacket = largestPacket
    }

    /// Takes the next part of what arrives, once ``next()`` has nothing more.
    mutating func add(_ data: ByteBuffer) {
        if buffer.readableBytes == 0 {
            buffer = data
        } else {
            buffer.writeImmutableBuffer(data)
        }
    }

    /// The next packet, if all of it has arrived. Throws ``MalformedPacket`` as soon as the length of a packet that is too large
    /// is there.
    mutating func next() throws -> ServerPacket? {
        let size = try packetSize()
        if let size, var packet = buffer.readSlice(length: size) { return try ServerPacket(&packet) }

        // What was read already is let go of, and the packet that has begun gets all of its place at once.
        if buffer.readableBytes == 0 {
            buffer = ByteBuffer()
        } else {
            buffer.discardReadBytes()
            if let size { buffer.reserveCapacity(size) }
        }
        return nil
    }

    /// How many bytes the packet at the start has, once its length has arrived.
    private func packetSize() throws -> Int? {
        var rest = buffer
        guard rest.readInteger(as: UInt8.self) != nil else { return nil }
        let count = rest.readableBytes
        guard let body = rest.readVariableInteger() else {
            if count < 4 { return nil }
            throw MalformedPacket()
        }
        let size = 1 + count - rest.readableBytes + body
        if size > largestPacket { throw MalformedPacket() }
        return size
    }
}

extension ServerPacket {
    /// Reads a packet of which all bytes are there.
    fileprivate init(_ packet: inout ByteBuffer) throws {
        let first = try packet.read(UInt8.self)
        _ = packet.readVariableInteger()
        switch first & 0xf0 {
        case MQTT.connack:
            _ = try packet.read(UInt8.self)  // says whether there is a session, and there is none
            guard let answer = try ServerAnswer(&packet) else { throw MalformedPacket() }
            self = .connack(answer)
        case MQTT.disconnect:
            self = .disconnect(try ServerAnswer(&packet) ?? ServerAnswer())
        case MQTT.publish:
            try packet.skipString()  // the topic: there is only the inbox
            let qos = Int(first >> 1 & 3)
            let id = qos == 0 ? 0 : try packet.read(UInt16.self)
            _ = try packet.readProperties()
            self = .publish(qos: qos, id: id, payload: packet)
        case MQTT.puback:
            self = .puback(try packet.read(UInt16.self))
        case MQTT.pubrec:
            // The reason code is left out when all went well.
            self = .pubrec(try packet.read(UInt16.self), reasonCode: packet.readInteger() ?? 0)
        case MQTT.pubrel:
            self = .pubrel(try packet.read(UInt16.self))
        case MQTT.pubcomp:
            self = .pubcomp(try packet.read(UInt16.self))
        case MQTT.suback:
            let id = try packet.read(UInt16.self)
            _ = try packet.readProperties()
            self = .suback(id, reasonCode: try packet.read(UInt8.self))
        case MQTT.pingresp:
            self = .pingresp
        default:
            self = .other
        }
    }
}

extension ServerAnswer {
    /// Nil when there is not even a reason code, which stands for success.
    fileprivate init?(_ packet: inout ByteBuffer) throws {
        guard let reasonCode = packet.readInteger(as: UInt8.self) else { return nil }
        self.reasonCode = reasonCode
        if packet.readableBytes == 0 { return }
        var properties = try packet.readProperties()
        while let property = properties.readInteger(as: UInt8.self) {
            switch property {
            case MQTT.serverKeepAlive: serverKeepAlive = try properties.read(UInt16.self)
            case MQTT.receiveMaximum: receiveMaximum = try properties.read(UInt16.self)
            case MQTT.maximumQoS: maximumQoS = try properties.read(UInt8.self)
            case MQTT.reasonString: reason = try properties.readMQTTString()
            case MQTT.userProperty:
                let name = try properties.readMQTTString()
                userProperties.append(UserProperty(name: name, value: try properties.readMQTTString()))
            case 0x01, 0x17, 0x19, 0x25, 0x28...0x2a: _ = try properties.read(UInt8.self)
            case 0x22, 0x23: _ = try properties.read(UInt16.self)
            case 0x02, 0x11, 0x18, MQTT.maximumPacketSize: _ = try properties.read(UInt32.self)
            case 0x0b: if properties.readVariableInteger() == nil { throw MalformedPacket() }
            case 0x03, 0x08, 0x09, 0x12, 0x15, 0x16, 0x1a, 0x1c: try properties.skipString()
            default: throw MalformedPacket()
            }
        }
    }
}

extension ByteBuffer {
    fileprivate mutating func read<Number: FixedWidthInteger>(_: Number.Type) throws -> Number {
        guard let number = readInteger(as: Number.self) else { throw MalformedPacket() }
        return number
    }

    /// A number of one to four bytes. Nil when it has more, or when not all of them are there.
    fileprivate mutating func readVariableInteger() -> Int? {
        var value = 0
        for shift in [0, 7, 14, 21] {
            guard let byte = readInteger(as: UInt8.self) else { return nil }
            value |= Int(byte & 127) << shift
            if byte < 128 { return value }
        }
        return nil
    }

    fileprivate mutating func readProperties() throws -> ByteBuffer {
        guard let size = readVariableInteger(), let properties = readSlice(length: size) else { throw MalformedPacket() }
        return properties
    }

    fileprivate mutating func readMQTTString() throws -> String {
        guard let string = readString(length: Int(try read(UInt16.self))) else { throw MalformedPacket() }
        return string
    }

    /// Passes over a string, or over binary data, which looks the same.
    fileprivate mutating func skipString() throws {
        guard readSlice(length: Int(try read(UInt16.self))) != nil else { throw MalformedPacket() }
    }
}
