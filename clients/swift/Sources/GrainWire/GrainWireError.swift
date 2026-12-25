#if canImport(Darwin)
public import Foundation
#endif

/// What the calls of this library fail with. A call that is cancelled throws a `CancellationError`, data that does not fit
/// the type it is read as a `DecodingError`, and ``GrainWireClient/connect(url:token:options:onUserChannel:)`` also what the
/// app's token provider throws.
@nonexhaustive
public enum GrainWireError: Error, Sendable, Equatable {
    /// The room refused the request. Nothing changed. `code` is the room's code for the refusal, such as `rejected` or one of
    /// the app's own, and `reason` the room's words for it, when it gave any.
    case rejected(code: String, reason: String?)

    /// The request could not be processed. Nothing changed. `code` says what went wrong, such as `room-not-found` or
    /// `handler-error`, and `reason` more about it, when the server gave any.
    case failed(code: String, reason: String?)

    /// No reply arrived in time, or before the client was closed. The command may or may not have been applied: this is not a
    /// rejection. The room's next snapshot or events will show what happened. The server's logs name the command id.
    case outcomeUnknown(commandID: String)

    /// The request was not sent because there is no connection right now, or, for a `send`, because the room has not been joined
    /// again yet after a reconnect.
    case notConnected

    /// The request was not sent, and sending it again at once would not help: the server takes no message at the MQTT quality
    /// of service ``GrainWireOptions/commandQoS`` asks for, too many requests are waiting for their reply already, or too many
    /// messages wait for a slow connection. Nothing changed.
    case notSent(String)

    /// The room is closed for this client.
    case roomClosed(ClosedReason)

    /// The connection could not be made: the server refused it, did not answer, or speaks another version of the protocol.
    /// `reasonCode` is the MQTT reason code of a refusal by the server; nil when it was not the server that refused.
    case connectFailed(String, reasonCode: UInt8?)

    /// An argument or an option that the client does not take.
    case invalidArgument(String)
}

extension GrainWireError: CustomStringConvertible {
    public var description: String {
        switch self {
        case .rejected(let code, let reason): "The room refused the request: \(reason ?? code)"
        case .failed(let code, let reason): "The request could not be processed: \(code)\(reason.map { " (\($0))" } ?? "")"
        case .outcomeUnknown: "No reply arrived; the outcome of the request is unknown."
        case .notConnected: "Not connected."
        case .notSent(let message), .connectFailed(let message, _), .invalidArgument(let message): message
        case .roomClosed(let reason): "The room is closed (\(reason))."
        }
    }
}

#if canImport(Darwin)
extension GrainWireError: LocalizedError {
    public var errorDescription: String? { description }
}
#endif
