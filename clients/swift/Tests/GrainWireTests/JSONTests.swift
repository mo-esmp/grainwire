import Foundation
import Testing

@testable import GrainWire

@Suite("JSON") struct JSONTests {
    @Test(arguments: [
        "null", "true", "false", "0", "-0", "12", "-3.25", "1e9", "1E+9", "0.5e-3", #""""#, "[]", "{}", " \n\t\r[ 1 , 2 ] ",
        #"{"a":{"b":[null,{"c":"d"}]}}"#, #""\"\\\/\b\f\n\r\t\u00e9""#, #""\ud83d\ude00""#, #""\ud83d""#, #""é€😀""#,
    ])
    func `reads what is JSON`(text: String) throws {
        #expect(RawJSON(text)?.description == text)
    }

    @Test(arguments: [
        "", " ", "nul", "nulll", "True", "01", "-", "+1", ".5", "1.", "1e", "1e+", "0x10", "NaN", "'a'", #"""#, #""a"#,
        #""\"#, #""\x""#, #""\u12""#, #""\u12g4""#, "\"\n\"", "\"\u{0}\"", "[", "]", "[1", "[1,", "[1,]", "[,1]", "[1 2]", "[1]]",
        "{", "}", #"{"a"}"#, #"{"a":}"#, #"{"a":1"#, #"{"a":1,}"#, #"{a:1}"#, #"{1:1}"#, #"{"a":1 "b":2}"#, "1 2", "// a\n1",
        "\u{feff}1",
    ])
    func `refuses what is not JSON`(text: String) {
        #expect(RawJSON(text) == nil)
    }

    @Test(arguments: [
        [0x80], [0xc0, 0x80], [0xc1, 0xbf], [0xc3], [0xe0, 0x9f, 0xbf], [0xe2, 0x82], [0xed, 0xa0, 0x80],
        [0xf0, 0x8f, 0xbf, 0xbf], [0xf4, 0x90, 0x80, 0x80], [0xf5, 0x80, 0x80, 0x80], [0xff],
    ] as [[UInt8]])
    func `refuses text that is not UTF-8`(bytes: [UInt8]) {
        #expect(String(validating: bytes, as: UTF8.self) == nil)
        #expect(RawJSON(Data([0x22] + bytes + [0x22])) == nil)
        #expect(RawJSON(Data([0x22] + bytes)) == nil)
    }

    @Test func `reads the first and the last character of every length`() {
        for scalar in ["\u{80}", "\u{7ff}", "\u{800}", "\u{d7ff}", "\u{e000}", "\u{ffff}", "\u{10000}", "\u{10ffff}"] {
            #expect(RawJSON("\"\(scalar)\"") != nil)
        }
    }

    @Test func `refuses a text that is nested too deep, without running out of stack`() {
        func nested(_ depth: Int) -> String { String(repeating: "[", count: depth) + String(repeating: "]", count: depth) }
        #expect(RawJSON(nested(500)) != nil)
        #expect(RawJSON(nested(1_000_000)) == nil)
        #expect(RawJSON(String(repeating: #"{"a":"#, count: 1_000_000)) == nil)
    }

    @Test func `agrees with Foundation about damaged messages`() throws {
        let messages = [
            #"{"t":"moved","room":"chess/a","ri":"r1","se":"s1","seq":12,"h":3,"d":{"from":"e2","to":"e4","n":-1.5e3}}"#,
            #"{"t":"$snapshot","members":[{"player":"p1","role":null}],"gap":true,"d":[[],{},"é\n\u00e9\\"]}"#,
        ]
        var random = SeededRandom(seed: 7)
        var valid = 0
        for round in 0..<20_000 {
            var bytes = Array(messages[round % messages.count].utf8)
            for _ in 0..<Int.random(in: 1...2, using: &random) {
                let place = Int.random(in: 0..<bytes.count, using: &random)
                switch Int.random(in: 0..<3, using: &random) {
                case 0: bytes.remove(at: place)
                case 1: bytes[place] = Array(#"{}[]",:\0123456789-+.eEtfnu abc"#.utf8).randomElement(using: &random)!
                default: bytes.swapAt(place, Int.random(in: 0..<bytes.count, using: &random))
                }
            }
            let data = Data(bytes)
            let foundation = (try? JSONDecoder().decode(AnyJSON.self, from: data)) != nil
            if foundation { valid += 1 }
            #expect(JSONScanner.isValid(data) == foundation, "\(String(decoding: bytes, as: UTF8.self))")
        }
        #expect(valid > 1000)
    }

    @Test func `null is null with white space around it, and a string that says null is not`() throws {
        for text in ["null", " null ", "\t\r\nnull\n"] {
            let json = try #require(RawJSON(text))
            #expect(json.isNull)
            #expect(json.description == text)
        }
        for text in ["\"null\"", " \"null\" ", "0", "[null]", "{}"] { #expect(try !#require(RawJSON(text)).isNull) }
    }

    @Test func `finds the fields of an object and leaves their values as they are`() throws {
        let fields = try #require(JSONScanner.fields(of: Data(#" { "a" : [1, 2] , "\u0062" : "x\ty" ,"n":-7,"yes":true} "#.utf8)))
        #expect(fields["a"]?.description == "[1, 2]")
        #expect(fields.string("b") == "x\ty")
        #expect(fields.integer("n") == -7)
        #expect(fields.isTrue("yes"))
        #expect(fields["c"] == nil)
        #expect(fields.string("n") == nil)
        #expect(fields.integer("b") == nil)
        #expect(!fields.isTrue("a"))
    }

    @Test func `takes the last of two fields with one name, as the other clients do`() throws {
        let fields = try #require(JSONScanner.fields(of: Data(#"{"a":1,"b":2,"a":3}"#.utf8)))
        #expect(fields.integer("a") == 3)
    }

    @Test func `reads a part of a longer text`() throws {
        let whole = Data(#"xx{"a":{"b":[1,{"c":2}]}}"#.utf8)
        let outer = try #require(JSONScanner.fields(of: whole[2...]))
        let inner = try #require(outer["a"].flatMap { JSONScanner.fields(of: $0.data) })
        let elements = try #require(inner["b"].flatMap { JSONScanner.elements(of: $0.data) })
        #expect(elements.map(\.description) == ["1", #"{"c":2}"#])
        #expect(try elements[1].decode([String: Int].self) == ["c": 2])
    }

    @Test func `an array has no fields and an object no elements`() {
        #expect(JSONScanner.fields(of: Data("[]".utf8)) == nil)
        #expect(JSONScanner.elements(of: Data("{}".utf8)) == nil)
        #expect(JSONScanner.elements(of: Data("[]".utf8)) == [])
    }

    @Test(arguments: [
        #""""#, #""plain""#, #""a\"\\\/\b\f\n\r\tz""#, #""\u00e9\u00E9é""#, #""\ud83d\ude00 😀""#, #""\\u0041""#,
    ])
    func `reads a string as Foundation does`(text: String) throws {
        let fields = try #require(JSONScanner.fields(of: Data("{\"s\":\(text)}".utf8)))
        #expect(try fields.string("s") == JSONDecoder().decode(String.self, from: Data(text.utf8)))
    }

    @Test func `half a pair becomes the replacement character`() throws {
        let fields = try #require(JSONScanner.fields(of: Data(#"{"s":"a\ud83dz"}"#.utf8)))
        #expect(fields.string("s") == "a\u{fffd}z")
    }

    @Test func `writes a body that Foundation reads back`() throws {
        let odd = "\u{0}\u{1f}\"\\/\n é😀\u{7f}"
        var body = JSONBody()
        body.put("s", odd)
        body.put(odd, 12)
        body.put("missing", nil as String?)
        body.put("yes", true)
        body.put("d", RawJSON(#"{"a":[1]}"#))
        struct Body: Decodable, Equatable {
            var s: String
            var yes: Bool
            var d: [String: [Int]]
        }
        #expect(try JSONDecoder().decode(Body.self, from: body.data) == Body(s: odd, yes: true, d: ["a": [1]]))
        #expect(JSONScanner.fields(of: body.data)?.integer(odd) == 12)
        #expect(String(decoding: JSONBody().data, as: UTF8.self) == "{}")
    }
}

/// Any value, read whole.
private struct AnyJSON: Decodable {
    init(from decoder: any Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { return }
        if (try? container.decode(Bool.self)) != nil { return }
        if (try? container.decode(Double.self)) != nil { return }
        if (try? container.decode(String.self)) != nil { return }
        if (try? container.decode([AnyJSON].self)) != nil { return }
        _ = try container.decode([String: AnyJSON].self)
    }
}

/// The same numbers in every run (SplitMix64).
private struct SeededRandom: RandomNumberGenerator {
    private var state: UInt64

    init(seed: UInt64) {
        state = seed
    }

    mutating func next() -> UInt64 {
        state &+= 0x9e37_79b9_7f4a_7c15
        var value = state
        value = (value ^ (value >> 30)) &* 0xbf58_476d_1ce4_e5b9
        value = (value ^ (value >> 27)) &* 0x94d0_49bb_1331_11eb
        return value ^ (value >> 31)
    }
}
