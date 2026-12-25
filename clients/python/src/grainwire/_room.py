"""What the app sees of a room it has joined."""

from collections.abc import Awaitable, Callable
from typing import Any

from ._model import ClosedInfo, ClosedReason, EventMeta, HistoryPage, Member, SnapshotInfo
from ._room_core import RoomCore

Remove = Callable[[], None]
"""Call it to take the handler away again: it is not called any more from then on."""


class Room:
    """A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the
    room catches up through a fresh snapshot.

    Handlers are plain functions or ``async def``. They are called one at a time, in order, on the event loop the client
    was made on, and may call back into the room. An ``async def`` handler that takes long holds up the handlers after
    it, and a plain function that takes long the whole event loop. When too many calls wait
    (``max_pending_handler_calls``), the room skips ahead: it calls no handlers until the app has caught up, and then
    carries on from a fresh snapshot.

    Data is what ``json.loads`` makes of it. Every handler is given the same objects, and ``view`` is one of them: copy
    what you want to change.
    """

    __slots__ = ("_core", "_id", "_type")

    def __init__(self, core: RoomCore, type: str, id: str) -> None:
        self._core = core
        self._type = type
        self._id = id

    def __repr__(self) -> str:
        return f"<Room {self.key}{f' ({self.closed_reason})' if self.is_closed else ''}>"

    @property
    def type(self) -> str:
        """The room's type, as in ``[RoomType("chess")]`` on the server."""
        return self._type

    @property
    def id(self) -> str:
        """The room's id among the rooms of its type."""
        return self._id

    @property
    def key(self) -> str:
        """Type and id together: ``type/id``."""
        return self._core.key

    @property
    def view(self) -> Any:
        """The latest snapshot of the room as this player may see it. Events are not applied to it: that is the app's
        job. None when the room shows nothing."""
        return self._core.view

    @property
    def members(self) -> tuple[Member, ...]:
        """The members of the room, kept up to date from presence events."""
        return self._core.members

    @property
    def you(self) -> Member | None:
        """This player's own membership (role, status)."""
        return self._core.you

    @property
    def closed_reason(self) -> ClosedReason | None:
        """Why the room ended for this client; None while it has not."""
        return self._core.closed_reason

    @property
    def is_closed(self) -> bool:
        """True once the room has ended for this client."""
        return self._core.is_closed

    def on(self, name: str, handler: Callable[[Any, EventMeta], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(data, meta)`` for every app event with this name, in order."""
        return self._core.on_event(name, handler)

    def on_any(self, handler: Callable[[str, Any, EventMeta], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(name, data, meta)`` for every app event, in order, after the handlers of the event's name."""
        return self._core.on_event(None, handler)

    def on_snapshot(self, handler: Callable[[Any, SnapshotInfo], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(view, info)`` with every snapshot: after joining, after a reconnect, and whenever the room
        had to catch up. If the room has a snapshot already, the handler is called with it first.

        Treat a snapshot as "this is the state now": it carries the effects of events that may never have been given to
        a handler.
        """
        return self._core.on_snapshot(handler)

    def on_presence(self, handler: Callable[[Member], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(member)`` when a member joins, drops (``RECONNECTING``), comes back (``ONLINE``), leaves
        (``LEFT``), or changes role."""
        return self._core.on_presence(handler)

    def on_closed(self, handler: Callable[[ClosedInfo], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(info)`` once when the room ends for this client: closed, kicked, removed, or lost on the
        server."""
        return self._core.on_closed(handler)

    async def request(self, name: str, data: Any = None, *, timeout: float | None = None) -> Any:
        """Sends a command, and returns what its handler on the server returned once the command has committed: None
        when it returned nothing.

        It is sent again with the same command id until its reply arrives, so it cannot run twice. When the calling task
        is cancelled, the client stops waiting; the command may still be applied.

        :param name: The command's name.
        :param data: What the command takes, if anything: whatever ``json.dumps`` writes.
        :param timeout: How long to wait for the reply, in seconds, 300 at most. The client's ``request_timeout`` when
            it is None.
        :raises RejectedError: The room refused it.
        :raises RoomError: It could not be processed.
        :raises OutcomeUnknownError: No reply arrived in time, or before the client was closed.
        :raises NotConnectedError: It was not sent, because there is no connection.
        :raises RoomClosedError: It was not sent, because the room has ended.
        :raises NotSentError: It was not sent, because too much is waiting, or the server does not take it.
        """
        return await self._core.request(name, data, timeout)

    def send(self, name: str, data: Any = None) -> None:
        """Sends a command without waiting for a reply.

        :raises NotConnectedError: There is no connection, or there is a new one and the room has not been joined again
            on it yet. That can be so while the client's state is ``CONNECTED``, also in a handler of the state. A
            ``request()`` waits for the room instead.
        :raises RoomClosedError: The room has ended.
        :raises NotSentError: 1,000 messages wait for a slow connection already, or the server does not take it.
        """
        self._core.send(name, data)

    async def history(self, *, limit: int | None = None, before: int | None = None) -> HistoryPage:
        """Reads a page of the events the room keeps (``keep: true`` on the server), backwards. A page holds the kept
        events that were sent to this player, oldest first; they are returned, not passed to the event handlers.

        Without ``before`` the pages follow one another: the first call returns the kept events just before the ones
        this room has given the app since it joined, and each further call the page before that, so nothing is returned
        twice. After a snapshot with ``history_gap`` the calls start again just before the events that were replayed
        with it.

        Raises the errors of ``request()``.

        :param limit: The most events to return, 1 to 100. The server returns 50 when it is None, and fewer when their
            payloads are large.
        :param before: Return the page that ends before this history position.
        """
        return await self._core.history(limit, before)

    async def sync(self) -> None:
        """Checks this room against the server now, instead of waiting for the next automatic check."""
        await self._core.sync_now()

    async def leave(self) -> None:
        """Stops following the room on this connection. The player stays a member until the server's grace period
        ends."""
        await self._core.leave()
