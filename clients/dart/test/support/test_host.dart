import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:stream_channel/stream_channel.dart';

/// Starts tests/GrainWire.TestHost for a test file, which may run in a browser, and passes its control requests on.
///
/// The first message is the server's port. Then each `[id, path]` is answered with `[id, the response's text]`. The path
/// `stop` stops the server: the test runner ends this isolate without telling it, so the test file has to ask.
Future<void> hybridMain(StreamChannel<Object?> channel) async {
  final repository = Directory.current.uri.resolve('../../');
  final project = repository.resolve('tests/GrainWire.TestHost').toFilePath();
  // The runtime the server runs on: the test host is built for net10.0 and net11.0.
  final framework = Platform.environment['GRAINWIRE_TEST_FRAMEWORK'] ?? 'net11.0';
  final host = '$project/bin/Debug/$framework/GrainWire.TestHost.dll';
  if (!File(host).existsSync()) {
    final build = await Process.run('dotnet', ['build', project, '-f', framework, '-v', 'q']);
    if (build.exitCode != 0) throw StateError('Could not build tests/GrainWire.TestHost:\n${build.stdout}');
  }

  final probe = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final port = probe.port;
  await probe.close();
  final server = await Process.start('dotnet', [host, '--port', '$port']);
  unawaited(server.stdout.drain<void>());
  unawaited(stderr.addStream(server.stderr));

  final http = HttpClient();
  Future<String> send(String method, String path) async {
    final request = await http.openUrl(method, Uri.parse('http://127.0.0.1:$port/$path'));
    final response = await request.close();
    final text = await utf8.decodeStream(response);
    if (response.statusCode != HttpStatus.ok) throw StateError('$path failed: ${response.statusCode} $text');
    return text;
  }

  final waited = Stopwatch()..start();
  while (true) {
    try {
      await send('GET', 'health');
      break;
    } on Exception {
      if (waited.elapsed > const Duration(seconds: 90)) throw StateError('The test server did not start.');
      await Future<void>.delayed(const Duration(milliseconds: 250));
    }
  }

  channel.sink.add(port);
  await for (final message in channel.stream) {
    final [id as num, path as String] = message! as List<Object?>;
    if (path == 'stop') {
      http.close(force: true);
      server.kill();
      await server.exitCode;
      channel.sink.add([id, 'stopped']);
      return;
    }

    channel.sink.add([id, await send('POST', 'control/$path')]);
  }
}
