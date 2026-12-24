/// Whether a client has a connection.
enum ClientState {
  /// Connected. Requests can be sent.
  connected,

  /// The connection was lost, and the client is making a new one.
  reconnecting,

  /// The app called `pause()`: there is no connection until it calls `resume()`.
  paused,

  /// The client was closed for good.
  disconnected,
}

/// Whether a member of a room can be reached.
enum PresenceStatus {
  /// The member has a connection.
  online,

  /// The member lost their connection, and keeps their seat for the room's grace period.
  reconnecting,

  /// The member is out of the room.
  left,
}

/// Why a room ended for this client.
enum ClosedReason {
  /// The room was closed for everyone.
  closed,

  /// The room put this player out.
  kicked,

  /// This player is no longer a member, for example after being away for longer than the grace period.
  removed,

  /// The room is gone: it had no storage, and the server that held it has stopped.
  lost,

  /// This client left, with `leave()`. Handlers of `onClosed` are not called for it.
  left,
}

/// A member of a room.
final class Member {
  /// Creates a member.
  const Member({required this.player, required this.status, this.role});

  /// The player's id.
  final String player;

  /// The role the room gave the player, if any.
  final String? role;

  /// Whether the player can be reached.
  final PresenceStatus status;

  @override
  bool operator ==(Object other) =>
      other is Member && other.player == player && other.role == role && other.status == status;

  @override
  int get hashCode => Object.hash(player, role, status);

  @override
  String toString() => 'Member($player, ${role ?? 'no role'}, ${status.name})';
}

/// What a snapshot says beside the room's view.
final class SnapshotInfo {
  /// Creates the information that goes with a snapshot.
  const SnapshotInfo({required this.members, required this.you, required this.historyGap});

  /// The members of the room.
  final List<Member> members;

  /// This player's own membership.
  final Member you;

  /// True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed
  /// than one catch-up carries, or the room no longer keeps them. `history()` pages back to the ones still kept.
  final bool historyGap;
}

/// What an event handler learns about an event beside its data.
final class EventMeta {
  /// Creates the information that goes with an event.
  const EventMeta({required this.seq, this.historyPosition, this.replayed = false});

  /// The event's position in this player's stream for the room. 0 for a replayed event, which is not part of the stream.
  final int seq;

  /// The event's position in the room's history when the room keeps it (`keep: true` on the server); null for others.
  /// It is the same for every member, and it only grows.
  final int? historyPosition;

  /// True when the event was missed while this client was away and arrives now, before the snapshot that follows it.
  final bool replayed;
}

/// An event the room keeps, as a page of history returns it.
final class HistoryEvent {
  /// Creates an event of a page.
  const HistoryEvent({required this.name, required this.position, this.data});

  /// The event's name.
  final String name;

  /// The event's position in the room's history.
  final int position;

  /// The event's payload as decoded JSON; null when the room sent it without one.
  final dynamic data;
}

/// A page of the events a room keeps.
final class HistoryPage {
  /// Creates a page.
  const HistoryPage({required this.events, required this.more});

  /// The kept events that were sent to this player, oldest first.
  final List<HistoryEvent> events;

  /// True when older kept events may still be read with another call.
  final bool more;
}

/// Why a room ended for this client, and what the room said about it.
final class ClosedInfo {
  /// Creates the information about a room's end.
  const ClosedInfo(this.reason, [this.message]);

  /// Why the room ended.
  final ClosedReason reason;

  /// The message the room gave, if any.
  final String? message;
}
