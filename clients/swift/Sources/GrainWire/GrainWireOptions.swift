#if canImport(FoundationEssentials)
public import FoundationEssentials
#else
public import Foundation
#endif
#if canImport(os)
import os
#elseif canImport(Glibc)
import Glibc
#elseif canImport(Musl)
import Musl
#endif

/// How a client connects and behaves. A client that is connected keeps what it was given.
public struct GrainWireOptions: Sendable {
    /// The MQTT user name. What it means is up to the server's authenticator.
    public var username = "token"

    /// The MQTT client id. A random one when it is nil.
    public var clientID: String?

    /// A room that has been silent this long is checked against the server.
    public var syncInterval: Duration = .seconds(15)

    /// How long to wait for a missing event before asking for a snapshot.
    public var gapWait: Duration = .milliseconds(250)

    /// How long a request waits for a reply before it fails with ``GrainWireError/outcomeUnknown(commandID:)``: 5 minutes at
    /// most, since it is sent again until then, and the server remembers a command for 10 minutes only.
    public var requestTimeout: Duration = .seconds(15)

    /// How often a request without a reply is sent again, with the same command id.
    public var retryInterval: Duration = .seconds(3)

    /// The wait before the first try to reconnect. It doubles with every try, up to ``maxReconnectDelay``, and starts again
    /// once a connection has lasted as long as ``maxReconnectDelay``, or when the server closed it because its token expired.
    public var reconnectDelay: Duration = .milliseconds(500)

    /// The longest wait between two tries to reconnect.
    public var maxReconnectDelay: Duration = .seconds(15)

    /// How long one attempt to connect may take, the token provider included.
    public var connectTimeout: Duration = .seconds(10)

    /// The MQTT quality of service requests are published with, 1 or 2. A level holds inside one connection only: a higher one
    /// costs more packets and adds no guarantee across reconnects, which come from command ids and sequence numbers.
    public var commandQoS = 1

    /// The highest MQTT quality of service the server may deliver at, 0 to 2. See ``commandQoS``.
    public var inboxQoS = 0

    /// How many handler calls may wait for the app. Once this many wait, a room skips ahead: it calls no handlers for its events
    /// until the app has caught up, and then carries on from a fresh snapshot, as after a reconnect. Events the room keeps are
    /// not lost: they are replayed before that snapshot.
    public var maxPendingHandlerCalls = 1000

    /// The largest MQTT packet the client accepts, which bounds the largest snapshot, event or reply: 4,096 to 268,435,460
    /// bytes. The server is told the limit. A larger packet ends the connection, and the client reconnects. The messages that
    /// wait for a slow app have 16 times as many bytes at most, and so have the events of a room that wait for a missing one.
    public var maxIncomingMessageBytes = 1_048_576

    /// Writes what the app sends.
    public var encoder = JSONEncoder()

    /// Reads the data of events, views and replies.
    public var decoder = JSONDecoder()

    /// Called when a handler throws, or when an event's data does not fit the type a handler asks for. The client carries on
    /// with the next handler. Unless the app sets this, the error is written to the log on Apple's systems, and to the
    /// standard error elsewhere.
    public var onHandlerError: @Sendable (any Error) -> Void = { error in
        #if canImport(os)
        Logger(subsystem: "dev.grainwire", category: "handlers").error("A handler failed: \(error)")
        #else
        let line = Array("GrainWire: a handler failed: \(error)\n".utf8)
        _ = line.withUnsafeBytes { write(STDERR_FILENO, $0.baseAddress, $0.count) }
        #endif
    }

    public init() {}
}
