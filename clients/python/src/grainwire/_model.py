"""What the app sees of a room beside its own data."""

from dataclasses import dataclass
from enum import StrEnum
from typing import Any


class ClientState(StrEnum):
    """Whether a client has a connection."""

    CONNECTED = "connected"
    """Connected. Requests can be sent."""
    RECONNECTING = "reconnecting"
    """The connection was lost, and the client is making a new one."""
    PAUSED = "paused"
    """The app called ``pause()``: there is no connection until it calls ``resume()``."""
    DISCONNECTED = "disconnected"
    """The client was closed for good."""


class PresenceStatus(StrEnum):
    """Whether a member of a room can be reached."""

    ONLINE = "online"
    """The member has a connection."""
    RECONNECTING = "reconnecting"
    """The member lost their connection, and keeps their seat for the room's grace period."""
    LEFT = "left"
    """The member is out of the room."""


class ClosedReason(StrEnum):
    """Why a room ended for this client."""

    CLOSED = "closed"
    """The room was closed for everyone."""
    KICKED = "kicked"
    """The room put this player out."""
    REMOVED = "removed"
    """This player is no longer a member, for example after being away for longer than the grace period."""
    LOST = "lost"
    """The room is gone: it had no storage, and the server that held it has stopped."""
    LEFT = "left"
    """This client left, with ``Room.leave()``. The handlers of ``Room.on_closed()`` are not called for it."""


@dataclass(frozen=True, slots=True)
class Member:
    """A member of a room."""

    player: str
    """The player's id."""
    role: str | None = None
    """The role the room gave the player, if any."""
    status: PresenceStatus = PresenceStatus.ONLINE
    """Whether the player can be reached."""


@dataclass(frozen=True, slots=True)
class SnapshotInfo:
    """What a snapshot says beside the room's view."""

    members: tuple[Member, ...]
    """The members of the room."""
    you: Member
    """This player's own membership."""
    history_gap: bool = False
    """True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed
    than one catch-up carries, or the room no longer keeps them. ``Room.history()`` pages back to the ones still
    kept."""


@dataclass(frozen=True, slots=True)
class EventMeta:
    """What an event handler learns about an event beside its data."""

    seq: int
    """The event's position in this player's stream for the room. 0 for a replayed event, which is not part of the
    stream."""
    history_position: int | None = None
    """The event's position in the room's history when the room keeps it (``keep: true`` on the server); None for
    others. It is the same for every member, and it only grows."""
    replayed: bool = False
    """True when the event was missed while this client was away and arrives now, before the snapshot that follows
    it."""


@dataclass(frozen=True, slots=True)
class HistoryEvent:
    """An event the room keeps, as a page of history returns it."""

    name: str
    """The event's name."""
    position: int
    """The event's position in the room's history."""
    data: Any = None
    """The event's payload; None when the room sent it without one."""


@dataclass(frozen=True, slots=True)
class HistoryPage:
    """A page of the events a room keeps."""

    events: tuple[HistoryEvent, ...]
    """The kept events that were sent to this player, oldest first."""
    more: bool
    """True when older kept events may still be read with another call."""


@dataclass(frozen=True, slots=True)
class ClosedInfo:
    """Why a room ended for this client, and what the room said about it."""

    reason: ClosedReason
    """Why the room ended."""
    message: str | None = None
    """The message the room gave, if any."""
