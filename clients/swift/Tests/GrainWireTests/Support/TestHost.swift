import Foundation
import NIOCore
import NIOPosix
import Testing

@testable import GrainWire

#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The real server the live tests run against: tests/GrainWire.TestHost, which also loses messages and cuts connections when
/// told to. One is started for the whole test run, and stopped when the process that runs the tests ends.
struct TestHost: Sendable {
    let port: Int

    /// The port of a server that runs already. A simulator cannot start one.
    private static let given = ProcessInfo.processInfo.environment["GRAINWIRE_TEST_PORT"].flatMap(Int.init)

    static let isAvailable: Bool = {
        #if os(macOS) || os(Linux)
        true
        #else
        given != nil
        #endif
    }()

    private static let started = Task { try await start() }

    static var shared: TestHost {
        get async throws { try await started.value }
    }

    var url: URL { url(port: port) }

    func url(port: Int) -> URL { URL(string: "ws://127.0.0.1:\(port)/mqtt")! }

    private static func start() async throws -> TestHost {
        if let given { return TestHost(port: given) }
        #if os(macOS) || os(Linux)
        // The test host is built for net10.0 and net11.0.
        let framework = ProcessInfo.processInfo.environment["GRAINWIRE_TEST_FRAMEWORK"] ?? "net11.0"
        let project = goldenDirectory.appending(path: "../../tests/GrainWire.TestHost").standardizedFileURL.path()
        let assembly = "\(project)/bin/Debug/\(framework)/GrainWire.TestHost.dll"
        if !FileManager.default.fileExists(atPath: assembly) {
            let build = try run("dotnet", "build", project, "-f", framework, "-v", "q")
            build.waitUntilExit()
            try #require(build.terminationStatus == 0, "could not build tests/GrainWire.TestHost")
        }

        // A port that was free a moment ago.
        let listener = try await ServerBootstrap(group: .singletonMultiThreadedEventLoopGroup)
            .bind(host: "127.0.0.1", port: 0).get()
        let port = try #require(listener.localAddress?.port)
        try await listener.close()

        let host = TestHost(port: port)
        let server = try run("dotnet", assembly, "--port", "\(port)")
        running.value = server.processIdentifier
        atexit { running.value.map { _ = kill($0, SIGKILL) } }
        let deadline = ContinuousClock.now + .seconds(90)
        while true {
            do {
                _ = try await host.ask("GET", "health")
                return host
            } catch {
                try #require(server.isRunning && ContinuousClock.now < deadline, "the test server did not start: \(error)")
                try await Task.sleep(for: .milliseconds(250))
            }
        }
        #else
        throw CocoaError(.featureUnsupported)
        #endif
    }

    /// A control request. Returns the server's answer.
    @discardableResult
    func control(_ path: String) async throws -> String { try await ask("POST", "control/\(path)") }

    /// Loses the next `count` messages of this type to the client.
    func drop(_ client: GrainWireClient, _ type: String, _ count: Int) async throws {
        try await control("drop?clientId=\(client.clientID)&type=\(type)&count=\(count)")
    }

    /// Cuts the client's connection, like a network failure.
    func disconnect(_ client: GrainWireClient) async throws {
        try await control("disconnect?clientId=\(client.clientID)")
    }

    /// Sends a user a notice from code on the server. Returns what became of it.
    func notify(_ player: String, _ game: String, keep: Bool, pad: Int = 0) async throws -> String {
        try await control("notify?player=\(player)&name=invite&game=\(game)&keep=\(keep)&pad=\(pad)")
    }

    private func ask(_ method: String, _ path: String) async throws -> String {
        var request = URLRequest(url: URL(string: "http://127.0.0.1:\(port)/\(path)")!, timeoutInterval: 10)
        request.httpMethod = method
        let (data, response) = try await URLSession.shared.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        try #require(status == 200, "\(path) was answered with \(status)")
        return String(decoding: data, as: UTF8.self)
    }
}

#if os(macOS) || os(Linux)
private let running = Box<Int32?>(nil)

/// Starts a program. What it writes is left out, except for errors.
@discardableResult
func run(_ arguments: String...) throws -> Process {
    let process = Process()
    process.executableURL = URL(filePath: "/usr/bin/env")
    process.arguments = arguments
    process.standardInput = FileHandle.nullDevice
    process.standardOutput = FileHandle.nullDevice
    try process.run()
    return process
}
#endif
