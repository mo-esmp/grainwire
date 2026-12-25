// ignore_for_file: public_member_api_docs, not part of the package's API

import 'package:mqtt5_client/mqtt5_client.dart';

/// The CONNECT message, which the library writes when it has opened the connection.
final class ConnectMessage extends MqttConnectMessage {
  ConnectMessage(this._onWrite);

  final void Function() _onWrite;

  @override
  void writeTo(MqttByteBuffer messageStream) {
    _onWrite();
    super.writeTo(messageStream);
  }
}

/// Where the library collects what arrives, until a packet is complete.
final class _LimitedBuffer extends MqttByteBuffer {
  _LimitedBuffer(this._largest, this._onTooLarge) : super.fromList(const []);

  final int _largest;
  final void Function(int size) _onTooLarge;
  bool _over = false;

  @override
  void addAll(List<int> data) {
    if (!_over) super.addAll(data);
  }

  @override
  bool isMessageAvailable() {
    if (_over) return false;
    final available = super.isMessageAvailable();
    final size = _announcedSize();
    if (size == null || size <= _largest) return available;
    _over = true;
    buffer!.clear();
    reset();
    _onTooLarge(size);
    return false;
  }

  /// The size of the next packet, as far as its length has arrived. Null while there is none.
  int? _announcedSize() {
    final bytes = buffer!;
    var length = 0;
    for (var i = 1, unit = 1; i <= 4 && position + i < bytes.length; i++, unit *= 128) {
      final byte = bytes[position + i];
      length += (byte & 0x7f) * unit;
      if (byte < 0x80) return 1 + i + length;
    }

    return null;
  }
}

/// The library's client, with four things it leaves to its subclasses.
mixin LibraryClient on MqttClient {
  /// Sends a ping now, whatever the keep-alive does. The answer calls [pongCallback].
  void ping() => (connectionHandler as MqttIConnectionHandler?)?.sendMessage(MqttPingRequestMessage());

  /// How many published messages the server has not acknowledged yet.
  int get unacknowledged => publishingManager?.publishedMessages.length ?? 0;

  /// Calls [onTooLarge] with the size of a packet that is larger than [largest] bytes as soon as its length has arrived,
  /// and reads nothing after that. The library itself takes a packet of any size. To be called when the connection is
  /// open and nothing has arrived on it yet.
  void limitPackets(int largest, void Function(int size) onTooLarge) {
    // ignore: avoid_dynamic_calls, the library has no type for it
    connectionHandler?.connection.messageStream = _LimitedBuffer(largest, onTooLarge);
  }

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
