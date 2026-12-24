// ignore_for_file: public_member_api_docs, not part of the package's API

import 'package:mqtt5_client/mqtt5_server_client.dart';

import 'library_client.dart';

LibraryClient createLibraryClient(String url, String clientId, int port) => _IoClient(url, clientId, port);

final class _IoClient extends MqttServerClient with LibraryClient {
  _IoClient(super.server, super.clientIdentifier, super.port) : super.withPort(maxConnectionAttempts: 1) {
    useWebSocket = true;
  }
}
