import 'package:flutter_test/flutter_test.dart';
import 'package:grainwire_chess/main.dart';

void main() {
  testWidgets('says why it could not connect', (tester) async {
    await tester.pumpWidget(const ChessApp());
    await tester.enterText(find.bySemanticsLabel('Server'), 'http://not-a-websocket');
    await tester.tap(find.text('Create a game'));
    await tester.pump();
    expect(find.textContaining('must be a ws:// or wss:// address'), findsOneWidget);
  });
}
