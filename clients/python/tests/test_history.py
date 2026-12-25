"""Kept events and pages of history, against a gateway the test scripts."""

import asyncio

import pytest
from scripted_gateway import IN_SYNC, JOINED, RESYNCED, Published, ScriptedGateway, changed, snapshot, watch

from grainwire import HistoryEvent, HistoryPage, NotSentError, RejectedError


async def test_a_room_names_its_place_after_a_reconnect_and_gets_the_missed_kept_events_before_the_snapshot(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined(snapshot(h=2))
    seen = watch(room)
    await gateway.deliver(changed(1, 1, h=3))
    await gateway.reconnected()

    # The join after the reconnect says which room the client followed and how far it got in its history.
    rejoin = await gateway.until_sent("sys/join", 2)
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "ri": "i1", "h": 3}

    # The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which
    # the app already has.
    await gateway.deliver(snapshot(0, 5, h=6, after=3, missed=[(3, 1), (5, 4), (6, 5)], se="e2"))
    await gateway.reply(rejoin, JOINED)
    await gateway.deliver(changed(1, 6, h=7, se="e2"))
    assert seen == ["S0", "E1#1h3", "E4h5r", "E5h6r", "S5", "E6#1h7"]


async def test_a_room_that_has_seen_no_kept_event_names_no_place(gateway: ScriptedGateway) -> None:
    await gateway.joined()
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False}


async def test_a_sync_names_the_place_and_the_app_is_told_of_a_gap_in_the_catch_up(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(snapshot(h=2))
    seen = watch(room)
    syncing = await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 1)
    assert sync.body == {"cmd": sync.cmd, "ri": "i1", "se": "e1", "seq": 0, "h": 2}
    await gateway.deliver(snapshot(300, 300, h=400, after=2, missed=[(399, 298), (400, 299)], gap=True))
    await gateway.reply(sync, RESYNCED)
    assert syncing.done()
    assert seen == ["S0", "E298h399r", "E299h400r", "S300!"]

    # A handler added afterwards gets the snapshot the room has, and is told of its gap too.
    late = watch(room)
    await gateway.settle()
    assert late == ["S300!"]


async def test_a_snapshot_that_could_hide_kept_events_is_held_back_until_the_room_has_been_asked(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined(snapshot(h=2))
    seen = watch(room)

    # The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the room
    # was never told where this client is. The client does not apply it; it asks, from where it stands.
    await gateway.deliver(changed(1, 1, h=3), snapshot(0, 9, h=5, se="e2"))
    sync = await gateway.until_sent("sys/sync", 1)
    assert sync.body == {"cmd": sync.cmd, "ri": "i1", "se": "e1", "seq": 1, "h": 3}
    assert seen == ["S0", "E1#1h3"]
    assert room.view == {"value": 0}
    await gateway.deliver(snapshot(0, 9, h=5, after=3, missed=[(4, 7), (5, 9)], se="e2"))
    await gateway.reply(sync, RESYNCED)
    assert seen == ["S0", "E1#1h3", "E7h4r", "E9h5r", "S9"]


async def test_a_snapshot_that_was_held_back_is_shown_when_the_room_says_that_nothing_was_missed(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined(snapshot(h=1))
    seen = watch(room)
    await gateway.deliver(snapshot(1, 5, h=2))
    sync = await gateway.until_sent("sys/sync", 1)
    await gateway.deliver(changed(1, 5, h=2))  # it had overtaken the event
    await gateway.reply(sync, IN_SYNC)
    assert seen == ["S0", "E5#1h2", "S5"]


async def test_a_room_asks_once_its_join_is_over_when_a_snapshot_is_held_back_in_the_middle_of_it(
    gateway: ScriptedGateway,
) -> None:
    await gateway.joined(snapshot(h=2))
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    await gateway.deliver(snapshot(0, 9, h=5, se="e2"))
    await gateway.wait(1000)
    assert gateway.sent("sys/sync") == []
    await gateway.reply(rejoin, JOINED)
    [sync] = gateway.sent("sys/sync")
    assert sync.body["h"] == 2


# Pages of history


async def page(gateway: ScriptedGateway, to: Published, positions: list[int], next: int | None = None) -> None:
    """Answers a request for history with a page of "changed" events at the given positions."""
    events = [{"t": "changed", "h": h, "d": {"value": h * 10}} for h in positions]
    more = {} if next is None else {"next": next}
    await gateway.reply(to, {"status": "ok", "code": "history", "ri": "i1", "events": events, **more})


def positions(paging: asyncio.Task[HistoryPage]) -> list[int]:
    return [event.position for event in paging.result().events]


async def test_pages_go_backwards_from_what_the_app_has_been_given(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(snapshot(h=10))
    await gateway.deliver(changed(1, 11, h=11))

    # Without a position the first page ends just before the join: the live event after it is not asked for again.
    paging = await gateway.start(room.history(limit=2))
    first = await gateway.until_sent("sys/history", 1)
    assert first.body == {"cmd": first.cmd, "ri": "i1", "before": 11, "limit": 2}
    await page(gateway, first, [8, 10], 8)
    events = (HistoryEvent("changed", 8, {"value": 80}), HistoryEvent("changed", 10, {"value": 100}))
    assert paging.result() == HistoryPage(events, more=True)

    # A position the app names does not move where the pages without one continue.
    paging = await gateway.start(room.history(before=5))
    named = await gateway.until_sent("sys/history", 2)
    assert named.body == {"cmd": named.cmd, "ri": "i1", "before": 5}
    await page(gateway, named, [])
    assert paging.result() == HistoryPage((), more=False)

    # The next page without a position ends where the first one began. It is the last: the reply names no next.
    paging = await gateway.start(room.history())
    second = await gateway.until_sent("sys/history", 3)
    assert second.body == {"cmd": second.cmd, "ri": "i1", "before": 8}
    await page(gateway, second, [3])
    assert positions(paging) == [3]

    # Arguments are checked before anything is sent.
    for arguments in ({"limit": 0}, {"limit": 101}, {"before": 0}):
        with pytest.raises(ValueError, match="must be"):
            await room.history(**arguments)
    assert len(gateway.sent("sys/history")) == 3


async def test_pages_asked_for_at_the_same_time_follow_one_another(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(snapshot(h=10))
    first = await gateway.start(room.history(limit=1))
    second = await gateway.start(room.history(limit=1))
    named = await gateway.start(room.history(limit=1, before=4))
    given_up = await gateway.start(room.history(limit=1))
    third = await gateway.start(room.history(limit=1))
    given_up.cancel()

    # Only the first is sent, and the one that names its position, which does not wait in that line.
    await gateway.wait(500)
    sent = {request.body["before"]: request for request in gateway.sent("sys/history")}
    assert set(sent) == {11, 4}
    await page(gateway, sent[11], [10], 10)
    assert positions(first) == [10]
    request = await gateway.until_sent("sys/history", 3)
    assert request.body["before"] == 10
    await page(gateway, request, [9], 9)
    assert positions(second) == [9]
    await page(gateway, sent[4], [3], 3)
    assert positions(named) == [3]
    request = await gateway.until_sent("sys/history", 4)
    assert request.body["before"] == 9
    await page(gateway, request, [8])
    assert positions(third) == [8]


async def test_pages_go_on_from_where_they_stood_when_one_fails(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(snapshot(h=10))
    first = await gateway.start(room.history(limit=1))
    second = await gateway.start(room.history(limit=1))
    await gateway.reply(gateway.sent("sys/history")[0], {"status": "rejected", "code": "bad-payload"})
    assert isinstance(first.exception(), RejectedError)
    request = await gateway.until_sent("sys/history", 2)
    assert request.body["before"] == 11
    await page(gateway, request, [10], 10)
    assert positions(second) == [10]


async def test_pages_do_not_move_back_when_one_arrives_after_a_gap_set_the_starting_point_anew(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined(snapshot(h=10))
    early = await gateway.start(room.history(limit=2))
    early_request = await gateway.until_sent("sys/history", 1)

    # While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
    await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 1)
    await gateway.deliver(snapshot(300, 300, h=500, after=10, missed=[(499, 1), (500, 2)], gap=True))
    await gateway.reply(sync, RESYNCED)
    await page(gateway, early_request, [9, 10], 9)
    assert positions(early) == [9, 10]
    late = await gateway.start(room.history(limit=2))
    late_request = await gateway.until_sent("sys/history", 2)
    assert late_request.body["before"] == 499
    await page(gateway, late_request, [497, 498], 497)
    assert positions(late) == [497, 498]


async def test_a_page_whose_caller_is_cancelled_is_not_asked_for_again(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(snapshot(h=9))
    first, second = await gateway.start(room.history()), await gateway.start(room.history())
    first.cancel()
    await gateway.settle()
    assert len(gateway.sent("sys/history")) == 2
    second.cancel()
    await gateway.wait(10_000)
    assert len(gateway.sent("sys/history")) == 2


async def test_a_thousand_pages_that_fail_at_once_end_in_order_and_one_more_is_not_taken(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined(snapshot(h=10))
    pages = [await gateway.start(room.history()) for _ in range(1000)]
    with pytest.raises(NotSentError):
        await room.history()
    client.close()
    await gateway.settle()
    assert all(page.exception() is not None for page in pages)
