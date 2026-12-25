package dev.grainwire

/** What the calls of this library fail with, apart from the exceptions for wrong arguments. */
public sealed class GrainWireException(message: String, cause: Throwable? = null) : Exception(message, cause)

/**
 * The room refused the request. Nothing changed.
 *
 * @property code The room's code for the refusal, such as `rejected` or one of the app's own.
 * @property reason The room's words for it, when it gave any.
 */
public class RejectedException(public val code: String, public val reason: String?) :
    GrainWireException(reason ?: code)

/**
 * The request could not be processed. Nothing changed.
 *
 * @property code What went wrong, such as `room-not-found` or `handler-error`.
 * @property reason More about it, when the server gave any.
 */
public class RoomException(public val code: String, public val reason: String?) : GrainWireException(reason ?: code)

/**
 * No reply arrived in time, or before the client was closed. The command may or may not have been applied: this is not a
 * rejection. The room's next snapshot or events will show what happened.
 *
 * @property commandId The id the request was sent with. The server's logs name it.
 */
public class OutcomeUnknownException(public val commandId: String) :
    GrainWireException("No reply arrived; the outcome of the request is unknown.")

/**
 * The request was not sent because there is no connection right now, or, for a `send()`, because the room has not been
 * joined again yet after a reconnect.
 */
public class NotConnectedException internal constructor(message: String) : GrainWireException(message) {
    public constructor() : this("Not connected.")
}

/**
 * The request was not sent, and sending it again at once would not help: the server takes no message at the MQTT QoS of
 * `commandQos`, or too many requests are waiting for their reply already, or too many messages for a slow connection.
 * Nothing changed.
 */
public class NotSentException(message: String) : GrainWireException(message)

/**
 * The room is closed for this client.
 *
 * @property reason Why the room ended for this client.
 */
public class RoomClosedException(public val reason: ClosedReason) : GrainWireException("The room is closed ($reason).")

/**
 * The connection could not be made: the server refused it, did not answer, or speaks another version of the protocol.
 *
 * @property reasonCode The MQTT reason code of a refusal by the server; null when it was not the server that refused.
 */
public class ConnectException(message: String, public val reasonCode: Int? = null, cause: Throwable? = null) :
    GrainWireException(message, cause)
