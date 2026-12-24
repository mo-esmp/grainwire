import 'dart:math';

import 'package:material_ui/material_ui.dart';
import 'package:grainwire/grainwire.dart';

import 'game.dart';

void main() => runApp(const ChessApp());

class ChessApp extends StatelessWidget {
  const ChessApp({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'GrainWire Chess',
    theme: ThemeData(colorSchemeSeed: Colors.teal, brightness: Brightness.dark),
    home: const HomePage(),
  );
}

/// Asks for the server, a name and a game.
class HomePage extends StatefulWidget {
  const HomePage({super.key});

  @override
  State<HomePage> createState() => _HomePageState();
}

class _HomePageState extends State<HomePage> {
  final _url = TextEditingController(text: 'ws://localhost:5200/mqtt');
  final _name = TextEditingController(text: 'guest-${Random().nextInt(9000) + 1000}');
  final _id = TextEditingController();
  bool _connecting = false;

  Future<void> _open({required bool create}) async {
    if (create) _id.text = [for (var i = 0; i < 16; i++) Random.secure().nextInt(16).toRadixString(16)].join();
    setState(() => _connecting = true);
    try {
      final game = await Game.open(
        url: Uri.parse(_url.text.trim()),
        name: _name.text.trim(),
        id: _id.text.trim(),
        create: create,
      );
      if (!mounted) return game.dispose();
      await Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => GamePage(game, title: _id.text)));
    } on Object catch (error) {
      if (!mounted) return;
      final text = error is GrainWireException || error is ArgumentError ? '$error' : 'Could not open the game.';
      ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(text)));
    } finally {
      if (mounted) setState(() => _connecting = false);
    }
  }

  @override
  void dispose() {
    _url.dispose();
    _name.dispose();
    _id.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('GrainWire Chess')),
    body: ListView(
      padding: const EdgeInsets.all(24),
      children: [
        TextField(
          controller: _url,
          decoration: const InputDecoration(labelText: 'Server'),
        ),
        TextField(
          controller: _name,
          decoration: const InputDecoration(labelText: 'Your name'),
        ),
        const SizedBox(height: 24),
        FilledButton(onPressed: _connecting ? null : () => _open(create: true), child: const Text('Create a game')),
        const SizedBox(height: 24),
        TextField(
          controller: _id,
          decoration: const InputDecoration(labelText: 'Or the id of a game'),
        ),
        const SizedBox(height: 12),
        OutlinedButton(onPressed: _connecting ? null : () => _open(create: false), child: const Text('Join it')),
      ],
    ),
  );
}

/// The board of one game. Leaving the page closes the connection.
class GamePage extends StatefulWidget {
  const GamePage(this.game, {required this.title, super.key});

  final Game game;
  final String title;

  @override
  State<GamePage> createState() => _GamePageState();
}

class _GamePageState extends State<GamePage> {
  late final AppLifecycleListener _lifecycle;
  String? _selected;

  Game get _game => widget.game;

  @override
  void initState() {
    super.initState();

    // A phone suspends an app in the background, and its connection dies unseen. So it is closed before, and opened
    // again on return. The seat is kept for the room's grace period, which is 60 seconds in the chess sample.
    _lifecycle = AppLifecycleListener(onPause: _game.client.pause, onRestart: _game.client.resume);
  }

  @override
  void dispose() {
    _lifecycle.dispose();
    _game.dispose();
    super.dispose();
  }

  void _tap(String square) {
    final from = _selected;
    if (from != null && from != square) _game.move(from, square);
    final piece = _game.pieces[square];
    final mine = piece != null && (piece == piece.toUpperCase()) == (_game.seat == 'white');
    setState(() => _selected = from == null && _game.isMyTurn && mine ? square : null);
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: SelectableText(widget.title)),
    body: ListenableBuilder(
      listenable: _game,
      builder: (context, _) => Column(
        children: [
          Padding(padding: const EdgeInsets.all(16), child: Text(_game.summary)),
          Flexible(child: AspectRatio(aspectRatio: 1, child: _board())),
          Padding(padding: const EdgeInsets.all(16), child: Text(_game.notice)),
        ],
      ),
    ),
  );

  Widget _board() {
    final pieces = _game.pieces;
    final ranks = [for (var rank = 8; rank >= 1; rank--) rank];
    final files = 'abcdefgh'.split('');
    final black = _game.seat == 'black';
    return Column(
      children: [
        for (final rank in black ? ranks.reversed : ranks)
          Expanded(
            child: Row(
              children: [
                for (final file in black ? files.reversed : files)
                  Expanded(child: _square('$file$rank', pieces['$file$rank'], (files.indexOf(file) + rank).isEven)),
              ],
            ),
          ),
      ],
    );
  }

  Widget _square(String name, String? piece, bool light) {
    final color = name == _selected
        ? Colors.amber
        : name == _game.lastFrom || name == _game.lastTo
        ? Colors.teal.shade700
        : light
        ? Colors.blueGrey.shade400
        : Colors.blueGrey.shade700;
    return GestureDetector(
      key: ValueKey(name),
      onTap: () => _tap(name),
      child: ColoredBox(
        color: color,
        child: SizedBox.expand(
          child: piece == null
              ? null
              : FittedBox(
                  child: Text(
                    const {'k': '♚', 'q': '♛', 'r': '♜', 'b': '♝', 'n': '♞', 'p': '♟'}[piece.toLowerCase()]!,
                    style: TextStyle(color: piece == piece.toUpperCase() ? Colors.white : Colors.black),
                  ),
                ),
        ),
      ),
    );
  }
}
