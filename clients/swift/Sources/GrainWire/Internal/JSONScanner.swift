#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

/// Finds the parts of a JSON text without reading them. A message is looked at once, to check it and to find its fields; the
/// app's data in it is read when a handler asks for its type, and not at all when none does.
///
/// Foundation can only decode a text into a type it knows, which would mean reading a whole message once for the client and
/// once more for each handler.
struct JSONScanner {
    /// Deeper than anything a server writes: .NET stops at 64.
    private static let maxDepth = 512

    private let bytes: UnsafeRawBufferPointer
    private var index = 0

    private init(_ bytes: UnsafeRawBufferPointer) {
        self.bytes = bytes
    }

    static func isValid(_ data: Data) -> Bool {
        data.withUnsafeBytes { bytes in
            var scanner = JSONScanner(bytes)
            return scanner.whole { $0.skipValue(depth: 0) }
        }
    }

    /// The fields of an object, or nil when the text is not one.
    static func fields(of data: Data) -> JSONFields? {
        var fields = JSONFields()
        let found = data.withUnsafeBytes { bytes in
            var scanner = JSONScanner(bytes)
            return scanner.whole { scanner in
                scanner.skipObject(depth: 0) { key, value in
                    guard let name = string(in: bytes[key]) else { return }
                    fields.entries.append((name, RawJSON(unchecked: data.part(value))))
                }
            }
        }
        return found ? fields : nil
    }

    /// The elements of an array, or nil when the text is not one.
    static func elements(of data: Data) -> [RawJSON]? {
        var elements: [RawJSON] = []
        let found = data.withUnsafeBytes { bytes in
            var scanner = JSONScanner(bytes)
            return scanner.whole { scanner in
                scanner.skipArray(depth: 0) { elements.append(RawJSON(unchecked: data.part($0))) }
            }
        }
        return found ? elements : nil
    }

    /// The text of a string that was scanned before, with its quotes; nil when it is something else. Half a surrogate pair
    /// becomes U+FFFD.
    static func string(in bytes: UnsafeRawBufferPointer.SubSequence) -> String? {
        guard bytes.first == .quote else { return nil }
        let content = bytes.dropFirst().dropLast()
        if !content.contains(.backslash) { return String(decoding: content, as: UTF8.self) }
        var units: [UInt16] = []
        var rest = content
        while let byte = rest.first {
            guard byte == .backslash else {
                let plain = rest.prefix { $0 != .backslash }
                units.append(contentsOf: String(decoding: plain, as: UTF8.self).utf16)
                rest = rest.dropFirst(plain.count)
                continue
            }

            let escape = rest[rest.startIndex + 1]
            rest = rest.dropFirst(2)
            switch escape {
            case UInt8(ascii: "n"): units.append(0x0a)
            case UInt8(ascii: "t"): units.append(0x09)
            case UInt8(ascii: "r"): units.append(0x0d)
            case UInt8(ascii: "b"): units.append(0x08)
            case UInt8(ascii: "f"): units.append(0x0c)
            case UInt8(ascii: "u"):
                units.append(rest.prefix(4).reduce(0) { $0 << 4 | UInt16($1.hexValue!) })
                rest = rest.dropFirst(4)
            default: units.append(UInt16(escape))
            }
        }
        return String(decoding: units, as: UTF16.self)
    }

    // MARK: - Scanning. Each function returns false when the text is not JSON.

    private mutating func whole(_ value: (inout JSONScanner) -> Bool) -> Bool {
        skipSpace()
        guard value(&self) else { return false }
        skipSpace()
        return index == bytes.count
    }

    private var next: UInt8? { index < bytes.count ? bytes[index] : nil }

    static func isSpace(_ byte: UInt8) -> Bool { byte == 0x20 || byte == 0x0a || byte == 0x0d || byte == 0x09 }

    private mutating func skipSpace() {
        while let byte = next, Self.isSpace(byte) { index += 1 }
    }

    private mutating func skip(_ byte: UInt8) -> Bool {
        guard next == byte else { return false }
        index += 1
        return true
    }

    private mutating func skipValue(depth: Int) -> Bool {
        guard depth < Self.maxDepth, let byte = next else { return false }
        switch byte {
        case .quote: return skipString()
        case UInt8(ascii: "{"): return skipObject(depth: depth) { _, _ in }
        case UInt8(ascii: "["): return skipArray(depth: depth) { _ in }
        case UInt8(ascii: "t"): return skipWord("true")
        case UInt8(ascii: "f"): return skipWord("false")
        case UInt8(ascii: "n"): return skipWord("null")
        default: return skipNumber()
        }
    }

    private mutating func skipObject(depth: Int, _ field: (_ key: Range<Int>, _ value: Range<Int>) -> Void) -> Bool {
        guard skip(UInt8(ascii: "{")) else { return false }
        skipSpace()
        if skip(UInt8(ascii: "}")) { return true }
        while true {
            let key = index
            guard skipString() else { return false }
            let keyEnd = index
            skipSpace()
            guard skip(UInt8(ascii: ":")) else { return false }
            skipSpace()
            let value = index
            guard skipValue(depth: depth + 1) else { return false }
            field(key..<keyEnd, value..<index)
            skipSpace()
            if skip(UInt8(ascii: "}")) { return true }
            guard skip(UInt8(ascii: ",")) else { return false }
            skipSpace()
        }
    }

    private mutating func skipArray(depth: Int, _ element: (Range<Int>) -> Void) -> Bool {
        guard skip(UInt8(ascii: "[")) else { return false }
        skipSpace()
        if skip(UInt8(ascii: "]")) { return true }
        while true {
            let value = index
            guard skipValue(depth: depth + 1) else { return false }
            element(value..<index)
            skipSpace()
            if skip(UInt8(ascii: "]")) { return true }
            guard skip(UInt8(ascii: ",")) else { return false }
            skipSpace()
        }
    }

    private mutating func skipWord(_ word: StaticString) -> Bool {
        let end = index + word.utf8CodeUnitCount
        guard end <= bytes.count else { return false }
        for offset in 0..<word.utf8CodeUnitCount where bytes[index + offset] != word.utf8Start[offset] { return false }
        index = end
        return true
    }

    private mutating func skipNumber() -> Bool {
        _ = skip(UInt8(ascii: "-"))
        if !skip(UInt8(ascii: "0")) {
            guard skipDigits() else { return false }
        }
        if skip(UInt8(ascii: ".")) {
            guard skipDigits() else { return false }
        }
        if skip(UInt8(ascii: "e")) || skip(UInt8(ascii: "E")) {
            if !skip(UInt8(ascii: "+")) { _ = skip(UInt8(ascii: "-")) }
            guard skipDigits() else { return false }
        }
        return true
    }

    private mutating func skipDigits() -> Bool {
        let start = index
        while let byte = next, UInt8(ascii: "0")...UInt8(ascii: "9") ~= byte { index += 1 }
        return index > start
    }

    private mutating func skipString() -> Bool {
        guard skip(.quote) else { return false }
        while let byte = next {
            switch byte {
            case .quote:
                index += 1
                return true
            case .backslash:
                index += 1
                guard skipEscape() else { return false }
            case 0x20...0x7f:
                index += 1
            case 0x80...:
                guard skipCharacter(byte) else { return false }
            default:
                return false
            }
        }
        return false
    }

    private mutating func skipEscape() -> Bool {
        guard let escape = next else { return false }
        index += 1
        if escape == UInt8(ascii: "u") {
            guard index + 4 <= bytes.count, bytes[index..<index + 4].allSatisfy({ $0.hexValue != nil }) else { return false }
            index += 4
            return true
        }
        return #""\/bfnrt"#.utf8.contains(escape)
    }

    /// A character of two to four bytes of UTF-8, in the ranges the Unicode standard allows (table 3-7).
    private mutating func skipCharacter(_ first: UInt8) -> Bool {
        let more: Int
        var second: ClosedRange<UInt8> = 0x80...0xbf
        switch first {
        case 0xc2...0xdf: more = 1
        case 0xe0: (more, second) = (2, 0xa0...0xbf)
        case 0xed: (more, second) = (2, 0x80...0x9f)
        case 0xe1...0xef: more = 2
        case 0xf0: (more, second) = (3, 0x90...0xbf)
        case 0xf1...0xf3: more = 3
        case 0xf4: (more, second) = (3, 0x80...0x8f)
        default: return false
        }
        guard index + more < bytes.count, second ~= bytes[index + 1] else { return false }
        for offset in 1...more where !(0x80...0xbf ~= bytes[index + offset]) { return false }
        index += more + 1
        return true
    }
}

/// The fields of an object, in the order in which they came.
struct JSONFields {
    fileprivate var entries: [(name: String, value: RawJSON)] = []

    /// The value of a field; the last one when a name comes twice.
    subscript(name: String) -> RawJSON? {
        entries.last { $0.name == name }?.value
    }

    /// A string, or nil when the field is missing or something else.
    func string(_ name: String) -> String? {
        self[name]?.data.withUnsafeBytes { JSONScanner.string(in: $0[...]) }
    }

    /// A whole number, or nil when the field is missing or something else.
    func integer(_ name: String) -> Int? {
        self[name]?.data.withUnsafeBytes { Int(String(decoding: $0, as: UTF8.self)) }
    }

    func isTrue(_ name: String) -> Bool {
        self[name]?.data.elementsEqual("true".utf8) == true
    }
}

extension Data {
    /// Shares the storage. The range counts from the start, also in a slice.
    fileprivate func part(_ range: Range<Int>) -> Data {
        self[startIndex + range.lowerBound..<startIndex + range.upperBound]
    }
}

extension UInt8 {
    fileprivate static let quote = UInt8(ascii: "\"")
    fileprivate static let backslash = UInt8(ascii: "\\")

    fileprivate var hexValue: UInt8? {
        switch self {
        case UInt8(ascii: "0")...UInt8(ascii: "9"): self - UInt8(ascii: "0")
        case UInt8(ascii: "a")...UInt8(ascii: "f"): self - UInt8(ascii: "a") + 10
        case UInt8(ascii: "A")...UInt8(ascii: "F"): self - UInt8(ascii: "A") + 10
        default: nil
        }
    }
}
