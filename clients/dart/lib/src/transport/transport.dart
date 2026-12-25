// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:typed_data';

/// What the server said when it accepted a connection.
typedef Accepted = ({Map<String, List<String>> properties, int maximumQos});

/// Where a connection goes, and who hears what happens on it.
final class TransportRequest {
  const TransportRequest({
    required this.url,
    required this.clientId,
    required this.keepAlive,
    required this.largestPacket,
    required this.onMessage,
    required this.onClosed,
  });

  final Uri url;
  final String clientId;
  final Duration keepAlive;

  /// The size of the largest MQTT packet to accept. The server is told, and a larger one ends the connection.
  final int largestPacket;

  /// Called with the payload of every message that arrives, in order.
  final void Function(Uint8List payload) onMessage;

  /// Called once when an open connection ends for another reason than [TransportConnection.close], with the MQTT reason
  /// code of the server's DISCONNECT if it sent one. No message comes after it.
  final void Function(int? reasonCode) onClosed;
}

/// Makes a connection object, without connecting it yet.
typedef Transport = TransportConnection Function(TransportRequest request);

/// One MQTT 5 connection over a WebSocket, from its opening to its end. All the client knows of its MQTT library, so
/// that the library can be replaced, and tests can stand in for the server.
abstract interface class TransportConnection {
  /// Connects and logs in. Throws ConnectException when that fails, or when [close] is called before it is done.
  Future<Accepted> open(String username, String? password);

  /// Subscribes to a topic. Throws ConnectException when the server refuses, or the connection ends first.
  Future<void> subscribe(String topic, int qos);

  /// Publishes JSON text. Does nothing on a connection that has just ended.
  void publish(String topic, String payload, int qos);

  /// How many published messages the server has not acknowledged yet.
  int get unacknowledged;

  /// Completes when the server has answered a ping.
  Future<void> ping();

  /// Ends the connection, whatever its state. Nothing is reported afterwards.
  void close();
}
