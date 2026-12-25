#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

typealias TokenProvider = @concurrent @Sendable () async throws -> String?

/// The options of a client, checked. Times are in milliseconds.
struct Settings: Sendable {
    let url: URL
    let token: TokenProvider?
    let username: String
    let clientID: String
    let syncInterval: Int
    let gapWait: Int
    let requestTimeout: Int
    let retryInterval: Int
    let reconnectDelay: Int
    let maxReconnectDelay: Int
    let connectTimeout: Int
    let commandQoS: Int
    let inboxQoS: Int
    let maxPendingHandlerCalls: Int
    let maxIncomingMessageBytes: Int
    let onHandlerError: @Sendable (any Error) -> Void
    let encoder: JSONEncoder
    let decoder: JSONDecoder

    /// The most bytes that may wait for the app, and in each room for a missing event: a few of the largest messages, so that
    /// one of them never fills it alone.
    var maxWaitingBytes: Int { 16 * maxIncomingMessageBytes }

    init(url: URL, token: TokenProvider?, options: GrainWireOptions) throws {
        guard ["ws", "wss"].contains(url.scheme?.lowercased()), url.host()?.isEmpty == false else {
            throw GrainWireError.invalidArgument("url must be a ws:// or wss:// address, not \(url)")
        }
        guard 1...2 ~= options.commandQoS else {
            throw GrainWireError.invalidArgument("commandQoS must be 1 or 2, not \(options.commandQoS)")
        }
        guard 0...2 ~= options.inboxQoS else {
            throw GrainWireError.invalidArgument("inboxQoS must be 0, 1 or 2, not \(options.inboxQoS)")
        }
        guard options.maxPendingHandlerCalls > 0 else {
            throw GrainWireError.invalidArgument(
                "maxPendingHandlerCalls must be positive, not \(options.maxPendingHandlerCalls)")
        }
        guard 4_096...268_435_460 ~= options.maxIncomingMessageBytes else {
            throw GrainWireError.invalidArgument(
                "maxIncomingMessageBytes must be 4096 to 268435460, not \(options.maxIncomingMessageBytes)")
        }
        self.url = url
        self.token = token
        username = options.username
        clientID = options.clientID ?? newID()
        syncInterval = try options.syncInterval.milliseconds(for: "syncInterval")
        gapWait = try options.gapWait.milliseconds(for: "gapWait")
        requestTimeout = try options.requestTimeout.patience(for: "requestTimeout")
        retryInterval = try options.retryInterval.milliseconds(for: "retryInterval")
        reconnectDelay = try options.reconnectDelay.milliseconds(for: "reconnectDelay")
        maxReconnectDelay = try options.maxReconnectDelay.milliseconds(for: "maxReconnectDelay")
        connectTimeout = try options.connectTimeout.milliseconds(for: "connectTimeout")
        commandQoS = options.commandQoS
        inboxQoS = options.inboxQoS
        maxPendingHandlerCalls = options.maxPendingHandlerCalls
        maxIncomingMessageBytes = options.maxIncomingMessageBytes
        onHandlerError = options.onHandlerError
        encoder = options.encoder
        decoder = options.decoder
    }
}

extension Duration {
    /// This time in milliseconds, as the wait of a request for its reply. The request is sent again until then, and the server
    /// remembers a command id for 10 minutes: a command that is sent again later than that would run a second time.
    func patience(for name: String) throws -> Int {
        guard self <= .seconds(300) else {
            throw GrainWireError.invalidArgument("\(name) must be 5 minutes or less, not \(self)")
        }
        return try milliseconds(for: name)
    }

    /// This time in milliseconds. Throws ``GrainWireError/invalidArgument(_:)`` when it is less than one.
    func milliseconds(for name: String) throws -> Int {
        let milliseconds = self / .milliseconds(1)
        guard milliseconds >= 1 else {
            throw GrainWireError.invalidArgument("\(name) must be a millisecond or more, not \(self)")
        }
        // A year stands for any longer wait.
        return Int(min(milliseconds, 31_536_000_000))
    }
}
