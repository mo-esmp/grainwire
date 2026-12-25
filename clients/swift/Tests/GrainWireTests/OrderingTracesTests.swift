import Foundation
import Testing

@testable import GrainWire

/// The files of docs/protocol-golden.
let goldenDirectory = URL(filePath: #filePath).appending(path: "../../../../../docs/protocol-golden").standardizedFileURL

/// The ordering traces that every client's tests run (docs/client-conformance.md says how to read them).
struct OrderingTracesTests {
    private static let directory = goldenDirectory.appending(path: "ordering")
    private static let tick = 10

    private struct Failure: Error, CustomStringConvertible {
        var description: String
    }

    @Test(arguments: [("stream.json", 22), ("history.json", 15), ("handler-queue.json", 7), ("random.json", 300)])
    func `C33 every ordering trace gives the app what it says`(file: String, count: Int) throws {
        let traces = try #require(try JSON(Data(contentsOf: Self.directory.appending(path: file)))["traces"]?.array)
        #expect(traces.count == count)
        for trace in traces { try run(trace) }
    }

    @Test
    func `every file of traces is run`() throws {
        let files = try FileManager.default.contentsOfDirectory(atPath: Self.directory.path())
        #expect(files.sorted() == ["handler-queue.json", "history.json", "random.json", "stream.json"])
    }

    @Test
    func `a trace that ends when something arrives is checked for the tick of that moment`() throws {
        // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
        let steps: [JSON] = [
            ["ms": 0, "snapshot": ["ri": "i1", "se": "e1", "at": 0], "gives": ["snapshot i1/e1/0"]],
            ["ms": 10, "event": ["ri": "i1", "se": "e1", "seq": 2]],
            ["ms": 260, "event": ["ri": "i1", "se": "e1", "seq": 3]],
        ]
        let error = try #require(throws: Failure.self) { try run(["name": "short", "steps": .array(steps)]) }
        #expect(error.description.hasPrefix("short: the tick at 260 ms, after the last step"))
        try run(["name": "whole", "steps": .array(steps + [["ms": 260, "gives": ["sync"]]])])
    }

    private func run(_ trace: JSON) throws {
        let name = trace["name"]?.string ?? ""
        var options = OrderingOptions()
        if let gapWait = trace["options"]?["gapWaitMs"]?.integer { options.gapWait = gapWait }
        if let syncInterval = trace["options"]?["syncIntervalMs"]?.integer { options.syncInterval = syncInterval }
        if let syncRetry = trace["options"]?["syncRetryMs"]?.integer { options.syncRetry = syncRetry }
        if let maxBuffered = trace["options"]?["maxBuffered"]?.integer { options.maxBuffered = maxBuffered }
        if let maxBytes = trace["options"]?["maxBufferedBytes"]?.integer { options.maxBufferedBytes = maxBytes }
        var engine = OrderingEngine(options, now: 0)
        var ticked = 0

        func same<Value: Equatable>(_ expected: Value, _ actual: Value, _ what: String) throws {
            if expected != actual { throw Failure(description: "\(name): \(what): expected \(expected), not \(actual)") }
        }

        // The client sleeps until nextTick, so that has to be the very moment at which a tick asks for a sync.
        func tick(_ now: Int) throws -> [OrderingAction] {
            let next = engine.nextTick
            let actions = engine.tick(now: now)
            try same(next.map { now >= $0 } ?? false, !actions.isEmpty, "nextTick is \(next ?? -1) at \(now) ms")
            return actions
        }

        // Every tick the trace does not mention gives nothing.
        func silent(until ms: Int, _ where: String) throws {
            while ticked + Self.tick <= ms {
                ticked += Self.tick
                try same([], shown(try tick(ticked)), "the tick at \(ticked) ms, \(`where`)")
            }
        }

        func apply(_ step: JSON, _ ms: Int) throws -> [OrderingAction] {
            if let fields = step["event"], case .event(var event) = try message("changed", fields) {
                // It counts for as many bytes as the trace says.
                event.size = fields["bytes"]?.integer ?? 0
                return engine.receive(event, now: ms)
            }
            if let snapshot = step["snapshot"], case .snapshot(let snapshot) = try message("$snapshot", snapshot) {
                return engine.receive(snapshot, now: ms)
            }
            if let resynced = step["resynced"] {
                let (ri, se) = (resynced["ri"]?.string, resynced["se"]?.string)
                return engine.confirmResynced(ri: ri, se: se, at: resynced["at"]?.integer, now: ms)
            }
            if step["inSync"] != nil { return engine.confirmInSync(now: ms) }
            if step["joined"] != nil {
                engine.expectBaseline(now: ms)
                return []
            }
            if let from = step["notGiven"]?.integer {
                engine.historyNotGiven(from: from)
                return []
            }
            ticked = ms
            return try tick(ms)
        }

        var last = 0
        for (index, step) in (try #require(trace["steps"]?.array)).enumerated() {
            last = try #require(step["ms"]?.integer)

            // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
            try silent(until: last - 1, "before step \(index)")
            let gives = step["gives"]?.array?.compactMap(\.string) ?? []
            try same(gives, shown(try apply(step, last)), "step \(index), at \(last) ms")
            if let current = step["current"] {
                let position = StreamPosition(
                    ri: current["ri"]?.string, se: current["se"]?.string, seq: current["seq"]?.integer ?? -1,
                    h: current["h"]?.integer)
                try same(position, engine.current, "after step \(index), at \(last) ms")
            }
        }

        // The tick of the last moment, when the last step is something that arrives.
        try silent(until: last, "after the last step")
    }

    /// The message as the wire has it, read by the client's own parser.
    private func message(_ type: String, _ fields: JSON) throws -> InboxMessage {
        var message = fields + ["t": .string(type), "room": "counter/r1"]
        if type == "$snapshot" {
            message = message + ["you": ["player": "p", "status": "online"]]
            if let missed = fields["missed"]?.array {
                message = message + ["missed": .array(missed.map { ["t": "said", "h": $0] })]
            }
        }
        return try #require(InboxMessage.read(message.data)).message
    }

    private func shown(_ actions: [OrderingAction]) -> [String] {
        actions.flatMap { action in
            switch action {
            case .sync: ["sync"]
            case .give(let event): ["event \(event.ri)/\(event.se)/\(event.seq)"]
            case .apply(let applied):
                applied.replayed.map { "replayed \($0.h)" } + [
                    "snapshot \(applied.snapshot.ri)/\(applied.snapshot.se)/\(applied.snapshot.at)"
                        + (applied.historyGap ? " gap" : "")
                ]
            }
        }
    }
}
