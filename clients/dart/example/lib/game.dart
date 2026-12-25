import 'package:flutter/foundation.dart';
import 'package:grainwire/grainwire.dart';

/// One game of chess: a copy of what the room says, which the widgets draw.
class Game extends ChangeNotifier {
  Game(this.client, this.room) {
    room
      ..onSnapshot((view, _) => _set(view as Map<String, dynamic>)) // After joining, reconnecting or catching up.
      ..on('started', (data, _) => _set({'status': 'playing', 'white': data['white'], 'black': data['black']}))
      ..on(
        'moved',
        (data, _) => _set({
          for (final field in ['fen', 'turn', 'check']) field: data[field],
          'lastFrom': data['from'],
          'lastTo': data['to'],
        }),
      )
      ..on('finished', (data, _) => _set({'status': 'finished', 'result': data['result'], 'reason': data['reason']}))
      ..onPresence((_) => notifyListeners())
      ..onClosed((info) => _say('The game was closed: ${info.message ?? info.reason.name}.'));
    client.onStateChange((_) => notifyListeners());
  }

  /// Connects, and joins the game [id]. With [create] the game is made first, and you play white.
  static Future<Game> open({required Uri url, required String name, required String id, required bool create}) async {
    final client = await GrainWireClient.connect(url: url, username: name, token: () => 'dev');
    try {
      return Game(client, await client.join('chess', id, create: create, options: create ? {'minutes': 10} : null));
    } on Object {
      client.close();
      rethrow;
    }
  }

  final GrainWireClient client;
  final Room room;
  final Map<String, dynamic> _view = {};

  /// The last thing to tell the player, such as why a move was refused.
  String notice = '';

  /// "white", "black" or "spectator".
  String? get seat => room.you?.role;
  String get status => _view['status'] as String;
  String get turn => _view['turn'] as String;
  bool get isMyTurn => status == 'playing' && turn == seat;
  String? get lastFrom => _view['lastFrom'] as String?;
  String? get lastTo => _view['lastTo'] as String?;

  /// The pieces by square, such as "e2" to "P". White pieces are upper case.
  Map<String, String> get pieces {
    final pieces = <String, String>{};
    final ranks = (_view['fen'] as String).split(' ').first.split('/');
    for (final (row, rank) in ranks.indexed) {
      var file = 0;
      for (final letter in rank.split('')) {
        if (int.tryParse(letter) case final empty?) {
          file += empty;
        } else {
          pieces['${'abcdefgh'[file++]}${8 - row}'] = letter;
        }
      }
    }

    return pieces;
  }

  /// One line about the game and the connection.
  String get summary {
    if (client.state != ClientState.connected) return 'Reconnecting…';
    if (status == 'waiting') return 'Waiting for an opponent';
    if (status == 'finished') return 'Finished: ${_view['result']} (${_view['reason']})';
    final opponent = room.members.where((m) => m.role == (seat == 'white' ? 'black' : 'white')).firstOrNull;
    if (opponent?.status == PresenceStatus.reconnecting) return '${opponent!.player} lost the connection';
    final check = _view['check'] == true ? ', check' : '';
    return '${isMyTurn ? 'Your turn' : 'Waiting for $turn'}$check';
  }

  /// Plays a move. The room decides whether it is legal, and the board changes with the event that follows.
  Future<void> move(String from, String to) async {
    // A pawn that reaches the last rank becomes a queen here. A full client asks.
    final promotes = pieces[from]?.toLowerCase() == 'p' && (to.endsWith('8') || to.endsWith('1'));
    _say('');
    try {
      await room.request('move', {'from': from, 'to': to, if (promotes) 'promotion': 'q'});
    } on RejectedException catch (error) {
      _say(error.reason ?? error.code);
    } on OutcomeUnknownException {
      await room.sync(); // Nobody knows whether the move was played: look at the game.
    } on GrainWireException {
      _say('Not sent. Try again in a moment.');
    }
  }

  @override
  void dispose() {
    client.close();
    super.dispose();
  }

  void _set(Map<String, dynamic> changes) {
    _view.addAll(changes);
    notifyListeners();
  }

  void _say(String text) {
    notice = text;
    notifyListeners();
  }
}
