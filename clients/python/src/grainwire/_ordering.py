"""Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see."""

from dataclasses import dataclass

from ._protocol import EventMessage, KeptEvent, SnapshotMessage

_MAX_RETIRED = 16
_NEVER = -(1 << 52)


@dataclass(frozen=True, slots=True)
class OrderingOptions:
    """The times and limits of an ``OrderingEngine``. All times are in milliseconds."""

    gap_wait: int = 250
    """How long to wait for a missing event before asking the server for a snapshot."""
    sync_interval: int = 15_000
    """A room that has been silent this long is checked against the server."""
    sync_retry: int = 2_000
    """Minimum time between two sync requests while the client is still behind."""
    max_buffered: int = 2_000
    """Events held while waiting for a missing one."""
    max_buffered_bytes: int = 16 * 1_048_576
    """The most bytes those events may have. One event is held whatever its size."""


@dataclass(slots=True)
class ApplySnapshot:
    """Give the app a snapshot."""

    snapshot: SnapshotMessage
    replayed: tuple[KeptEvent, ...]
    """The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the
    snapshot."""
    history_gap: bool
    """True when kept events may have been missed that are not in ``replayed``."""
    place: int
    """The client's place in the room's history before this snapshot. A caller that does not give the app the snapshot
    and its replayed events passes it, plus one, to ``OrderingEngine.history_not_given``."""


@dataclass(slots=True)
class GiveEvent:
    """Give the app an event."""

    event: EventMessage


class SendSync:
    """Ask the server whether the client is where the room is."""

    __slots__ = ()


OrderingAction = ApplySnapshot | GiveEvent | SendSync
"""What the client does with something that arrived, or because time has passed."""


@dataclass(frozen=True, slots=True)
class StreamPosition:
    """How far a client has got in a room's stream, as a sync request names it."""

    ri: str | None
    se: str | None
    seq: int
    h: int | None = None
    """The client's place in the room's history: the position of the last kept event the app was given. None when there
    is nothing to tell the room: the client has seen no kept event and is not asking for a catch-up."""


class OrderingEngine:
    """A snapshot, then that player's events in order, each exactly once.

    It does no I/O and owns no timers: callers pass in the current time and act on the returned actions. That keeps it
    testable against any network behaviour.

    A port of ``clients/ts/src/ordering.ts``, with the rules for a queue of handler calls of the .NET client; the traces
    in ``docs/protocol-golden/ordering`` hold all of them to the same rules. One room has one engine.
    """

    def __init__(self, options: OrderingOptions, now: int) -> None:
        self._options = options
        self._stream: tuple[str, str] | None = None
        self._position = 0
        self._retired: list[tuple[str, str]] = []
        self._buffer: dict[tuple[str, str, int], EventMessage] = {}
        self._buffered_bytes = 0
        self._refused: SnapshotMessage | None = None
        self._waiting_since: int | None = None
        self._last_sync_at = _NEVER
        self._last_activity_at = now

        # The position of the newest kept event applied, or of the newest snapshot applied, whichever is later. It
        # belongs to the incarnation the client follows.
        self._history = 0

        # The lowest position of a kept event that was applied here but never given to the app (see history_not_given).
        self._not_given_from: int | None = None

        # A snapshot that was held back because applying it could have skipped kept events (see receive_snapshot).
        self._held: SnapshotMessage | None = None

    @property
    def _place(self) -> int:
        """The client's place in the room's history: the position of the last kept event the app was given."""
        if self._not_given_from is None:
            return self._history
        return min(self._not_given_from - 1, self._history)

    @property
    def current(self) -> StreamPosition:
        """What the client has processed so far; sent with a sync request."""
        ri, se = self._stream or (None, None)
        # A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
        place = self._place
        named = place > 0 or self._held is not None or self._not_given_from is not None
        return StreamPosition(ri, se, self._position, place if named else None)

    @property
    def is_ready(self) -> bool:
        """True once the client has a snapshot of the room."""
        return self._stream is not None

    @property
    def next_tick(self) -> int | None:
        """The first moment at which ``tick`` asks for a sync if nothing arrives before, or None when it will not
        ask."""
        moments = []
        if self._held is not None:
            moments.append(self._last_sync_at + self._options.sync_retry)
        elif self._waiting_since is not None:
            moments.append(
                max(self._waiting_since + self._options.gap_wait, self._last_sync_at + self._options.sync_retry)
            )
        if self.is_ready:
            moments.append(max(self._last_activity_at, self._last_sync_at) + self._options.sync_interval)
        return min(moments, default=None)

    def history_not_given(self, start: int) -> None:
        """Says that the app was not given the kept events from history position ``start`` on, although they were
        applied here: the caller dropped their handler calls. The place the client names to the server goes back to just
        before them, and stays there until a snapshot's catch-up has brought them again."""
        self._not_given_from = start if self._not_given_from is None else min(start, self._not_given_from)

    def expect_baseline(self, now: int) -> None:
        """Call when a snapshot should have arrived (after a successful join) but may have been lost."""
        if not self.is_ready and self._waiting_since is None:
            self._waiting_since = now

    def receive_snapshot(self, snapshot: SnapshotMessage, now: int) -> list[OrderingAction]:
        self._last_activity_at = now
        self._refused = None
        if self._stream is not None:
            stream = (snapshot.ri, snapshot.se)
            if stream == self._stream:
                # An older baseline of the stream we are already following would move the app backwards.
                if snapshot.at < self._position:
                    return []
            elif stream in self._retired:
                # A stream the client has left does not come back, so this snapshot was on its way for a long time.
                # Following it would show the app an old state, and events it already has a second time. It is kept for
                # the one case in which the server says otherwise (see confirm_resynced).
                self._refused = snapshot
                return []

            if self._could_hide_kept_events(snapshot):
                # Held back, and the room is asked with the place; its answer carries the catch-up (see confirm_in_sync
                # for the other answer).
                self._held = snapshot
                self._last_sync_at = now
                return [SendSync()]

        return self._accept(snapshot, now)

    def receive_event(self, event: EventMessage, now: int) -> list[OrderingAction]:
        self._last_activity_at = now

        # Out of place are: an event before any snapshot, or from another epoch or incarnation, which can only be placed
        # once a snapshot arrives; and one behind a gap, held to give the missing ones a moment to arrive.
        if self._is_current(event):
            if event.seq <= self._position:
                return []
            if event.seq == self._position + 1:
                self._advance(event)
                actions: list[OrderingAction] = [GiveEvent(event)]
                if self._buffer:
                    self._drain(actions)
                self._update_waiting(now)
                return actions

        self._hold(event)
        if self._waiting_since is None:
            self._waiting_since = now
        return []

    def confirm_in_sync(self, now: int) -> list[OrderingAction]:
        """The server answered a sync with "in-sync": this stream is the current one and nothing up to ``seq`` is
        missing.

        Returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied
        now.
        """
        self._last_activity_at = now

        # Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
        # current. Keeping it would make the client ask for a sync again and again. Later events of this stream were
        # sent after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
        self._drop_stale()

        # A snapshot was held back because kept events might have been missed. The server says the client has every
        # event sent to it, so none was: the events in between arrived while the sync was on its way. The snapshot's
        # history position is then the client's place, and the snapshot is applied unless it is older than where the
        # client is by now. Not so while the app is owed kept events it was not given (history_not_given): "in sync"
        # speaks of what arrived here, not of what reached the app, and applying the snapshot would write the debt off.
        # The held snapshot is dropped, and the caller's next snapshot, asked for with the place, pays it.
        held, self._held = self._held, None
        if held is not None and self._not_given_from is None and (held.ri, held.se) == self._stream:
            if held.at >= self._position:
                return self._accept(held, now)
            self._history = max(self._history, held.h or 0)

        self._update_waiting(now)
        return []

    def confirm_resynced(self, ri: str | None, se: str | None, at: int | None, now: int) -> list[OrderingAction]:
        """The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current,
        and the reply says which one (None where the reply has none).

        If that very snapshot was refused because it belongs to a stream the client had left, the client was wrong about
        which of the two streams is over (it had followed a late snapshot of an epoch it had never seen), and the
        snapshot is applied after all.
        """
        # That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost,
        # and a late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot
        # the reply names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to
        # arrive is kept.
        refused = self._refused
        if refused is None or (refused.ri, refused.se, refused.at) != (ri, se, at):
            return []
        if self._could_hide_kept_events(refused):
            # The sync named no place, since the client has seen no kept event. The next one does, and tick sends it.
            self._held = refused
            self._refused = None
            return []

        return self._accept(refused, now)

    def tick(self, now: int) -> list[OrderingAction]:
        """Call when ``next_tick`` has come. Returns a sync action when the client should check itself against the
        server."""
        next_tick = self.next_tick
        if next_tick is None or now < next_tick:
            return []
        self._last_sync_at = now
        return [SendSync()]

    def _is_current(self, event: EventMessage) -> bool:
        return self._stream is not None and self._stream[1] == event.se and self._stream[0] == event.ri

    def _could_hide_kept_events(self, snapshot: SnapshotMessage) -> bool:
        """True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know
        that place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the
        very position the client has reached, and the app was given all of it: then every event sent to this player is
        here already."""
        if self._stream is None or snapshot.ri != self._stream[0]:
            return False
        if snapshot.after is not None or (snapshot.h or 0) <= self._place:
            return False
        has_everything = snapshot.se == self._stream[1] and snapshot.at == self._position
        return not has_everything or self._not_given_from is not None

    def _advance(self, event: EventMessage) -> None:
        self._position = event.seq
        if event.h is not None and event.h > self._history:
            self._history = event.h

    def _accept(self, snapshot: SnapshotMessage, now: int) -> list[OrderingAction]:
        # The place belongs to an incarnation: a room created again under the same id starts its history over.
        known = self._stream is not None and self._stream[0] == snapshot.ri
        place = self._place if known else 0

        # Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the
        # catch-up when the room says so, or when the catch-up was computed from a later place than the client's.
        replayed: tuple[KeptEvent, ...] = ()
        history_gap = False
        if snapshot.after is not None:
            replayed = tuple(kept for kept in snapshot.missed if kept.h > place)
            history_gap = snapshot.gap or snapshot.after > place

        # The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way
        # for a long time says nothing of it. Only another incarnation writes it off.
        covered = snapshot.h or 0
        if self._not_given_from is not None:
            self._not_given_from = max(self._not_given_from, covered + 1) if known and covered < self._history else None
        self._history = max(self._history if known else 0, covered)
        self._held = None

        stream = (snapshot.ri, snapshot.se)
        if self._stream is not None and self._stream != stream:
            # The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way
            # for as long as it takes a room to restart that often.
            self._retired.append(self._stream)
            if len(self._retired) > _MAX_RETIRED:
                del self._retired[0]

        if stream in self._retired:
            self._retired.remove(stream)
        self._refused = None
        self._stream = stream
        self._position = snapshot.at
        self._drop_stale()

        actions: list[OrderingAction] = [ApplySnapshot(snapshot, replayed, history_gap, place)]
        self._drain(actions)
        self._update_waiting(now)
        if self._not_given_from is not None:
            # Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
            self._last_sync_at = now
            actions.append(SendSync())
        return actions

    def _drop_stale(self) -> None:
        """Keeps only the held events that can still follow in the current stream."""
        if self._buffer:
            self._buffer = {
                key: event
                for key, event in self._buffer.items()
                if self._is_current(event) and event.seq > self._position
            }
            self._buffered_bytes = sum(event.size for event in self._buffer.values())

    def _hold(self, event: EventMessage) -> None:
        key = (event.ri, event.se, event.seq)
        if key in self._buffer:
            return
        self._buffer[key] = event
        self._buffered_bytes += event.size
        while len(self._buffer) > self._options.max_buffered or (
            self._buffered_bytes > self._options.max_buffered_bytes and len(self._buffer) > 1
        ):
            self._buffered_bytes -= self._buffer.pop(next(iter(self._buffer))).size

    def _drain(self, actions: list[OrderingAction]) -> None:
        if self._stream is None:
            return
        while event := self._buffer.pop((*self._stream, self._position + 1), None):
            self._buffered_bytes -= event.size
            self._advance(event)
            actions.append(GiveEvent(event))

    def _update_waiting(self, now: int) -> None:
        if not self._buffer:
            self._waiting_since = None
        elif self._waiting_since is None:
            self._waiting_since = now
