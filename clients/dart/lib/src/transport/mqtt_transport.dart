// ignore_for_file: public_member_api_docs, not part of the package's API

import 'dart:async';
import 'dart:typed_data';

import 'package:mqtt5_client/mqtt5_client.dart';

import '../errors.dart';
import 'library_client.dart';
import 'library_client_io.dart' if (dart.library.js_interop) 'library_client_web.dart';
import 'transport.dart';

/// Opens connections with `package:mqtt5_client`: on `dart:io`'s WebSocket, or on the browser's.
TransportConnection mqttTransport(TransportRequest request) => _MqttConnection(request);

final class _MqttConnection implements TransportConnection {
  _MqttConnection(this._request)
    : _client = createLibraryClient(
        _request.url.toString(),
        _request.clientId,
        // The library always sets a port on the address, so the default one has to be named.
        _request.url.hasPort ? _request.url.port : (_request.url.scheme == 'wss' ? 443 : 80),
      ) {
    _client
      ..websocketProtocols = const ['mqtt']
      ..autoReconnect = false
      ..keepAlivePeriod = _request.keepAlive.inSeconds
      ..disconnectOnNoResponsePeriod = _pingTimeout
      ..connectionMessage = ConnectMessage(() => _client.limitPackets(_request.largestPacket, _tooLarge))
          .withClientIdentifier(_request.clientId)
          .withMaximumMessageSize(_request.largestPacket)
          .keepAliveFor(_request.keepAlive.inSeconds)
          .startClean()
      ..onDisconnected = _disconnected;
  }

  /// How many seconds the answer to a keep-alive ping may take before the connection counts as lost.
  static const _pingTimeout = 15;

  final TransportRequest _request;
  final LibraryClient _client;
  Completer<void>? _subscribing;
  bool _open = false;
  bool _ending = false;
  bool _ended = false;

  /// Set when the server went over the largest packet.
  ConnectException? _broken;

  @override
  Future<Accepted> open(String username, String? password) async {
    try {
      await _client.connect(username, password);
    } on Exception catch (error) {
      throw _broken ?? _refusal() ?? ConnectException('Could not connect: $error');
    }

    final status = _client.connectionStatus;
    if (_ended || status == null || status.state != MqttConnectionState.connected) {
      throw _broken ?? _refusal() ?? const ConnectException('The connection was closed while connecting.');
    }

    _open = true;
    _client.updates?.listen(_received);
    final header = status.connectAckMessage.variableHeader;
    final properties = <String, List<String>>{};
    for (final property in header?.userProperty ?? const <MqttUserProperty>[]) {
      if ((property.pairName, property.pairValue) case (final String name, final String value)) {
        (properties[name] ??= []).add(value);
      }
    }

    return (properties: properties, maximumQos: header?.maximumQos ?? 2);
  }

  @override
  Future<void> subscribe(String topic, int qos) {
    final subscribing = _subscribing = Completer<void>();
    _client
      ..onSubscribed = (_) {
        if (!subscribing.isCompleted) subscribing.complete();
      }
      ..onSubscribeFail = (_) {
        if (!subscribing.isCompleted) {
          subscribing.completeError(const ConnectException('The server refused the inbox subscription.'));
        }
      };
    if (_isConnected) {
      _client.subscribe(topic, MqttQos.values[qos]);
    } else {
      subscribing.completeError(_endedEarly);
    }

    return subscribing.future;
  }

  @override
  void publish(String topic, String payload, int qos) {
    // The library knows that a connection has ended a moment before it reports it. What is published in between is
    // lost, like anything that was on its way.
    if (!_isConnected) return;
    final builder = MqttPayloadBuilder()..addUTF8String(payload);
    _client.publishMessage(topic, MqttQos.values[qos], builder.payload!);
  }

  @override
  int get unacknowledged => _client.unacknowledged;

  @override
  Future<void> ping() {
    final answered = Completer<void>();
    _client.pongCallback = () {
      if (!answered.isCompleted) answered.complete();
    };
    if (_isConnected) _client.ping();
    return answered.future;
  }

  @override
  void close() {
    if (_ended) return;
    _ended = true;
    _failSubscription();
    _client.end();
  }

  bool get _isConnected => !_ended && _client.connectionStatus?.state == MqttConnectionState.connected;

  static const _endedEarly = ConnectException('The connection ended while connecting.');

  void _received(List<MqttReceivedMessage<MqttMessage>> messages) {
    for (final MqttReceivedMessage(:payload) in messages) {
      if (_ended || payload is! MqttPublishMessage) continue;
      final bytes = payload.payload.message;
      if (bytes != null) _request.onMessage(Uint8List.sublistView(bytes.buffer.asUint8List(), 0, bytes.length));
    }
  }

  /// The server sent a packet that is larger than the client accepts. What came before it is given to the client.
  void _tooLarge(int size) {
    _broken = ConnectException(
      'The server sent a message of $size bytes, and maxIncomingMessageBytes is ${_request.largestPacket}.',
    );
    Timer.run(() {
      if (_ended) return;
      final wasOpen = _open;
      close();
      if (wasOpen) _request.onClosed(null);
    });
  }

  /// The library reports the end of a connection that the server closed twice: when the socket has closed, and when it
  /// reads the server's DISCONNECT, which arrived before. Only the second report has the reason. Both come before the
  /// next turn of the event loop.
  void _disconnected() {
    if (_ending || _ended) return;
    _ending = true;
    Timer.run(() {
      if (_ended) return;
      _ended = true;
      final reason = _disconnectReason();
      _failSubscription();
      _client.end();
      if (_open) _request.onClosed(reason);
    });
  }

  int? _disconnectReason() {
    final status = _client.connectionStatus;
    // The message is a late field, which is set for this origin only.
    if (status == null || status.disconnectionOrigin != MqttDisconnectionOrigin.brokerSolicited) return null;
    final reason = status.disconnectMessage.reasonCode;
    return reason == null ? null : MqttDisconnectReasonCodeSupport.mqttDisconnectReasonCode.asInt(reason);
  }

  /// The server's answer to the login when it was a refusal.
  ConnectException? _refusal() {
    final status = _client.connectionStatus;
    final reason = status?.reasonCode;
    final code = reason == null ? null : MqttConnectReasonCodeSupport.mqttConnectReasonCode.asInt(reason);
    if (code == null || code < 0x80 || reason == MqttConnectReasonCode.notSet) return null;
    final words = status?.reasonString;
    return ConnectException(
      'The server refused the connection: ${reason!.name}${words == null || words.isEmpty ? '' : ' ($words)'}.',
      code,
    );
  }

  void _failSubscription() {
    final subscribing = _subscribing;
    if (subscribing != null && !subscribing.isCompleted) subscribing.completeError(_endedEarly);
  }
}
