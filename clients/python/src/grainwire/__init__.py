"""Python client for GrainWire: real-time rooms over MQTT, with each room's state owned by an Orleans grain on the
server."""

from ._client import GrainWireClient
from ._errors import (
    ConnectError,
    GrainWireError,
    NotConnectedError,
    NotSentError,
    OutcomeUnknownError,
    RejectedError,
    RoomClosedError,
    RoomError,
)
from ._model import (
    ClientState,
    ClosedInfo,
    ClosedReason,
    EventMeta,
    HistoryEvent,
    HistoryPage,
    Member,
    PresenceStatus,
    SnapshotInfo,
)
from ._room import Room
from ._user_channel import UserChannel

__all__ = [
    "ClientState",
    "ClosedInfo",
    "ClosedReason",
    "ConnectError",
    "EventMeta",
    "GrainWireClient",
    "GrainWireError",
    "HistoryEvent",
    "HistoryPage",
    "Member",
    "NotConnectedError",
    "NotSentError",
    "OutcomeUnknownError",
    "PresenceStatus",
    "RejectedError",
    "Room",
    "RoomClosedError",
    "RoomError",
    "SnapshotInfo",
    "UserChannel",
]
