import 'dart:async';
import 'dart:io';

import 'package:stream_channel/stream_channel.dart';

/// Reads the files of docs/protocol-golden for a test file, which may run in a browser and cannot read them there. Sends one
/// message: the text of each file, by its path in that directory.
void hybridMain(StreamChannel<Object?> channel) {
  final directory = Directory.current.uri.resolve('../../docs/protocol-golden/');
  channel.sink.add({
    for (final entry in Directory.fromUri(directory).listSync(recursive: true))
      if (entry is File && entry.path.endsWith('.json'))
        entry.uri.path.substring(directory.path.length): entry.readAsStringSync(),
  });
  unawaited(channel.sink.close());
}
