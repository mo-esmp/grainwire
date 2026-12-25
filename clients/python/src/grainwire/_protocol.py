"""The messages on the wire. See docs/protocol.md."""

import json
from dataclasses import dataclass
from typing import Any

from ._errors import RejectedError, RoomError
from ._model import ClosedInfo, ClosedReason, Member, PresenceStatus

PROTOCOL_PROPERTY = "gw-protocol"
"""The CONNACK user property that names the version of the protocol the server speaks. A server that sends no such
property speaks version 1 too: the property came after the first servers."""

PROTOCOL_VERSION = "1"
"""The version of the protocol this client speaks."""

PLAYER_PROPERTY = "gw-player"
"""The CONNACK user property with the player id the server took from the credentials."""

USER_CHANNEL_PROPERTY = "gw-user-channel"
"""The CONNACK user property with which the server offers a user channel."""

USER_CHANNEL_TYPE = "$user"
USER_CHANNEL_ID = "me"
"""The user channel's room, as a client names it."""

PRESENCE = "$presence"
"""The type of a sequenced event that tells of a member's presence."""


def inbox_topic(client_id: str) -> str:
    """The topic the server sends everything for a client to."""
    return f"clients/{client_id}/inbox"


@dataclass(slots=True)
class EventMessage:
    """A sequenced event: an app event, or ``$presence``."""

    name: str
    ri: str
    se: str
    seq: int
    h: int | None = None
    """The event's position in the room's history, when the room keeps it."""
    data: Any = None
    size: int = 0
    """How many bytes the message had."""


@dataclass(slots=True)
class KeptEvent:
    """A kept event as it is sent again: in the catch-up of a snapshot, or in a page of history."""

    name: str
    h: int
    data: Any = None


@dataclass(slots=True)
class SnapshotMessage:
    """The state of a room as this player may see it, and where their events go on from."""

    ri: str
    se: str
    at: int
    you: Member
    members: tuple[Member, ...] = ()
    h: int | None = None
    """The position of the room's newest kept event when the snapshot was made. None when the room has kept none."""
    after: int | None = None
    """The history position the catch-up was computed from: the one this client sent. None when there is no catch-up."""
    missed: tuple[KeptEvent, ...] = ()
    """The kept events sent to this player after ``after``, oldest first."""
    gap: bool = False
    """True when kept events between ``after`` and the first of ``missed`` may exist and are not in this snapshot."""
    view: Any = None
    size: int = 0
    """How many bytes the message had."""


@dataclass(slots=True)
class ReplyMessage:
    """The answer to a request."""

    cmd: str | None
    status: str
    code: str | None = None
    reason: str | None = None
    ri: str | None = None
    """With ``se`` and ``at``: which snapshot the server sent just before this reply."""
    se: str | None = None
    at: int | None = None
    data: Any = None
    events: tuple[KeptEvent, ...] = ()
    """A page of kept events, oldest first, when the request asked for one."""
    next: int | None = None
    """With ``events``: the history position to ask before for the page that precedes this one. None when there is
    none."""

    @property
    def error(self) -> RejectedError | RoomError | None:
        """The error this reply stands for; None when the request succeeded."""
        if self.status == "ok":
            return None
        if self.status == "rejected":
            return RejectedError(self.code or "rejected", self.reason)
        return RoomError(self.code or "error", self.reason)


InboxMessage = EventMessage | SnapshotMessage | ReplyMessage | ClosedInfo
"""A message the server sent. A ``ClosedInfo`` says that the room ended for this player."""


def read_message(payload: bytes) -> tuple[str, InboxMessage] | None:
    """Reads a message from the server, and the key (``type/id``) of the room it is about.

    None for one that is not JSON or lacks what every message of its type has: a client drops such a message, and the
    ordering rules make up for it if it mattered.
    """
    try:
        value = json.loads(payload.decode())
    except (ValueError, RecursionError):
        return None
    if not isinstance(value, dict):
        return None
    name, room = value.get("t"), value.get("room")
    if not isinstance(name, str) or not isinstance(room, str):
        return None
    message: InboxMessage | None
    if name == "$snapshot":
        message = _snapshot(value)
    elif name == "$reply":
        message = _reply(value)
    elif name == "$closed":
        message = _closed(value.get("d"))
    else:
        message = _event(name, value)
    if message is None:
        return None
    if isinstance(message, EventMessage | SnapshotMessage):
        message.size = len(payload)
    return room, message


def member_of(value: Any) -> Member | None:
    """This member's part of a ``$presence`` event or a snapshot. None when it names no player."""
    if not isinstance(value, dict) or not isinstance(player := value.get("player"), str):
        return None
    match value.get("status"):
        case "reconnecting":
            status = PresenceStatus.RECONNECTING
        case "left":
            status = PresenceStatus.LEFT
        case _:
            status = PresenceStatus.ONLINE
    return Member(player, _string(value.get("role")), status)


def _event(name: str, value: dict[str, Any]) -> EventMessage | None:
    ri, se, seq = _string(value.get("ri")), _string(value.get("se")), _integer(value.get("seq"))
    if ri is None or se is None or seq is None:
        return None
    return EventMessage(name, ri, se, seq, _integer(value.get("h")), value.get("d"))


def _snapshot(value: dict[str, Any]) -> SnapshotMessage | None:
    ri, se, at = _string(value.get("ri")), _string(value.get("se")), _integer(value.get("at"))
    you = member_of(value.get("you"))
    if ri is None or se is None or at is None or you is None:
        return None
    members = value.get("members")
    return SnapshotMessage(
        ri=ri,
        se=se,
        at=at,
        you=you,
        members=tuple(m for m in map(member_of, members) if m) if isinstance(members, list) else (),
        h=_integer(value.get("h")),
        after=_integer(value.get("after")),
        missed=_kept_events(value.get("missed")),
        gap=value.get("gap") is True,
        view=value.get("d"),
    )


def _reply(value: dict[str, Any]) -> ReplyMessage:
    return ReplyMessage(
        cmd=_string(value.get("cmd")),
        status=_string(value.get("status")) or "error",
        code=_string(value.get("code")),
        reason=_string(value.get("reason")),
        ri=_string(value.get("ri")),
        se=_string(value.get("se")),
        at=_integer(value.get("at")),
        data=value.get("d"),
        events=_kept_events(value.get("events")),
        next=_integer(value.get("next")),
    )


def _closed(data: Any) -> ClosedInfo:
    if not isinstance(data, dict):
        return ClosedInfo(ClosedReason.CLOSED)
    match data.get("reason"):
        case "kicked":
            reason = ClosedReason.KICKED
        case "removed":
            reason = ClosedReason.REMOVED
        case "lost":
            reason = ClosedReason.LOST
        case _:
            reason = ClosedReason.CLOSED
    return ClosedInfo(reason, _string(data.get("message")))


def _kept_events(value: Any) -> tuple[KeptEvent, ...]:
    """The kept events of a message, without the entries that have no name or no history position."""
    if not isinstance(value, list):
        return ()
    return tuple(
        KeptEvent(entry["t"], entry["h"], entry.get("d"))
        for entry in value
        if isinstance(entry, dict) and _string(entry.get("t")) is not None and _integer(entry.get("h")) is not None
    )


def _string(value: Any) -> str | None:
    return value if isinstance(value, str) else None


def _integer(value: Any) -> int | None:
    # True and False are integers too in Python.
    return value if type(value) is int else None


class Json(str):
    """JSON text. ``write_body`` puts it into a message as it is."""

    __slots__ = ()


def encode(value: Any) -> Json | None:
    """The app's data as JSON; None for None. What JSON cannot hold raises a ``TypeError`` or ``ValueError`` here,
    before anything is sent."""
    if value is None:
        return None
    text = json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
    text.encode()  # half of a surrogate pair is no text
    return Json(text)


def write_body(**fields: Any) -> bytes:
    """The body of a request. A field that is None is left out."""
    parts = [
        f'"{name}":{value if isinstance(value, Json) else json.dumps(value)}'
        for name, value in fields.items()
        if value is not None
    ]
    return f"{{{','.join(parts)}}}".encode()
