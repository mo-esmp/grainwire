import 'package:test/test.dart';

/// The JSON files of docs/protocol-golden: the text of each, by its path in that directory. Call it in a test or in
/// `setUpAll`: the test runner does not allow it before.
Future<Map<String, String>> goldenFiles() async {
  final channel = spawnHybridUri('support/golden_server.dart');
  return (await channel.stream.first as Map).cast<String, String>();
}
