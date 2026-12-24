/// Room types and ids, and the names of commands, follow the same rule as in the other clients; the server would refuse
/// anything else.
func requireName(_ value: String, _ name: String) throws {
    let allowed = value.utf8.allSatisfy { byte in
        switch byte {
        case UInt8(ascii: "A")...UInt8(ascii: "Z"), UInt8(ascii: "a")...UInt8(ascii: "z"), UInt8(ascii: "0")...UInt8(ascii: "9"):
            true
        default:
            "_.~-".utf8.contains(byte)
        }
    }
    guard allowed, 1...128 ~= value.utf8.count else {
        throw GrainWireError.invalidArgument(
            "\(name) must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-', not '\(value)'")
    }
}

/// 32 random hexadecimal digits.
func newID() -> String {
    var generator = SystemRandomNumberGenerator()
    return (0..<2).map { _ in
        let digits = String(generator.next() as UInt64, radix: 16)
        return String(repeating: "0", count: 16 - digits.count) + digits
    }.joined()
}
