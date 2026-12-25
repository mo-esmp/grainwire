part of 'client.dart';

/// This user's channel: notices the server sends the user outside any room (`IRoomCommands.SendToUserAsync` on the
/// server), such as an invite or a message in a chat the user does not have open. Every connection of the user that has
/// the channel open gets them, in order, each once. Get it from [GrainWireClient.user] or `onUserChannel`; there is
/// nothing to join or leave.
///
/// The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new
/// client gets the notices the server still keeps for the user, and a client that comes back gets those kept since it
/// left, marked as replayed, before newer ones. One catch-up carries at most 100 notices; `historyGap` then says so, and
/// [history] reads older ones. The channel never closes for the client: if the server loses it, the client joins again.
final class UserChannel {
  UserChannel._(this._room);

  final Room _room;

  /// Calls [handler] for every notice with this name, in order. Returns a function that removes the handler.
  void Function() on(String name, EventHandler handler) => _room.on(name, handler);

  /// Calls [handler] for every notice, in order. Returns a function that removes the handler.
  void Function() onAny(void Function(String name, dynamic data, EventMeta meta) handler) => _room.onAny(handler);

  /// Calls [handler] each time the client has (re)joined the channel and caught up: after the first join, after a
  /// reconnect, and whenever it had to catch up. Notices may have been missed before it; when `historyGap` is true, kept
  /// notices were, and [history] reads them. If the channel has caught up already, the handler is called at once.
  /// Returns a function that removes the handler.
  void Function() onSnapshot(void Function(SnapshotInfo info) handler) => _room.onSnapshot((_, info) => handler(info));

  /// Reads a page of the notices the server kept for this user (`keep: true`), backwards, oldest first in the page. They
  /// are returned, not passed to the handlers. See [Room.history]. Waits for the channel's first snapshot: pages without
  /// [before] continue from where it starts. Throws [NotConnectedException] when there is no connection, or when its
  /// server does not offer the channel.
  Future<HistoryPage> history({int? limit, int? before}) async {
    if (!_room._client._isConnected) throw const NotConnectedException();
    if (_room._client.user == null) throw const NotConnectedException('This server does not offer the user channel.');
    await _room._whenReady('');
    return _room.history(limit: limit, before: before);
  }

  /// Checks the channel against the server now, instead of waiting for the next automatic check.
  Future<void> sync() => _room.sync();
}
