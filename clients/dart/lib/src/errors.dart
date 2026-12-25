import 'model.dart';

/// What the calls of this package fail with, apart from the errors for wrong arguments.
sealed class GrainWireException implements Exception {
  const GrainWireException(this.message);

  /// What happened, in words.
  final String message;

  @override
  String toString() => '$runtimeType: $message';
}

/// The room refused the request. Nothing changed.
final class RejectedException extends GrainWireException {
  /// Creates the exception from the reply of the room.
  const RejectedException(this.code, this.reason) : super(reason ?? code);

  /// The room's code for the refusal, such as `rejected` or one of the app's own.
  final String code;

  /// The room's words for it, when it gave any.
  final String? reason;
}

/// The request could not be processed. Nothing changed.
final class RoomException extends GrainWireException {
  /// Creates the exception from the reply of the room.
  const RoomException(this.code, this.reason) : super(reason ?? code);

  /// What went wrong, such as `room-not-found` or `handler-error`.
  final String code;

  /// More about it, when the server gave any.
  final String? reason;
}

/// No reply arrived in time, or before the client was closed. The command may or may not have been applied: this is not a
/// rejection. The room's next snapshot or events will show what happened.
final class OutcomeUnknownException extends GrainWireException {
  /// Creates the exception for the request with this command id.
  const OutcomeUnknownException(this.commandId) : super('No reply arrived; the outcome of the request is unknown.');

  /// The id the request was sent with. The server's logs name it.
  final String commandId;
}

/// The request was not sent because there is no connection right now, or, for a `send()`, because the room has not been
/// joined again yet after a reconnect.
final class NotConnectedException extends GrainWireException {
  /// Creates the exception.
  const NotConnectedException([super.message = 'Not connected.']);
}

/// The request was not sent, and sending it again at once would not help: the server takes no message at the MQTT QoS
/// of `commandQos`, or too many requests are waiting for their reply already, or too many messages for a slow
/// connection. Nothing changed.
final class NotSentException extends GrainWireException {
  /// Creates the exception.
  const NotSentException(super.message);
}

/// The room is closed for this client.
final class RoomClosedException extends GrainWireException {
  /// Creates the exception for a room that ended for [reason].
  RoomClosedException(this.reason) : super('The room is closed (${reason.name}).');

  /// Why the room ended for this client.
  final ClosedReason reason;
}

/// The connection could not be made: the server refused it, did not answer, or speaks another version of the protocol.
final class ConnectException extends GrainWireException {
  /// Creates the exception.
  const ConnectException(super.message, [this.reasonCode]);

  /// The MQTT reason code of a refusal by the server; null when it was not the server that refused.
  final int? reasonCode;
}
