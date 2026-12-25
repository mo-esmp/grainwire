"""What the app sees of the channel on which the server sends its user notices."""

from collections.abc import Awaitable, Callable
from typing import Any

from ._model import EventMeta, HistoryPage, SnapshotInfo
from ._room import Remove
from ._room_core import RoomCore


class UserChannel:
    """This user's channel: notices the server sends the user outside any room (``IRoomCommands.SendToUserAsync`` on the
    server), such as an invite or a message in a chat the user does not have open. Every connection of the user that has
    the channel open gets them, in order, each once. Get it from ``GrainWireClient.user`` or in ``on_user_channel`` of
    ``GrainWireClient.connect()``; there is nothing to join or leave.

    The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new
    client gets the notices the server still keeps for the user, and a client that comes back gets those kept since it
    left, marked as replayed, before newer ones. One catch-up carries at most 100 notices; ``history_gap`` then says so,
    and ``history()`` reads older ones. The channel never closes for the client: if the server loses it, the client
    joins again.

    Handlers are called as those of a ``Room``.
    """

    __slots__ = ("_core",)

    def __init__(self, core: RoomCore) -> None:
        self._core = core

    def on(self, name: str, handler: Callable[[Any, EventMeta], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(data, meta)`` for every notice with this name, in order."""
        return self._core.on_event(name, handler)

    def on_any(self, handler: Callable[[str, Any, EventMeta], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(name, data, meta)`` for every notice, in order, after the handlers of the notice's name."""
        return self._core.on_event(None, handler)

    def on_snapshot(self, handler: Callable[[SnapshotInfo], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(info)`` each time the client has (re)joined the channel and caught up: after the first join,
        after a reconnect, and whenever it had to catch up. Notices may have been missed before it; when
        ``info.history_gap`` is true, kept notices were, and ``history()`` reads them. If the channel has caught up
        already, the handler is called first with that."""
        return self._core.on_snapshot(lambda _, info: handler(info))

    async def history(self, *, limit: int | None = None, before: int | None = None) -> HistoryPage:
        """Reads a page of the notices the server kept for this user (``keep: true``), backwards, oldest first in the
        page. They are returned, not passed to the handlers. See ``Room.history()``. Waits for the channel's first
        snapshot: pages without ``before`` continue from where it starts.

        :raises NotConnectedError: There is no connection, or its server does not offer the channel.
        """
        await self._core.wait_until_ready()
        return await self._core.history(limit, before)

    async def sync(self) -> None:
        """Checks the channel against the server now, instead of waiting for the next automatic check."""
        await self._core.sync_now()
