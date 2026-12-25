#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif

/// Makes connections. The only way the client reaches the network.
protocol Transport: Sendable {
    /// A connection that is not open yet.
    func makeConnection(_ request: TransportRequest) -> any TransportConnection
}

/// What a connection needs to know.
struct TransportRequest: Sendable {
    var url: URL
    var clientID: String
    var username: String
    var password: String?
    var keepAlive: Duration
    /// How long the network and the server may take to accept the connection.
    var connectTimeout: Duration
    /// The size of the largest MQTT packet to accept. The server is told, and a larger one ends the connection.
    var largestPacket: Int
    /// Called with the payloads of messages that arrived together, one call at a time and in order, from any thread. The function
    /// that comes with them is to be called once they are dealt with: when too much waits for that, nothing more is read.
    var onMessages: @Sendable ([Data], _ handled: @escaping @Sendable () -> Void) -> Void
    /// Called once when an open connection has ended without ``TransportConnection/close()``, from any thread, after the last
    /// message; with the reason code of the server's DISCONNECT, if it sent one.
    var onClosed: @Sendable (UInt8?) -> Void
}

/// What the server said when it accepted a connection.
struct Accepted: Sendable {
    /// The user properties. A name can come more than once.
    var properties: [(name: String, value: String)]
    /// The highest QoS the server takes messages at.
    var maximumQoS: Int
}

/// One connection to the server: never opened a second time.
protocol TransportConnection: AnyObject, Sendable {
    /// Connects, logs in, and subscribes to the topic everything for the client is sent to. Throws
    /// ``GrainWireError/connectFailed(_:reasonCode:)`` when that fails, or when ``close()`` is called.
    ///
    /// - Parameter accept: Called when the server has accepted the login, before the subscription. What it throws ends the
    ///   connection, and is thrown here.
    func open(inbox topic: String, qos: Int, accept: @escaping @Sendable (Accepted) throws -> Void) async throws -> Accepted

    /// Sends a message after those that were sent before it. It is lost when the connection has ended.
    ///
    /// Returns false, and does not take the message, when `limit` or more of those taken before are still waiting to be sent, or
    /// for the server to acknowledge them. One that was taken is never given up for another, but it is left out when it is not
    /// sent within its `patience`.
    func publish(_ topic: String, _ payload: Data, qos: Int, limit: Int, patience: Duration?) -> Bool

    /// Asks the server for a sign of life. Returns when it has answered; may never return when it does not. Throws when the
    /// connection has ended.
    func probe() async throws

    /// Ends the connection. Nothing of it reaches the client afterwards.
    func close()
}
