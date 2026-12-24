#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

/// Writes the JSON object a message to the server is.
struct JSONBody {
    private var text = Data("{".utf8)

    mutating func put(_ name: String, _ value: String?) {
        guard let value else { return }
        key(name)
        append(string: value)
    }

    mutating func put(_ name: String, _ value: Int?) {
        guard let value else { return }
        key(name)
        text.append(contentsOf: String(value).utf8)
    }

    mutating func put(_ name: String, _ value: Bool) {
        key(name)
        text.append(contentsOf: (value ? "true" : "false").utf8)
    }

    mutating func put(_ name: String, _ value: RawJSON?) {
        guard let value else { return }
        key(name)
        text.append(value.data)
    }

    /// The finished object.
    var data: Data { text + Data("}".utf8) }

    private mutating func key(_ name: String) {
        if text.count > 1 { text.append(UInt8(ascii: ",")) }
        append(string: name)
        text.append(UInt8(ascii: ":"))
    }

    private mutating func append(string: String) {
        text.append(UInt8(ascii: "\""))
        for byte in string.utf8 {
            switch byte {
            case UInt8(ascii: "\""), UInt8(ascii: "\\"):
                text.append(UInt8(ascii: "\\"))
                text.append(byte)
            case 0..<0x20:
                let digits = String(byte, radix: 16)
                text.append(contentsOf: "\\u\(String(repeating: "0", count: 4 - digits.count))\(digits)".utf8)
            default:
                text.append(byte)
            }
        }
        text.append(UInt8(ascii: "\""))
    }
}
