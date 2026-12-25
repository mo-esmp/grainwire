"""A room this client has joined, or is joining. ``Room`` and ``UserChannel`` are what the app sees of it."""

from __future__ import annotations

import asyncio
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any

from ._errors import GrainWireError, NotConnectedError, NotSentError, OutcomeUnknownError, RoomClosedError
from ._handlers import Handler
from ._model import (
    ClosedInfo,
    ClosedReason,
    EventMeta,
    HistoryEvent,
    HistoryPage,
    Member,
    PresenceStatus,
    SnapshotInfo,
)
from ._ordering import ApplySnapshot, GiveEvent, OrderingAction, OrderingEngine, OrderingOptions
from ._protocol import PRESENCE, EventMessage, Json, ReplyMessage, SnapshotMessage, encode, member_of
from ._requests import LEAVE_TIMEOUT, MAX_PENDING, Kind, PendingRequest, outcome, settle
from ._settings import patience, require_name

if TYPE_CHECKING:
    from ._core import ClientCore
    from ._room import Room

_SYNC_TIMEOUT = 5_000
"""How long a sync waits for its answer, in milliseconds."""

_SNAPSHOT_RETRY = 2_000
"""How long a room that skipped events waits for its snapshot before it asks again, in milliseconds."""

_MAX_PAGE = 100
"""The most events a page of history can have."""


def _nothing() -> None:
    pass


@dataclass(eq=False, slots=True)
class _ReadyWaiter:
    deadline: int
    command_id: str
    done: Callable[[GrainWireError | None], None]
    """Called with None once the first snapshot has been processed, or with why there is none."""


def _size_of(member: Member) -> int:
    """The least a member takes in a message: 20 bytes and the texts, in any format."""
    return 20 + len(member.player) + len(member.role or "")


def _share(size: int, calls: int) -> int:
    """What each call counts for in the queue when a message of ``size`` bytes is shared by its calls."""
    return -(-size // calls) if calls else 0


class RoomCore:
    def __init__(self, client: ClientCore, key: str, join_data: Json | None = None, is_permanent: bool = False) -> None:
        settings = client.settings
        self._client = client
        self.key = key
        self.join_data = join_data

        # True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the
        # client joins it again, and the server creates it anew if it has to.
        self._is_permanent = is_permanent
        self._engine = OrderingEngine(
            OrderingOptions(
                gap_wait=settings.gap_wait,
                sync_interval=settings.sync_interval,
                max_buffered_bytes=settings.max_waiting_bytes,
            ),
            client.now(),
        )

        # What the app sees of this room; None until it is given to the app.
        self.room: Room | None = None
        self.view: Any = None
        self.members: tuple[Member, ...] = ()
        # The least those members take in a message.
        self._members_size = 0
        self.you: Member | None = None
        # Why the room ended for this client; None while it has not.
        self.closed_reason: ClosedReason | None = None

        # The handlers of the events with a name, or with None those of every event.
        self._event_handlers: dict[str | None, list[Handler]] = {}
        self._snapshot_handlers: list[Handler] = []
        self._presence_handlers: list[Handler] = []
        self._closed_handlers: list[Handler] = []

        # True while this connection is joined to the room on the server, as far as the client knows.
        self._is_attached = False
        # A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is
        # next.
        self._is_accepted = False
        self._joined_once = False
        # The user channel was taken away on the server: its place is no use in the channel that replaces it.
        self._place_lost = False
        self._ready_waiters: list[_ReadyWaiter] = []

        # Called when the rejoin that is under way is over; None when there is none.
        self._rejoin_waiters: list[Callable[[], None]] | None = None
        self._rejoin_delay = settings.reconnect_delay
        self._next_rejoin_at: int | None = None

        # Called when the sync that is under way is over; None when there is none.
        self._sync_waiters: list[Callable[[], None]] | None = None
        # The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a
        # join). The sync goes out as soon as the join is over.
        self._sync_once_joined = False

        # True while the app's handlers are too far behind for this room's calls to be queued.
        self.is_skipping = False
        self._snapshot_asked_at: int | None = None

        # Where history continues without a position: the page ends before this history position. It is the oldest kept
        # event the app has been given in the incarnation named beside it.
        self._page_before = 0
        self._page_incarnation: str | None = None
        # Counts the times a snapshot set `_page_before` anew. A page asked for before such a reset does not move it
        # afterwards.
        self._page_resets = 0
        # The calls that page without a position, the one that is under way first. They take turns, so that each reads
        # `_page_before` after the one before has moved it: two at once would ask for the same page.
        self._pages: deque[Callable[[], None]] = deque()

        # Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too.
        self._history_gap = False

    @property
    def is_closed(self) -> bool:
        return self.closed_reason is not None

    @property
    def takes_commands(self) -> bool:
        """True when the server takes a command from this connection now, as far as the client knows. A handler that is
        given the snapshot of a join can send at once: the snapshot comes before the reply."""
        return self._is_attached or self._is_accepted

    @property
    def needs_rejoin(self) -> bool:
        """True once the server has accepted a join, also while the first snapshot is still on its way. The user channel
        is joined on every connection."""
        return not self.is_closed and not self._is_attached and (self._joined_once or self._is_permanent)

    # What the app calls

    async def request(self, name: str, data: Any, timeout: float | None) -> Any:
        require_name(name, "name")
        wait = self._client.settings.request_timeout if timeout is None else patience(timeout, "timeout")
        encoded = encode(data)
        self._require_open()
        future: asyncio.Future[Any] = asyncio.get_running_loop().create_future()

        def answered(result: ReplyMessage | GrainWireError) -> None:
            error = self._error_of(result)
            if error is not None:
                settle(future, error)
            elif isinstance(result, ReplyMessage):
                settle(future, result.data)

        request = self._client.request(
            Kind.COMMAND, self.key, f"cmd/{name}", wait, answered, ri=self._engine.current.ri, d=encoded
        )
        return await outcome(future, lambda: self._client.abandon(request))

    def send(self, name: str, data: Any) -> None:
        require_name(name, "name")
        encoded = encode(data)
        self._require_open()
        self._client.send(self, f"cmd/{name}", ri=self._engine.current.ri, d=encoded)

    async def sync_now(self) -> None:
        self._require_open()
        future: asyncio.Future[None] = asyncio.get_running_loop().create_future()

        def done() -> None:
            settle(future, None)

        def cancelled() -> None:
            # Without this, calls that were given up would pile up here until the sync is over.
            if self._sync_waiters is not None and done in self._sync_waiters:
                self._sync_waiters.remove(done)

        self.sync(done=done)
        await outcome(future, cancelled)

    async def leave(self) -> None:
        was_open = not self.is_closed
        self.close(ClosedInfo(ClosedReason.LEFT), notify=False)
        if not was_open or not self._client.is_connected:
            return
        future: asyncio.Future[None] = asyncio.get_running_loop().create_future()
        # Whatever the outcome: the connection may be gone, and the seat goes with the grace period then.
        self._client.request(Kind.LEAVE, self.key, "sys/leave", LEAVE_TIMEOUT, lambda _: settle(future, None))
        await outcome(future, _nothing)

    async def wait_until_ready(self) -> None:
        """Waits for the user channel's first snapshot: pages without a position continue from where it starts. Where
        the server offers no channel, none would come."""
        if not self._client.is_connected or not self._client.user_channel_offered:
            raise NotConnectedError
        future: asyncio.Future[None] = asyncio.get_running_loop().create_future()

        def done(error: GrainWireError | None) -> None:
            settle(future, error)

        def cancelled() -> None:
            self._ready_waiters = [waiter for waiter in self._ready_waiters if waiter.done is not done]

        self.when_ready("", done)
        await outcome(future, cancelled)

    async def history(self, limit: int | None, before: int | None) -> HistoryPage:
        if limit is not None and not 1 <= limit <= _MAX_PAGE:
            raise ValueError(f"limit must be 1 to {_MAX_PAGE}, not {limit!r}")
        if before is not None and before < 1:
            raise ValueError(f"before must be positive, not {before!r}")
        self._require_open()
        page: asyncio.Future[HistoryPage] = asyncio.get_running_loop().create_future()
        request: PendingRequest | None = None

        def turn() -> None:
            # The caller may have been cancelled meanwhile.
            nonlocal request
            if page.done():
                self._next_page()
                return
            try:
                self._require_open()
            except GrainWireError as error:
                settle(page, error)
                self._next_page()
            else:
                request = self._read_page(page, limit, None, self._next_page)

        # A page from a position the app names depends on no other page.
        if before is not None:
            request = self._read_page(page, limit, before, _nothing)
        elif len(self._pages) >= MAX_PENDING:
            raise NotSentError(f"{MAX_PENDING} pages are waiting already. This one was not asked for.")
        else:
            # Pages without a position follow one another, so the calls take turns: each starts when the one before it
            # is over, whatever its outcome.
            self._pages.append(turn)
            if len(self._pages) == 1:
                turn()

        def cancelled() -> None:
            if request is not None:
                self._client.abandon(request)

        return await outcome(page, cancelled)

    def _next_page(self) -> None:
        self._pages.popleft()
        if self._pages:
            # Not called from here: when a thousand pages fail one after the other, each would start the next on top of
            # its own stack.
            self._client.soon(self._pages[0])

    def _read_page(
        self, page: asyncio.Future[HistoryPage], limit: int | None, before: int | None, over: Callable[[], None]
    ) -> PendingRequest:
        # Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
        ri = self._engine.current.ri
        continues = before is None and ri is not None and self._page_incarnation == ri
        resets = self._page_resets

        def answered(result: ReplyMessage | GrainWireError) -> None:
            error = self._error_of(result)
            if error is not None:
                settle(page, error)
            elif isinstance(result, ReplyMessage):
                events = tuple(HistoryEvent(kept.name, kept.h, kept.data) for kept in result.events)
                # A snapshot that set the starting point anew while this page was on its way wins: the page is returned,
                # and does not move where the next ones continue.
                if continues and self._page_resets == resets:
                    if result.next is not None:
                        self._page_before = result.next
                    elif events:
                        self._page_before = events[0].position
                settle(page, HistoryPage(events, more=result.next is not None))
            over()

        return self._client.request(
            Kind.COMMAND,
            self.key,
            "sys/history",
            self._client.settings.request_timeout,
            answered,
            ri=ri,
            before=self._page_before if continues else before,
            limit=limit,
        )

    def _error_of(self, result: ReplyMessage | GrainWireError) -> GrainWireError | None:
        """The error a command ended with, if any. Some also mean that the room is gone."""
        if isinstance(result, GrainWireError):
            return result
        if result.status == "error":
            if result.code in ("room-not-found", "stale-room"):
                self.close(ClosedInfo(ClosedReason.LOST))
            elif result.code == "not-member":
                self.close(ClosedInfo(ClosedReason.REMOVED))
        return result.error

    def _require_open(self) -> None:
        if self.closed_reason is not None:
            raise RoomClosedError(self.closed_reason)
        if not self._client.is_connected:
            raise NotConnectedError

    # Handlers

    def on_event(self, name: str | None, function: Callable[..., Any]) -> Callable[[], None]:
        return self._add(self._event_handlers.setdefault(name, []), Handler(function))

    def on_snapshot(self, function: Callable[..., Any]) -> Callable[[], None]:
        """A room that has a snapshot already calls the handler with it first."""
        handler = Handler(function)
        if self.you is not None and not self.is_closed:
            self._client.handlers.add(handler, self.view, SnapshotInfo(self.members, self.you, self._history_gap))
        return self._add(self._snapshot_handlers, handler)

    def on_presence(self, function: Callable[..., Any]) -> Callable[[], None]:
        return self._add(self._presence_handlers, Handler(function))

    def on_closed(self, function: Callable[..., Any]) -> Callable[[], None]:
        return self._add(self._closed_handlers, Handler(function))

    @staticmethod
    def _add(handlers: list[Handler], handler: Handler) -> Callable[[], None]:
        handlers.append(handler)

        def remove() -> None:
            handler.removed = True
            if handler in handlers:
                handlers.remove(handler)

        return remove

    def remove_handlers(self) -> None:
        """Lets go of the app's handlers once nothing is left to call them for. They often hold the room itself."""
        for handlers in self._event_handlers.values():
            handlers.clear()
        self._snapshot_handlers.clear()
        self._presence_handlers.clear()
        self._closed_handlers.clear()

    # Joining

    def joined(self) -> None:
        """The server has accepted a join."""
        client = self._client
        self._is_attached = True
        self._place_lost = False
        self._joined_once = True
        self._rejoin_delay = client.settings.reconnect_delay
        self._next_rejoin_at = None
        self._engine.expect_baseline(client.now())
        self._watch_engine()
        # What waited for the room goes out now, under its original command ids.
        client.send_waiting_commands(self.key)
        if self._sync_once_joined:
            self._sync_once_joined = False
            self.sync()

    def when_ready(self, command_id: str, done: Callable[[GrainWireError | None], None]) -> None:
        """Calls ``done`` once the first snapshot has been processed: with None, with a ``RoomClosedError`` when the
        room closes first, or with an ``OutcomeUnknownError`` when no snapshot arrives within the request timeout."""
        if self._engine.is_ready:
            done(None)
        elif self.closed_reason is not None:
            done(RoomClosedError(self.closed_reason))
        else:
            deadline = self._client.now() + self._client.settings.request_timeout
            self._ready_waiters.append(_ReadyWaiter(deadline, command_id, done))
            self._client.wake(deadline)

    def finish_ready_waiters(self, error: GrainWireError | None) -> None:
        waiters, self._ready_waiters = self._ready_waiters, []
        for waiter in waiters:
            waiter.done(error)

    # Joining again

    def disconnected(self) -> None:
        self._detach()
        self._next_rejoin_at = None  # the reconnect joins again
        self._sync_once_joined = False  # and that join names the place

    def _detach(self) -> None:
        self._is_attached = False
        self._is_accepted = False

    def rejoin(self, done: Callable[[], None] = _nothing) -> None:
        """Joins again after a reconnect, and calls ``done`` when that attempt is over, whatever its outcome. The server
        keeps the seat and sends a fresh snapshot."""
        # A server that does not offer the user channel would refuse its join: the channel waits for one that does.
        if self.is_closed or (self._is_permanent and not self._client.user_channel_offered):
            done()
            return
        if self._rejoin_waiters is not None:
            self._rejoin_waiters.append(done)
            return
        self._rejoin_waiters = [done]

        # The room is told where this client is in its history, so that the snapshot of the join carries the kept events
        # it missed. A client that has seen no kept event names no place.
        position = self._engine.current
        ri = None if position.h is None else position.ri
        h = position.h
        if self._is_permanent:
            # The user channel always names a place, so that it gets every notice kept while it was away. Without one (a
            # new client, or a channel that was taken away) it is 0: everything the channel still keeps.
            ri = None if self._place_lost else position.ri
            h = 0 if ri is None else position.h or 0

        def answered(result: ReplyMessage | GrainWireError) -> None:
            self._rejoin_answered(result)
            waiters, self._rejoin_waiters = self._rejoin_waiters or [], None
            for waiter in waiters:
                waiter()

        self._client.request(
            Kind.JOIN,
            self.key,
            "sys/join",
            self._client.settings.request_timeout,
            answered,
            create=False,
            data=self.join_data,
            ri=ri,
            h=h,
        )

    def _rejoin_answered(self, result: ReplyMessage | GrainWireError) -> None:
        if isinstance(result, NotSentError):
            # This connection will never take the join: its QoS is more than the server accepts. Another try on it could
            # not succeed, and each one would make a new request only to fail it. The room stays as it is, and the next
            # connection, whose server may accept more, joins again.
            return
        if isinstance(result, GrainWireError):
            # No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again
            # later.
            self._rejoin_later()
        elif result.status == "ok":
            self.joined()
        elif result.code == "room-not-found":
            self.close(ClosedInfo(ClosedReason.LOST))
        elif result.status == "rejected" or result.code == "not-member":
            self.close(ClosedInfo(ClosedReason.REMOVED, result.reason))
        else:
            # "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
            self._rejoin_later()

    def _rejoin_later(self) -> None:
        """Schedules another join, a little later each time."""
        client = self._client
        if self.is_closed or self._is_attached or not client.is_connected:
            return
        moment = client.now() + client.spread(self._rejoin_delay)
        self._next_rejoin_at = moment
        self._rejoin_delay = min(self._rejoin_delay * 2, client.settings.max_reconnect_delay)
        client.wake(moment)

    def not_joined(self) -> None:
        """The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins
        again, unless a join is already waiting for its next try. The room's commands are sent again once it is back."""
        # Detached, so that a join which fails for a passing reason is tried again (see _rejoin_later).
        self._detach()
        if self._next_rejoin_at is None:
            self.rejoin()

    # The end of a room

    def close(self, info: ClosedInfo, notify: bool = True) -> None:
        if self.is_closed:
            return
        self._detach()
        if self._is_permanent:
            # Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates
            # it anew. Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new
            # one's kept notices from the start.
            self._place_lost = True
            self._rejoin_later()
            return

        self.closed_reason = info.reason
        self._client.forget(self)
        self.finish_ready_waiters(RoomClosedError(info.reason))
        if notify:
            for handler in self._closed_handlers:
                self._client.handlers.add(handler, info)
        self.remove_handlers()

    # What arrives

    def receive(self, message: EventMessage | SnapshotMessage | ClosedInfo) -> None:
        now = self._client.now()
        if isinstance(message, EventMessage):
            self._apply(self._engine.receive_event(message, now))
        elif isinstance(message, SnapshotMessage):
            if self._client.is_connected:
                self._is_accepted = True
            self._apply(self._engine.receive_snapshot(message, now))
        else:
            self.close(message)

    def _apply(self, actions: list[OrderingAction]) -> None:
        for action in actions:
            if isinstance(action, GiveEvent):
                self._give(action.event)
            elif isinstance(action, ApplySnapshot):
                self._show(action)
            elif self._is_attached:
                # The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick.
                self.sync()
            else:
                # In the middle of a join the gateway would refuse a sync, so it waits for the join to end.
                self._sync_once_joined = True

        self._watch_engine()

    def _watch_engine(self) -> None:
        """The engine may want to be asked sooner than before."""
        if self._is_attached and (moment := self._engine.next_tick) is not None:
            self._client.wake(moment)

    def _show(self, applied: ApplySnapshot) -> None:
        snapshot = applied.snapshot
        self.view = snapshot.view
        self.members = snapshot.members
        self._members_size = sum(map(_size_of, snapshot.members))
        self.you = snapshot.you
        self.finish_ready_waiters(None)

        # Pages of history asked for without a position end before what the app has been given: after a first snapshot,
        # a new incarnation or a gap, that is where this snapshot's events begin.
        if self._page_incarnation != snapshot.ri or applied.history_gap:
            self._page_resets += 1
            self._page_incarnation = snapshot.ri
            self._page_before = applied.replayed[0].h if applied.replayed else (snapshot.h or 0) + 1

        self._history_gap = applied.history_gap

        # The kept events the app missed come first, then the state as it is now. They are queued together or not at
        # all.
        queue = self._client.handlers
        calls = len(self._snapshot_handlers) + sum(self._handler_count(kept.name) for kept in applied.replayed)
        self.is_skipping = not queue.has_room(max(calls, 1), snapshot.size)
        if self.is_skipping:
            # Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and told
            # of no gap leaves no debt: naming an older place for it would replay events the client never missed.
            if applied.replayed or applied.history_gap:
                self._engine.history_not_given(applied.place + 1)
            self._start_skipping()
            return

        self._snapshot_asked_at = None
        share = _share(snapshot.size, calls)
        for kept in applied.replayed:
            self._queue(kept.name, kept.data, EventMeta(0, kept.h, replayed=True), share)
        info = SnapshotInfo(snapshot.members, snapshot.you, applied.history_gap)
        for handler in self._snapshot_handlers:
            queue.add(handler, snapshot.view, info, size=share)

    def _give(self, event: EventMessage) -> None:
        if event.name == PRESENCE:
            member = member_of(event.data)
            if member is None:
                return
            self._keep_member(member)
            if self.you is not None and self.you.player == member.player:
                self.you = member
            calls = len(self._presence_handlers)
            if self._can_call_handlers(calls, event.size):
                for handler in self._presence_handlers:
                    self._client.handlers.add(handler, member, size=_share(event.size, calls))
        elif not event.name.startswith("$"):
            calls = self._handler_count(event.name)
            if self._can_call_handlers(calls, event.size):
                self._queue(event.name, event.data, EventMeta(event.seq, event.h), _share(event.size, calls))
            elif event.h is not None:
                # The app does not get this event, and is owed it, because the room keeps it: the engine then names a
                # place before it, and the snapshot the room carries on from replays it.
                self._engine.history_not_given(event.h)

    def _keep_member(self, member: Member) -> None:
        """Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the
        largest message the client accepts is none that a room can have: the member is left out of it then, until a
        snapshot has them."""
        others = [other for other in self.members if other.player != member.player]
        if len(others) != len(self.members):
            self._members_size -= sum(_size_of(other) for other in self.members if other.player == member.player)
        size = self._members_size + _size_of(member)
        if member.status is not PresenceStatus.LEFT and size <= self._client.settings.max_incoming_message_bytes:
            others.append(member)
            self._members_size = size
        self.members = tuple(others)

    # Calling the app's handlers

    def _handler_count(self, event: str) -> int:
        return len(self._event_handlers.get(event, ())) + len(self._event_handlers.get(None, ()))

    def _queue(self, name: str, data: Any, meta: EventMeta, share: int) -> None:
        for handler in self._event_handlers.get(name, ()):
            self._client.handlers.add(handler, data, meta, size=share)
        for handler in self._event_handlers.get(None, ()):
            self._client.handlers.add(handler, name, data, meta, size=share)

    def _can_call_handlers(self, calls: int, size: int) -> bool:
        """Whether the handler calls of one event of ``size`` bytes may be queued. When the app's handlers are so far
        behind that they may not, the room starts skipping: it keeps following its stream, so its members and its view
        stay current, but calls no handlers until a snapshot can be handed to the app. What the app sees is what it sees
        after a reconnect: events, then a snapshot that carries the effects of the events it missed, then the events
        after it."""
        if self.is_skipping:
            return False
        if calls == 0 or self._client.handlers.has_room(calls, size):
            return True
        self.is_skipping = True
        self._start_skipping()
        return False

    def _start_skipping(self) -> None:
        """Makes sure that ``tick`` is called once the app has caught up."""
        if self._snapshot_asked_at is not None:
            self._client.wake(self._snapshot_asked_at + _SNAPSHOT_RETRY)
        elif self._client.handlers.has_caught_up():
            self._client.wake(self._client.now())

    # Time

    def tick(self, now: int) -> None:
        late = [waiter for waiter in self._ready_waiters if now >= waiter.deadline]
        if late:
            self._ready_waiters = [waiter for waiter in self._ready_waiters if now < waiter.deadline]
            for waiter in late:
                waiter.done(OutcomeUnknownError(waiter.command_id))

        if self.is_closed or not self._client.is_connected:
            return
        if self._is_attached:
            # The app has caught up with what was queued: get the state as it is now, and carry on from there. Until
            # then, the queue of handler calls says when that is.
            asked_at = self._snapshot_asked_at
            may_ask = self._sync_waiters is None and (asked_at is None or now >= asked_at + _SNAPSHOT_RETRY)
            if self.is_skipping and may_ask:
                self._snapshot_asked_at = now if self._client.handlers.has_caught_up() else None
                if self._snapshot_asked_at is not None:
                    self._client.wake(now + _SNAPSHOT_RETRY)
                    self.sync(fresh=True)

            self._apply(self._engine.tick(now))
        elif self._next_rejoin_at is not None and now >= self._next_rejoin_at:
            # A join that failed for a passing reason is tried again while the connection stays up. Without this the
            # room would stay detached, and silently stale, until the connection happened to drop.
            self._next_rejoin_at = None
            self.rejoin()

    def next_deadline(self) -> int | None:
        """When ``tick`` has something to do next, if nothing arrives before."""
        moments = [waiter.deadline for waiter in self._ready_waiters]
        if not self.is_closed and self._client.is_connected:
            if self._is_attached:
                if (moment := self._engine.next_tick) is not None:
                    moments.append(moment)
                # Before the first try, the queue of handler calls says when the app has caught up. A sync says when it
                # is over.
                if self.is_skipping and self._snapshot_asked_at is not None and self._sync_waiters is None:
                    moments.append(self._snapshot_asked_at + _SNAPSHOT_RETRY)
            elif self._next_rejoin_at is not None:
                moments.append(self._next_rejoin_at)
        return min(moments, default=None)

    # Syncing

    def sync(self, fresh: bool = False, done: Callable[[], None] = _nothing) -> None:
        """Asks the server whether the client is where the room is.

        :param fresh: Ask for a snapshot even when the client has every event.
        :param done: Called when the sync is over, whatever its outcome.
        """
        if self.is_closed or not self._is_attached:
            done()
            return
        if self._sync_waiters is not None:
            self._sync_waiters.append(done)
            return
        self._sync_waiters = [done]
        position = self._engine.current

        def answered(result: ReplyMessage | GrainWireError) -> None:
            # Without a reply, the engine asks again.
            if isinstance(result, ReplyMessage):
                self._sync_answered(result)
            waiters, self._sync_waiters = self._sync_waiters or [], None
            for waiter in waiters:
                waiter()
            # It may have to ask again (see ``next_deadline``).
            if self.is_skipping:
                self._start_skipping()

        self._client.request(
            Kind.SYNC,
            self.key,
            "sys/sync",
            _SYNC_TIMEOUT,
            answered,
            ri=position.ri,
            se=position.se,
            seq=position.seq if self._engine.is_ready and not fresh else -1,
            h=position.h,
        )

    def _sync_answered(self, reply: ReplyMessage) -> None:
        now = self._client.now()
        if reply.status == "ok" and reply.code == "in-sync":
            self._apply(self._engine.confirm_in_sync(now))
        elif reply.status == "ok" and reply.code == "resynced":
            self._apply(self._engine.confirm_resynced(reply.ri, reply.se, reply.at, now))
        elif reply.code == "room-not-found":
            self.close(ClosedInfo(ClosedReason.LOST))
        elif reply.code == "not-member":
            self.close(ClosedInfo(ClosedReason.REMOVED))
        elif reply.code == "not-joined":
            self._detach()
            self.rejoin()
