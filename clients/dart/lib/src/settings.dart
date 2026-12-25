// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:async';

/// The options of a client, checked. Times are in milliseconds.
final class Settings {
  Settings({
    required this.url,
    this.token,
    this.username = 'token',
    this.clientId,
    Duration syncInterval = const Duration(seconds: 15),
    Duration gapWait = const Duration(milliseconds: 250),
    Duration requestTimeout = const Duration(seconds: 15),
    Duration retryInterval = const Duration(seconds: 3),
    Duration reconnectDelay = const Duration(milliseconds: 500),
    Duration maxReconnectDelay = const Duration(seconds: 15),
    this.connectTimeout = const Duration(seconds: 10),
    this.maxIncomingMessageBytes = 1048576,
    this.commandQos = 1,
    this.inboxQos = 0,
  }) : syncInterval = _positive(syncInterval, 'syncInterval'),
       gapWait = _positive(gapWait, 'gapWait'),
       requestTimeout = patience(requestTimeout, 'requestTimeout'),
       retryInterval = _positive(retryInterval, 'retryInterval'),
       reconnectDelay = _positive(reconnectDelay, 'reconnectDelay'),
       maxReconnectDelay = _positive(maxReconnectDelay, 'maxReconnectDelay') {
    if ((url.scheme != 'ws' && url.scheme != 'wss') || url.host.isEmpty) {
      throw ArgumentError.value(url, 'url', 'must be a ws:// or wss:// address');
    }

    _positive(connectTimeout, 'connectTimeout');
    RangeError.checkValueInInterval(maxIncomingMessageBytes, 4096, 268435460, 'maxIncomingMessageBytes');
    RangeError.checkValueInInterval(commandQos, 1, 2, 'commandQos');
    RangeError.checkValueInInterval(inboxQos, 0, 2, 'inboxQos');
  }

  final Uri url;
  final FutureOr<String?> Function()? token;
  final String username;
  final String? clientId;
  final int syncInterval;
  final int gapWait;
  final int requestTimeout;
  final int retryInterval;
  final int reconnectDelay;
  final int maxReconnectDelay;
  final Duration connectTimeout;

  /// The largest MQTT packet the client accepts.
  final int maxIncomingMessageBytes;
  final int commandQos;
  final int inboxQos;

  /// How long a request may wait for its reply. It is sent again until then, and the server remembers a command id for 10
  /// minutes: a command that is sent again later than that would run a second time.
  static int patience(Duration value, String name) {
    if (value > const Duration(minutes: 5)) throw ArgumentError.value(value, name, 'must be 5 minutes or less');
    return _positive(value, name);
  }

  static int _positive(Duration value, String name) {
    if (value < const Duration(milliseconds: 1)) {
      throw ArgumentError.value(value, name, 'must be a millisecond or more');
    }
    return value.inMilliseconds;
  }
}
