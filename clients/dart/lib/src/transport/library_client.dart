// ignore_for_file: public_member_api_docs, not part of the package's API

import 'package:mqtt5_client/mqtt5_client.dart';

/// The library's client, with two things it leaves to its subclasses.
mixin LibraryClient on MqttClient {
  /// Sends a ping now, whatever the keep-alive does. The answer calls [pongCallback].
  void ping() => (connectionHandler as MqttIConnectionHandler?)?.sendMessage(MqttPingRequestMessage());

  /// Disconnects and closes the socket. The library's own disconnect leaves the socket to the server, which cannot
  /// close it when the network is gone.
  void end() {
    // ignore: avoid_dynamic_calls, the library has no type for it
    final connection = connectionHandler?.connection;
    disconnect();
    // ignore: avoid_dynamic_calls, the library has no type for it
    connection?.disconnect(auto: true);
  }
}
