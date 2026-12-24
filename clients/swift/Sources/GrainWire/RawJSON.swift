#if canImport(FoundationEssentials)
public import FoundationEssentials
#else
public import Foundation
#endif

/// A JSON value as text: as it came from the server, or as it goes there. Nothing is read from it until ``decode(_:using:)``.
public struct RawJSON: Sendable, Hashable, CustomStringConvertible {
    /// The text, in UTF-8.
    public let data: Data

    /// The value `null`: what a room sends when there is nothing to send.
    public static let null = RawJSON(unchecked: Data("null".utf8))

    /// Text the app has already. Returns nil when it is not one JSON value.
    public init?(_ data: Data) {
        guard JSONScanner.isValid(data) else { return nil }
        self.data = data
    }

    /// Text the app has already. Returns nil when it is not one JSON value.
    public init?(_ text: String) {
        self.init(Data(text.utf8))
    }

    /// A value of the app's own, written with `encoder`.
    public init(encoding value: some Encodable, using encoder: JSONEncoder = JSONEncoder()) throws {
        self.data = try encoder.encode(value)
    }

    init(unchecked data: Data) {
        self.data = data
    }

    /// True for `null`, also with white space around it.
    public var isNull: Bool { data.first { !JSONScanner.isSpace($0) } == UInt8(ascii: "n") }

    /// Reads the value. Throws a `DecodingError` when it does not fit the type.
    public func decode<Value: Decodable>(
        _ type: Value.Type = Value.self, using decoder: JSONDecoder = JSONDecoder()
    ) throws -> Value {
        try decoder.decode(type, from: data)
    }

    /// The text.
    public var description: String { String(decoding: data, as: UTF8.self) }
}
