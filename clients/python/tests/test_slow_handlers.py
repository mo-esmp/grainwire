"""An app whose handlers cannot keep up with a room, against a gateway the test scripts."""

import asyncio
import itertools
from typing import Any

import pytest
from scripted_gateway import JOINED, RESYNCED, ROOM, ScriptedGateway, changed, ok, sized, snapshot, watch

from grainwire import GrainWireClient, Room


class App:
    """An app that is busy with something until the test says that it goes on. One handler call waits for that, and all
    others behind it."""

    def __init__(self, client: GrainWireClient, room: Room) -> None:
        self._idle = asyncio.Event()
        self.seen = watch(room)
        client.on_state_change(lambda state: self.seen.append(f"state {state}"))
        room.on_closed(lambda info: self.seen.append(f"closed {info.reason}"))

    def block(self, room: Room) -> None:
        """Holds up the snapshot handler that is called next."""

        async def wait(*_: object) -> None:
            await self._idle.wait()

        self._remove = room.on_snapshot(wait)

    async def go_on(self, gateway: ScriptedGateway) -> None:
        self._idle.set()
        self._remove()
        await gateway.settle()


async def busy(
    gateway: ScriptedGateway, first: dict[str, Any] | None = None, *, limit: int, **settings: Any
) -> tuple[App, GrainWireClient, Room]:
    """An app that is busy in a handler of the room's first snapshot. ``limit`` calls may wait behind it."""
    client, room = await gateway.joined(first, max_pending_handler_calls=limit, **settings)
    app = App(client, room)
    await gateway.settle()
    app.block(room)
    await gateway.settle()
    return app, client, room


async def test_calls_that_wait_for_a_busy_app_are_limited_and_the_room_carries_on_from_a_snapshot(
    gateway: ScriptedGateway,
) -> None:
    app, _, room = await busy(gateway, limit=10)

    # Fifty events arrive while the app is busy. The client keeps reading its connection all the while: a request sent
    # after the events is answered.
    for seq in range(1, 51):
        await gateway.deliver(changed(seq, seq))
    probing = await gateway.start(room.request("add"))
    await gateway.reply(await gateway.until_sent("cmd/add", 1), ok(50))
    assert probing.result() == 50

    # The room asks the server for nothing as long as the app has not caught up.
    await gateway.wait(14_000)
    assert gateway.sent("sys/sync") == []
    assert app.seen == ["S0"]

    # The app works off what waited: ten events, not fifty. Then the room asks for the state as it is now.
    await app.go_on(gateway)
    [sync] = gateway.sent("sys/sync")
    assert sync.body["seq"] == -1
    await gateway.deliver(snapshot(50, 50))
    await gateway.reply(sync, RESYNCED)
    await gateway.deliver(changed(51, 51))

    # What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed, and the
    # events after it.
    assert app.seen == ["S0", *(f"E{seq}#{seq}" for seq in range(1, 11)), "S50", "E51#51"]
    assert room.view == {"value": 50}


async def test_calls_that_wait_for_a_busy_app_are_limited_by_the_size_of_their_messages_too(
    gateway: ScriptedGateway,
) -> None:
    app, _, room = await busy(gateway, limit=1000, max_incoming_message_bytes=4_096)
    # A message counts once, however many handlers it is for.
    room.on("changed", lambda *_: None)
    room.on_any(lambda *_: None)

    # 16 times 4,096 bytes may wait: 16 of these events, and not 17.
    for seq in range(1, 31):
        await gateway.deliver(sized(changed(seq, seq), 4_000))
    assert gateway.sent("sys/sync") == []
    await app.go_on(gateway)
    [sync] = gateway.sent("sys/sync")
    assert sync.body["seq"] == -1
    await gateway.deliver(snapshot(30, 30))
    await gateway.reply(sync, RESYNCED)

    # What was called makes room again.
    for seq in range(31, 61):
        await gateway.deliver(sized(changed(seq, seq), 4_000))
    assert app.seen == ["S0", *(f"E{n}#{n}" for n in range(1, 17)), "S30", *(f"E{n}#{n}" for n in range(31, 61))]


async def test_kept_events_whose_calls_were_skipped_are_replayed_with_the_snapshot_the_room_carries_on_from(
    gateway: ScriptedGateway,
) -> None:
    app, _, _ = await busy(gateway, snapshot(h=0), limit=10)
    for seq in range(1, 51):
        await gateway.deliver(changed(seq, seq, h=seq))

    # The room names the last kept event the app was given, not the last one that arrived.
    await app.go_on(gateway)
    sync = await gateway.until_sent("sys/sync", 1)
    assert sync.body == {"cmd": sync.cmd, "ri": "i1", "se": "e1", "seq": -1, "h": 10}

    # The server answers with the newest of what was missed and tells of the rest.
    await gateway.deliver(snapshot(50, 50, h=50, after=10, missed=[(49, 49), (50, 50)], gap=True))
    await gateway.reply(sync, RESYNCED)
    await gateway.deliver(changed(51, 51, h=51))
    given = [f"E{seq}#{seq}h{seq}" for seq in range(1, 11)]
    assert app.seen == ["S0", *given, "E49h49r", "E50h50r", "S50!", "E51#51h51"]


async def test_a_late_snapshot_does_not_make_the_room_forget_the_kept_events_the_app_was_not_given(
    gateway: ScriptedGateway,
) -> None:
    app, _, _ = await busy(gateway, snapshot(se="e2", h=4), limit=2)
    # Events 5 and 6 wait for the app. There is no room for event 7.
    for seq in range(1, 4):
        await gateway.deliver(changed(seq, seq + 4, se="e2", h=seq + 4))
    await app.go_on(gateway)

    # A snapshot of an epoch the client never saw was on its way for a long time. It ends before event 7 and says
    # nothing of it.
    await gateway.deliver(snapshot(3, 4, h=4))
    assert app.seen == ["S0", "E5#1h5", "E6#2h6", "S4"]

    # The room is asked with the place before event 7, whichever sync gets there, and its answer brings the event.
    syncs = gateway.sent("sys/sync")
    assert {sync.body["h"] for sync in syncs} == {6}
    await gateway.deliver(snapshot(3, 7, se="e2", h=7, after=6, missed=[(7, 7)]))
    await gateway.reply(syncs[-1], RESYNCED | {"ri": "i1", "se": "e2", "at": 3})
    assert app.seen[-2:] == ["E7h7r", "S7"]
    await gateway.deliver(changed(4, 8, se="e2", h=8))
    assert app.seen[-1] == "E8#4h8"


async def test_a_room_that_is_skipping_asks_again_when_its_snapshot_does_not_come_and_names_its_place(
    gateway: ScriptedGateway,
) -> None:
    app, _, _ = await busy(gateway, snapshot(h=0), limit=10)
    for seq in range(1, 21):
        await gateway.deliver(changed(seq, seq, h=seq))
    await app.go_on(gateway)
    first = await gateway.until_sent("sys/sync", 1)
    await gateway.reply(first, RESYNCED)  # and its snapshot is lost
    second = await gateway.until_sent("sys/sync", 2)
    assert 2000 <= second.at - first.at <= 2100
    assert first.body["h"] == second.body["h"] == 10

    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert rejoin.body["h"] == 10
    await gateway.deliver(snapshot(20, 20, h=20, after=10, missed=[(h, h) for h in range(11, 21)]))
    await gateway.reply(rejoin, JOINED)
    assert app.seen[11:] == ["state reconnecting", "state connected", *(f"E{h}h{h}r" for h in range(11, 21)), "S20"]


async def test_a_snapshot_the_app_has_no_place_for_is_asked_for_again_once_it_has(gateway: ScriptedGateway) -> None:
    app, _, room = await busy(gateway, limit=2)
    for seq in range(1, 4):
        await gateway.deliver(changed(seq, seq))

    # The app syncs by itself, while its handlers are still behind.
    syncing = await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 1)
    await gateway.deliver(snapshot(3, 3))
    await gateway.reply(sync, RESYNCED)
    assert syncing.done()
    assert room.view == {"value": 3}
    await app.go_on(gateway)
    assert app.seen == ["S0", "E1#1", "E2#2"]
    again = await gateway.until_sent("sys/sync", 2)
    await gateway.deliver(snapshot(3, 3))
    await gateway.reply(again, RESYNCED)
    assert app.seen[-1] == "S3"


async def test_kept_events_in_a_snapshot_the_app_has_no_place_for_come_with_the_next_one(
    gateway: ScriptedGateway,
) -> None:
    app, _, _ = await busy(gateway, snapshot(h=0), limit=2)
    for seq in range(1, 3):
        await gateway.deliver(changed(seq, seq, h=seq))

    # The room restarts, and what it kept meanwhile comes with its snapshot, while the app is still behind.
    await gateway.deliver(snapshot(0, 4, se="e2", h=4, after=2, missed=[(3, 3), (4, 4)]))
    assert app.seen == ["S0"]
    await app.go_on(gateway)
    sync = await gateway.until_sent("sys/sync", 1)
    assert sync.body["h"] == 2
    await gateway.deliver(snapshot(0, 4, se="e2", h=4, after=2, missed=[(3, 3), (4, 4)]))
    await gateway.reply(sync, RESYNCED)
    assert app.seen == ["S0", "E1#1h1", "E2#2h2", "E3h3r", "E4h4r", "S4"]


async def test_a_client_whose_app_stays_behind_does_not_wake_over_and_over(
    gateway: ScriptedGateway, monkeypatch: pytest.MonkeyPatch
) -> None:
    app, _, _ = await busy(gateway, snapshot(h=0), limit=2)
    for seq in range(1, 4):
        await gateway.deliver(changed(seq, seq, h=seq))
    # It has caught up for a moment, and the server does not answer the sync that follows.
    await app.go_on(gateway)
    await gateway.until_sent("sys/sync", 1)
    await gateway.wait(2500)
    ticks: list[int] = []
    core = gateway.cores[0]
    tick = core._tick

    def counted(now: int) -> None:
        ticks.append(now)
        tick(now)

    monkeypatch.setattr(core, "_tick", counted)
    await gateway.wait(2000)
    # All there is to do is to send the sync again.
    assert len(ticks) <= 2


async def test_the_news_that_a_room_is_closed_or_the_connection_lost_reaches_an_app_that_is_behind(
    gateway: ScriptedGateway,
) -> None:
    app, client, _ = await busy(gateway, limit=2)
    for seq in range(1, 6):
        await gateway.deliver(changed(seq, seq))
    await gateway.deliver({"t": "$closed", "room": ROOM, "ri": "i1", "d": {"reason": "kicked"}})
    await gateway.connection.end()
    client.close()
    await gateway.settle()
    await app.go_on(gateway)
    assert app.seen == ["S0", "E1#1", "E2#2", "closed kicked", "state reconnecting", "state disconnected"]


async def test_other_work_of_the_event_loop_gets_a_turn_between_many_handler_calls(gateway: ScriptedGateway) -> None:
    app, _, _ = await busy(gateway, limit=1000)
    for seq in range(1, 201):
        await gateway.deliver(changed(seq, seq))
    seen_at_turns: list[int] = []

    async def other_work() -> None:
        while len(app.seen) < 201:
            seen_at_turns.append(len(app.seen))
            await asyncio.sleep(0)

    loop = asyncio.get_running_loop()
    working = loop.create_task(other_work())
    await app.go_on(gateway)
    await working
    assert len(app.seen) == 201
    assert 6 <= len(set(seen_at_turns)) <= 10


async def test_an_app_that_stays_slower_than_the_room_gets_snapshots_and_never_goes_backwards(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined(max_pending_handler_calls=5)
    seen: list[tuple[str, int]] = []

    async def slow(data: Any, _: object) -> None:
        seen.append(("event", data["value"]))
        await asyncio.sleep(0.003)

    room.on_snapshot(lambda view, _: seen.append(("snapshot", view["value"])))
    room.on("changed", slow)
    answered = 0

    async def answer_syncs(position: int) -> None:
        nonlocal answered
        for sync in gateway.sent("sys/sync")[answered:]:
            answered += 1
            await gateway.deliver(snapshot(position, position))
            await gateway.reply(sync, RESYNCED)

    # The room produces events three times as fast as the app takes them. Every sync is answered with a snapshot of
    # where the room is. Then the room goes quiet, and the app ends up where the room is.
    for seq in range(1, 301):
        await gateway.deliver(changed(seq, seq))
        await answer_syncs(seq)
        await gateway.wait(1)
    for _ in range(300):
        await gateway.wait(10)
        await answer_syncs(300)

    # The app missed events, and was told so with a snapshot each time: an event always follows the event or the
    # snapshot right before it.
    assert seen[-1][1] == 300
    assert sum(kind == "snapshot" for kind, _ in seen) > 1
    assert 1 <= sum(kind == "event" for kind, _ in seen) < 300
    for (_, before), (kind, after) in itertools.pairwise(seen):
        assert after >= before if kind == "snapshot" else after == before + 1
