// ignore_for_file: public_member_api_docs, not part of the package's API

// The messages on the wire. See docs/protocol.md.
import 'dart:convert';

import 'model.dart';

/// The topic the server sends everything for a client to.
String inboxTopic(String clientId) => 'clients/$clientId/inbox';

/// The CONNACK user property that names the version of the protocol the server speaks, and the version this client
/// speaks. A server that sends no such property speaks version 1 too: the property came after the first servers.
const protocolProperty = 'gw-protocol';

/// See [protocolProperty].
const protocolVersion = '1';

/// The CONNACK user property with the player id the server took from the credentials.
const playerProperty = 'gw-player';

/// The CONNACK user property with which the server offers a user channel, and the channel's room as a client names it.
const userChannelProperty = 'gw-user-channel';

/// See [userChannelProperty].
const userChannelType = r'$user';

/// See [userChannelProperty].
const userChannelId = 'me';

/// The type of a sequenced event that tells of a member's presence.
const presenceType = r'$presence';

/// A message the server sent.
sealed class InboxMessage {
  const InboxMessage(this.room);

  /// The room's key, `type/id`.
  final String room;
}

/// A sequenced event: an app event, or `$presence`.
final class EventMessage extends InboxMessage {
  const EventMessage({
    required String room,
    required this.name,
    required this.ri,
    required this.se,
    required this.seq,
    this.h,
    this.data,
    this.size = 0,
  }) : super(room);

  final String name;
  final String ri;
  final String se;
  final int seq;

  /// The event's position in the room's history, when the room keeps it.
  final int? h;
  final Object? data;

  /// How many bytes the message has.
  final int size;
}

/// A kept event as it is sent again: in the catch-up of a snapshot, or in a page of history.
final class KeptEvent {
  const KeptEvent(this.name, this.h, [this.data]);

  final String name;
  final int h;
  final Object? data;
}

/// The state of a room as this player may see it, and where their events go on from.
final class SnapshotMessage extends InboxMessage {
  const SnapshotMessage({
    required String room,
    required this.ri,
    required this.se,
    required this.at,
    required this.members,
    required this.you,
    this.h,
    this.after,
    this.missed = const [],
    this.gap = false,
    this.view,
  }) : super(room);

  final String ri;
  final String se;
  final int at;

  /// The position of the room's newest kept event when the snapshot was made. Null when the room has kept none.
  final int? h;

  /// The history position the catch-up was computed from: the one this client sent. Null when there is no catch-up.
  final int? after;

  /// The kept events sent to this player after [after], oldest first.
  final List<KeptEvent> missed;

  /// True when kept events between [after] and the first of [missed] may exist and are not in this snapshot.
  final bool gap;
  final Object? view;
  final List<Member> members;
  final Member you;
}

/// The answer to a request.
final class ReplyMessage extends InboxMessage {
  const ReplyMessage({
    required String room,
    required this.status,
    this.cmd,
    this.code,
    this.reason,
    this.ri,
    this.se,
    this.at,
    this.data,
    this.events = const [],
    this.next,
  }) : super(room);

  static const ok = 'ok';
  static const rejected = 'rejected';

  final String? cmd;
  final String status;
  final String? code;
  final String? reason;
  final String? ri;

  /// With [at]: which snapshot the server sent just before this reply (the snapshot's own `se` and `at`).
  final String? se;
  final int? at;
  final Object? data;

  /// A page of kept events, oldest first, when the request asked for one.
  final List<KeptEvent> events;

  /// With [events]: the history position to ask before for the page that precedes this one. Null when there is none.
  final int? next;
}

/// The room ended for this player.
final class ClosedMessage extends InboxMessage {
  const ClosedMessage(super.room, this.info);

  final ClosedInfo info;
}

/// JSON text in UTF-8, in one pass.
final _json = utf8.decoder.fuse(json.decoder);

/// Reads a message from the server. Null for one that is not JSON or lacks what every message of its type has: a client
/// drops such a message, and the ordering rules make up for it if it mattered.
InboxMessage? readMessage(List<int> payload) {
  final Object? value;
  try {
    value = _json.convert(payload);
  } on FormatException {
    return null;
  }

  return messageOf(value, payload.length);
}

/// The message in a decoded JSON value that was [size] bytes long; see [readMessage].
InboxMessage? messageOf(Object? value, [int size = 0]) {
  if (value case {'t': final String type, 'room': final String room}) {
    return switch (type) {
      r'$snapshot' => _snapshot(room, value),
      r'$reply' => _reply(room, value),
      r'$closed' => _closed(room, value),
      _ => _event(type, room, value, size),
    };
  }

  return null;
}

/// This member's part of a `$presence` event. Null when it names no player.
Member? memberOf(Object? value) => switch (value) {
  {'player': final String player} => Member(
    player: player,
    role: _string(value['role']),
    status: switch (value['status']) {
      'reconnecting' => PresenceStatus.reconnecting,
      'left' => PresenceStatus.left,
      _ => PresenceStatus.online,
    },
  ),
  _ => null,
};

/// The kept events of a message (a snapshot's `missed`, a reply's `events`), without the entries that have no name or
/// no history position.
List<KeptEvent> keptEventsOf(Object? value) => switch (value) {
  final List<Object?> entries => [
    for (final entry in entries)
      if (entry case {'t': final String name, 'h': final int h}) KeptEvent(name, h, entry['d']),
  ],
  _ => const [],
};

EventMessage? _event(String type, String room, Map<Object?, Object?> value, int size) => switch (value) {
  {'ri': final String ri, 'se': final String se, 'seq': final int seq} => EventMessage(
    room: room,
    name: type,
    ri: ri,
    se: se,
    seq: seq,
    h: _int(value['h']),
    data: value['d'],
    size: size,
  ),
  _ => null,
};

SnapshotMessage? _snapshot(String room, Map<Object?, Object?> value) {
  final you = memberOf(value['you']);
  if (value case {'ri': final String ri, 'se': final String se, 'at': final int at} when you != null) {
    final members = value['members'];
    return SnapshotMessage(
      room: room,
      ri: ri,
      se: se,
      at: at,
      h: _int(value['h']),
      after: _int(value['after']),
      missed: keptEventsOf(value['missed']),
      gap: value['gap'] == true,
      view: value['d'],
      members: List.unmodifiable([if (members is List<Object?>) ...members.map(memberOf).nonNulls]),
      you: you,
    );
  }

  return null;
}

ReplyMessage _reply(String room, Map<Object?, Object?> value) => ReplyMessage(
  room: room,
  cmd: _string(value['cmd']),
  status: _string(value['status']) ?? 'error',
  code: _string(value['code']),
  reason: _string(value['reason']),
  ri: _string(value['ri']),
  se: _string(value['se']),
  at: _int(value['at']),
  data: value['d'],
  events: keptEventsOf(value['events']),
  next: _int(value['next']),
);

ClosedMessage _closed(String room, Map<Object?, Object?> value) {
  final data = value['d'];
  final (reason, message) = data is Map<Object?, Object?> ? (data['reason'], data['message']) : (null, null);
  return ClosedMessage(
    room,
    ClosedInfo(switch (reason) {
      'kicked' => ClosedReason.kicked,
      'removed' => ClosedReason.removed,
      'lost' => ClosedReason.lost,
      _ => ClosedReason.closed,
    }, _string(message)),
  );
}

String? _string(Object? value) => value is String ? value : null;

int? _int(Object? value) => value is int ? value : null;
