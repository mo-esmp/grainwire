"""Joining rooms, following them and sending commands, against a gateway the test scripts. What needs a real server is
in test_live.py."""

import asyncio
import dataclasses
import itertools
import json
import math
from typing import Any

import pytest
from scripted_gateway import (
    IN_SYNC,
    JOINED,
    NOT_JOINED,
    RESYNCED,
    ROOM,
    UNAVAILABLE,
    ScriptedGateway,
    changed,
    ok,
    sized,
    snapshot,
    watch,
)

from grainwire import (
    ClientState,
    ClosedInfo,
    ClosedReason,
    Member,
    NotConnectedError,
    NotSentError,
    OutcomeUnknownError,
    PresenceStatus,
    RejectedError,
    Room,
    RoomClosedError,
    RoomError,
)

# A room whose server restarted


async def test_a_late_snapshot_of_an_epoch_the_room_has_left_is_not_shown(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    seen = watch(room)
    await gateway.deliver(
        changed(1, 1),
        # The room restarted on the server, and the client follows the new epoch.
        snapshot(0, 10, se="e2"),
        changed(1, 11, se="e2"),
        # What was still on its way from the old epoch: its snapshot, and an event the app already has.
        snapshot(),
        changed(1, 1),
        changed(2, 12, se="e2"),
    )
    assert seen == ["S0", "E1#1", "S10", "E11#1", "E12#2"]
    assert room.view == {"value": 10}


async def test_a_room_returns_from_a_late_snapshot_when_the_server_answers_its_sync(gateway: ScriptedGateway) -> None:
    # The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
    _, room = await gateway.joined(snapshot(4, 4, se="e2"))
    seen = watch(room)
    await gateway.deliver(snapshot(7, 70))

    # The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which snapshot
    # that was. The room follows e2 again.
    syncing = await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 1)
    await gateway.deliver(snapshot(5, 5, se="e2"))
    await gateway.reply(sync, {"status": "ok", "code": "resynced", "ri": "i1", "se": "e2", "at": 5})
    assert syncing.done()
    await gateway.deliver(changed(6, 6, se="e2"))
    assert seen == ["S4", "S70", "S5", "E6#6"]


async def test_C32_a_room_stays_on_its_epoch_when_the_snapshot_of_a_sync_is_lost_and_a_late_one_comes(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    seen = watch(room)
    await gateway.deliver(changed(1, 1), snapshot(0, 10, se="e2"), changed(1, 11, se="e2"))

    # The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the
    # reply is a snapshot of e1 that was still on its way.
    syncing = await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 1)
    await gateway.deliver(snapshot())
    await gateway.reply(sync, {"status": "ok", "code": "resynced", "ri": "i1", "se": "e2", "at": 3})
    assert syncing.done()

    # The room is still on e2: nothing of e1 is shown a second time.
    await gateway.deliver(changed(1, 1))
    assert seen == ["S0", "E1#1", "S10", "E11#1"]
    assert room.view == {"value": 10}


async def test_a_sync_that_one_caller_gives_up_goes_on_for_the_others(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    given_up, waiting = await gateway.start(room.sync()), await gateway.start(room.sync())
    given_up.cancel()
    await gateway.settle()
    assert given_up.cancelled()
    assert len(room._core._sync_waiters or []) == 1

    await gateway.reply(await gateway.until_sent("sys/sync", 1), IN_SYNC)
    assert waiting.done()
    assert len(gateway.sent("sys/sync")) == 1


async def test_C39_a_sync_of_an_earlier_connection_is_not_sent_on_the_next_one_and_does_not_end_the_sync_made_there(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    first = await gateway.start(room.sync())
    await gateway.until_sent("sys/sync", 1)
    await gateway.connection.end()
    assert first.done()
    await gateway.wait(500)
    await gateway.connection.accept()
    await gateway.deliver(snapshot(se="e2"))
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)

    second = await gateway.start(room.sync())
    sync = await gateway.until_sent("sys/sync", 2)
    # Past the first one's time, and not past the second one's.
    await gateway.wait(4500)
    assert not second.done()
    assert {sent.cmd for sent in gateway.sent("sys/sync")[1:]} == {sync.cmd}
    await gateway.reply(sync, IN_SYNC)
    assert second.done()


async def test_calls_of_sync_at_the_same_time_share_one_request(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    syncing = [await gateway.start(room.sync()) for _ in range(3)]
    [sync] = gateway.sent("sys/sync")
    assert not any(each.done() for each in syncing)
    await gateway.reply(sync, IN_SYNC)
    assert all(each.done() for each in syncing)


async def test_a_room_asks_for_a_snapshot_once_a_missing_event_has_had_its_time(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    seen = watch(room)
    await gateway.deliver(changed(2, 2))
    await gateway.wait(200)
    assert gateway.sent("sys/sync") == []
    await gateway.wait(200)
    [sync] = gateway.sent("sys/sync")
    assert sync.body["seq"] == 0

    # The event comes after all.
    await gateway.deliver(changed(1, 1))
    assert seen == ["S0", "E1#1", "E2#2"]


# The end of a room


@pytest.mark.parametrize(
    ("reason", "message", "code"), [("kicked", "bye", "not-member"), ("closed", "done", "room-not-found")]
)
async def test_a_room_keeps_its_reason_when_the_reply_to_a_request_comes_behind_the_notice(
    gateway: ScriptedGateway, reason: str, message: str, code: str
) -> None:
    _, room = await gateway.joined()
    closed: list[ClosedInfo] = []
    room.on_closed(closed.append)
    adding = await gateway.start(room.request("add", {"amount": 1}))
    command = await gateway.until_sent("cmd/add", 1)

    # The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
    await gateway.deliver({"t": "$closed", "room": ROOM, "ri": "i1", "d": {"reason": reason, "message": message}})
    await gateway.reply(command, {"status": "error", "code": code})
    assert isinstance(error := adding.exception(), RoomError)
    assert error.code == code
    assert closed == [ClosedInfo(ClosedReason(reason), message)]
    assert room.is_closed
    with pytest.raises(RoomClosedError) as raised:
        room.send("add")
    assert raised.value.reason == reason


@pytest.mark.parametrize("reason", list(ClosedReason))
async def test_the_app_is_told_why_its_room_is_closed(gateway: ScriptedGateway, reason: ClosedReason) -> None:
    _, room = await gateway.joined()
    closed: list[ClosedInfo] = []
    room.on_closed(closed.append)
    known = reason is not ClosedReason.LEFT  # no server says that
    body = {"reason": str(reason) if known else "something new", "message": "why"}
    await gateway.deliver({"t": "$closed", "room": ROOM, "ri": "i1", "d": body})
    assert closed == [ClosedInfo(reason if known else ClosedReason.CLOSED, "why")]


async def test_a_reply_that_says_the_player_is_out_ends_the_room(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    closed: list[ClosedInfo] = []
    room.on_closed(closed.append)
    adding = await gateway.start(room.request("add"))
    await gateway.reply(await gateway.until_sent("cmd/add", 1), {"status": "error", "code": "not-member"})
    assert isinstance(adding.exception(), RoomError)
    assert closed == [ClosedInfo(ClosedReason.REMOVED)]


@pytest.mark.parametrize("code", ["room-not-found", "stale-room"])
async def test_a_reply_that_says_the_room_is_gone_ends_it_as_lost(gateway: ScriptedGateway, code: str) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add"))
    await gateway.reply(await gateway.until_sent("cmd/add", 1), {"status": "error", "code": code})
    assert isinstance(adding.exception(), RoomError)
    assert room.closed_reason is ClosedReason.LOST


@pytest.mark.parametrize(
    ("code", "reason"), [("room-not-found", ClosedReason.LOST), ("not-member", ClosedReason.REMOVED)]
)
async def test_the_answer_to_a_sync_can_end_the_room(gateway: ScriptedGateway, code: str, reason: ClosedReason) -> None:
    _, room = await gateway.joined()
    syncing = await gateway.start(room.sync())
    await gateway.reply(await gateway.until_sent("sys/sync", 1), {"status": "error", "code": code})
    assert room.closed_reason is reason
    assert syncing.done()


async def test_a_sync_the_gateway_knows_no_member_for_makes_the_room_join_again(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.start(room.sync())
    await gateway.reply(await gateway.until_sent("sys/sync", 1), NOT_JOINED)
    with pytest.raises(NotConnectedError):
        room.send("add")
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    room.send("add")


async def test_what_the_app_asks_of_a_room_that_is_closed_fails(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.start(room.leave())
    published = len(gateway.published)
    for call in (room.request("add"), room.history(), room.history(before=5), room.sync()):
        with pytest.raises(RoomClosedError):
            await call
    await room.leave()  # again, which changes nothing
    assert len(gateway.published) == published


async def test_leaving_tells_the_server_and_ends_the_room_without_calling_its_handlers(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined()
    seen = watch(room)
    closed: list[ClosedInfo] = []
    room.on_closed(closed.append)
    await gateway.settle()
    leaving = await gateway.start(room.leave())
    assert room.closed_reason is ClosedReason.LEFT
    assert not leaving.done()
    await gateway.deliver(changed(1, 1))
    await gateway.reply(await gateway.until_sent("sys/leave", 1), ok())
    assert leaving.done()
    assert (seen, closed) == (["S0"], [])

    # A second time does nothing, and joining again gives a new room.
    await room.leave()
    assert len(gateway.sent("sys/leave")) == 1
    assert await gateway.join(client) is not room


# A join that fails


async def test_C31_a_room_is_left_again_when_the_server_accepted_the_join_and_only_the_reply_was_lost(
    gateway: ScriptedGateway,
) -> None:
    client = await gateway.connected(request_timeout=1000)
    joining = await gateway.start(client.join("counter", "r1"))
    await gateway.until_sent("sys/join", 1)
    # The snapshot shows that the server has this connection in the room. The reply never comes.
    await gateway.deliver(snapshot())
    await gateway.wait(1100)
    assert isinstance(joining.exception(), OutcomeUnknownError)
    assert len(gateway.sent("sys/leave")) == 1


async def test_C31_a_room_is_left_again_when_no_snapshot_follows_the_reply(gateway: ScriptedGateway) -> None:
    client = await gateway.connected(request_timeout=1000)
    joining = await gateway.start(client.join("counter", "r1"))
    await gateway.reply(await gateway.until_sent("sys/join", 1), JOINED)
    await gateway.wait(1100)
    assert isinstance(joining.exception(), OutcomeUnknownError)
    assert len(gateway.sent("sys/leave")) == 1


async def test_the_cleanup_after_a_join_is_sent_again_while_no_reply_to_it_arrives(gateway: ScriptedGateway) -> None:
    client = await gateway.connected(request_timeout=1000)
    joining = await gateway.start(client.join("counter", "r1"))
    await gateway.wait(1100)
    assert isinstance(joining.exception(), OutcomeUnknownError)
    first = await gateway.until_sent("sys/leave", 1)
    assert (await gateway.until_sent("sys/leave", 2)).cmd == first.cmd


async def test_C36_the_cleanup_after_a_join_is_not_sent_again_once_the_app_has_joined_anew(
    gateway: ScriptedGateway,
) -> None:
    client = await gateway.connected(request_timeout=1000)
    failed = await gateway.start(client.join("counter", "r1"))
    await gateway.wait(1100)
    assert isinstance(failed.exception(), OutcomeUnknownError)
    assert len(gateway.sent("sys/leave")) == 1

    # The server did the cleanup, but its reply is lost too. The app joins again at once, and this time it works.
    seen = watch(await gateway.join(client))

    # A second copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
    await gateway.wait(6000)
    await gateway.deliver(changed(1, 1))
    assert len(gateway.sent("sys/leave")) == 1
    assert seen == ["S0", "E1#1"]


async def test_C36_a_leave_is_not_sent_again_once_the_app_has_joined_the_room_anew(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()

    # The server let the player go, but its reply is lost. The app joins again at once.
    leaving = await gateway.start(room.leave())
    assert len(gateway.sent("sys/leave")) == 1
    again = await gateway.join(client)
    assert leaving.done()
    seen = watch(again)

    # A second copy of the leave would take the new membership with it. None is sent, and the room goes on.
    await gateway.wait(6000)
    await gateway.deliver(changed(1, 1))
    assert len(gateway.sent("sys/leave")) == 1
    assert seen == ["S0", "E1#1"]


async def test_there_is_nothing_to_leave_when_the_server_refused_the_join(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    joining = await gateway.start(client.join("counter", "r1"))
    refusal = {"status": "rejected", "code": "room-full", "reason": "No seat is left."}
    await gateway.reply(await gateway.until_sent("sys/join", 1), refusal)
    await gateway.wait(1000)
    assert isinstance(error := joining.exception(), RejectedError)
    assert (error.code, error.reason, str(error)) == ("room-full", "No seat is left.", "No seat is left.")
    assert gateway.sent("sys/leave") == []


@pytest.mark.parametrize(
    ("type", "id"), [("", "r1"), ("counter", "a/b"), ("counter", "a\n"), ("counter", "x" * 129), ("$user", "me")]
)
async def test_a_join_is_refused_before_anything_is_sent_when_a_name_is_not_one_the_server_takes(
    gateway: ScriptedGateway, type: str, id: str
) -> None:
    client = await gateway.connected()
    with pytest.raises(ValueError, match="must be 1 to 128 characters"):
        await client.join(type, id)
    assert gateway.published == []


# Joining from several places


async def test_calls_for_the_same_room_share_one_join_made_with_what_the_first_gave(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    seen: list[list[str]] = []

    def follow(room: Room) -> None:
        seen.append(watch(room))

    first = await gateway.start(client.join("counter", "r1", create=True, data={"role": "white"}, handlers=follow))
    second = await gateway.start(client.join("counter", "r1", data={"role": "black"}, handlers=follow))
    [join] = gateway.sent("sys/join")
    assert join.body == {"cmd": join.cmd, "create": True, "data": {"role": "white"}}
    await gateway.deliver(snapshot(), changed(1, 1))
    await gateway.reply(join, JOINED)
    assert first.result() is second.result()

    # The handlers were there before the first event. A room that is joined already gets those of a later call too.
    third = await gateway.start(client.join("counter", "r1", handlers=follow))
    assert third.result() is first.result()
    assert seen == [["S0", "E1#1"], ["S0", "E1#1"], ["S0"]]


async def test_a_join_goes_on_while_somebody_waits_for_it_and_is_given_up_when_nobody_does(
    gateway: ScriptedGateway,
) -> None:
    client = await gateway.connected()
    first = await gateway.start(client.join("counter", "r1"))
    second = await gateway.start(client.join("counter", "r1"))
    first.cancel()
    await gateway.settle()
    assert first.cancelled()
    assert gateway.sent("sys/leave") == []
    second.cancel()
    await gateway.settle()
    assert second.cancelled()

    # The server may have accepted it: its events must not go on coming here.
    assert len(gateway.sent("sys/leave")) == 1
    await gateway.join(client)


async def test_a_join_whose_handlers_cannot_be_added_fails_before_anything_is_sent(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()

    def broken(room: Room) -> None:
        raise LookupError("app bug")

    with pytest.raises(LookupError):
        await client.join("counter", "r1", handlers=broken)
    assert gateway.published == []
    await gateway.join(client)


async def test_a_join_whose_snapshot_is_lost_asks_for_another_one(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    joining = await gateway.start(client.join("counter", "r1"))
    await gateway.reply(gateway.sent("sys/join")[0], JOINED)
    joined_at = gateway.now()
    sync = await gateway.until_sent("sys/sync", 1)
    assert 250 <= sync.at - joined_at <= 350
    assert sync.body == {"cmd": sync.cmd, "seq": -1}
    assert not joining.done()
    await gateway.deliver(snapshot(3, 7))
    assert joining.result().view == {"value": 7}


async def test_a_join_fails_when_the_room_closes_before_its_first_snapshot(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    joining = await gateway.start(client.join("counter", "r1"))
    await gateway.reply(gateway.sent("sys/join")[0], JOINED)
    await gateway.deliver({"t": "$closed", "room": ROOM, "ri": "i1", "d": {"reason": "kicked"}})
    error = joining.exception()
    assert isinstance(error, RoomClosedError)
    assert error.reason is ClosedReason.KICKED


async def test_a_room_the_app_was_given_before_its_join_failed_is_closed(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    rooms: list[Room] = []
    joining = await gateway.start(client.join("counter", "r1", handlers=rooms.append))
    await gateway.reply(gateway.sent("sys/join")[0], {"status": "error", "code": "room-not-found"})
    assert isinstance(joining.exception(), RoomError)
    assert rooms[0].is_closed


# A command answered with "not-joined"


async def test_a_command_goes_out_again_once_the_room_it_needs_is_back(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    first = await gateway.until_sent("cmd/add", 1)
    await gateway.reply(first, NOT_JOINED)
    # The join the command needs fails for a passing reason, twice.
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.reply(await gateway.until_sent("sys/join", 3), UNAVAILABLE)

    # The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
    last = await gateway.until_sent("sys/join", 4)
    assert len(gateway.sent("cmd/add")) == 1
    assert not adding.done()
    joins = [join.at for join in gateway.sent("sys/join")]
    assert 500 <= joins[2] - joins[1] <= 600
    assert 1000 <= joins[3] - joins[2] <= 1100

    # Back in the room: the command goes out again at once, and not when its retry comes round, under its own id.
    await gateway.deliver(snapshot())
    await gateway.reply(last, JOINED)
    _, second = gateway.sent("cmd/add")
    assert second.cmd == first.cmd
    await gateway.reply(second, ok(5))
    assert adding.result() == 5
    assert len(gateway.sent("sys/join")) == 4


async def test_a_command_starts_no_join_before_the_one_that_waits_for_its_next_try(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    await gateway.reply(await gateway.until_sent("cmd/add", 1), NOT_JOINED)
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)

    # A second command, made while the room waits to join again, waits for that join.
    subtracting = await gateway.start(room.request("subtract", {"amount": 1}))
    assert len(gateway.sent("sys/join")) == 2

    # Both commands go out once the room is back, each once.
    rejoin = await gateway.until_sent("sys/join", 3)
    await gateway.deliver(snapshot())
    await gateway.reply(rejoin, JOINED)
    _, add = gateway.sent("cmd/add")
    [subtract] = gateway.sent("cmd/subtract")
    await gateway.reply(add, ok(5))
    await gateway.reply(subtract, ok(4))
    assert (adding.result(), subtracting.result()) == (5, 4)
    assert len(gateway.sent("sys/join")) == 3


async def test_a_command_is_not_sent_again_by_its_retry_while_the_room_waits_to_join(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    first = await gateway.until_sent("cmd/add", 1)
    await gateway.reply(first, NOT_JOINED)

    # The join keeps failing for longer than the retry interval (3 s): 0.5 s, 1 s, 2 s, then 4 s.
    for attempt in range(2, 6):
        await gateway.reply(await gateway.until_sent("sys/join", attempt), UNAVAILABLE)
    last = await gateway.until_sent("sys/join", 6)
    assert last.at - first.at > 3000
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.deliver(snapshot())
    await gateway.reply(last, JOINED)
    _, second = gateway.sent("cmd/add")
    await gateway.reply(second, ok(5))
    assert adding.result() == 5


# Joining again


async def test_a_rejoin_that_the_room_cannot_read_ends_the_room_as_removed_and_is_not_tried_again(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    closed: list[ClosedInfo] = []
    room.on_closed(closed.append)
    await gateway.reconnected()
    refusal = {"status": "rejected", "code": "bad-payload", "reason": "The payload could not be read."}
    await gateway.reply(await gateway.until_sent("sys/join", 2), refusal)
    assert closed == [ClosedInfo(ClosedReason.REMOVED, "The payload could not be read.")]
    await gateway.wait(60_000)
    assert len(gateway.sent("sys/join")) == 2


async def test_a_rejoin_of_a_room_that_is_gone_ends_it_as_lost(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    await gateway.reply(await gateway.until_sent("sys/join", 2), {"status": "error", "code": "room-not-found"})
    await gateway.wait(30_000)
    assert room.closed_reason is ClosedReason.LOST
    assert len(gateway.sent("sys/join")) == 2


async def test_a_rejoin_is_tried_less_and_less_often_while_the_room_cannot_be_reached(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    for attempt in range(2, 10):
        await gateway.reply(await gateway.until_sent("sys/join", attempt), UNAVAILABLE)
    assert not room.is_closed
    joins = [join.at for join in gateway.sent("sys/join")[1:]]
    waits = [after - before for before, after in itertools.pairwise(joins)]
    assert waits == [500, 1000, 2000, 4000, 8000, 15000, 15000]


async def test_a_rejoin_without_an_answer_is_made_anew(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    unanswered = await gateway.until_sent("sys/join", 2)
    await gateway.wait(16_000)
    last = gateway.sent("sys/join")[-1]
    assert last.cmd != unanswered.cmd
    await gateway.reply(last, JOINED)
    room.send("add")


async def test_a_rejoin_starts_with_the_shortest_wait_again_once_one_has_worked(gateway: ScriptedGateway) -> None:
    _, _ = await gateway.joined()
    await gateway.reconnected()
    for count in range(2, 5):
        await gateway.reply(await gateway.until_sent("sys/join", count), UNAVAILABLE)
    await gateway.reply(await gateway.until_sent("sys/join", 5), JOINED)
    await gateway.reconnected()
    failed = await gateway.until_sent("sys/join", 6)
    await gateway.reply(failed, UNAVAILABLE)
    assert (await gateway.until_sent("sys/join", 7)).at - failed.at == 500


async def test_a_rejoin_sends_the_data_of_the_join_as_it_was_then(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    data = {"role": "white"}
    joining = await gateway.start(client.join("counter", "r1", data=data))
    data["role"] = "black"
    await gateway.deliver(snapshot())
    await gateway.reply(await gateway.until_sent("sys/join", 1), JOINED)
    assert joining.done()
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert rejoin.body == {"cmd": rejoin.cmd, "create": False, "data": {"role": "white"}}


# A command sent without waiting for its reply


async def test_C37_a_send_fails_in_the_moment_the_client_is_connected_again_and_works_once_the_room_is(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined()
    failed: list[Exception] = []

    def at_once(state: ClientState) -> None:
        if state is ClientState.CONNECTED:
            with pytest.raises(NotConnectedError) as raised:
                room.send("add")
            failed.append(raised.value)

    client.on_state_change(at_once)
    await gateway.reconnected()
    assert len(failed) == 1

    # The snapshot of the join comes before its reply: a handler that is given it can send.
    rejoin = await gateway.until_sent("sys/join", 2)
    room.on_snapshot(lambda view, _: room.send("add") if view["value"] == 1 else None)
    await gateway.deliver(snapshot(1, 1))
    [command] = gateway.sent("cmd/add")
    assert command.body["noreply"] is True
    await gateway.reply(rejoin, JOINED)
    room.send("add")
    assert len(gateway.sent("cmd/add")) == 2


async def test_C37_a_send_fails_while_the_room_could_not_be_joined_again_yet(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    await gateway.reconnected()
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)
    await gateway.wait(100)
    assert client.state is ClientState.CONNECTED
    with pytest.raises(NotConnectedError):
        room.send("add")
    await gateway.reply(await gateway.until_sent("sys/join", 3), JOINED)
    await gateway.deliver(snapshot())
    room.send("add")
    assert len(gateway.sent("cmd/add")) == 1


# A command that waits for its reply across a reconnect


async def test_C29_a_command_goes_out_again_once_its_room_is_joined_again(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    first = await gateway.until_sent("cmd/add", 1)
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.deliver(snapshot())
    await gateway.reply(rejoin, JOINED)
    _, second = gateway.sent("cmd/add")
    assert second.cmd == first.cmd
    await gateway.reply(second, ok(5))
    assert adding.result() == 5


async def test_C30_a_command_waits_for_a_room_that_could_not_be_joined_again_yet(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    first = await gateway.until_sent("cmd/add", 1)

    # The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
    await gateway.reconnected()
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)
    rejoin = await gateway.until_sent("sys/join", 3)
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.deliver(snapshot())
    await gateway.reply(rejoin, JOINED)
    _, second = gateway.sent("cmd/add")
    assert second.cmd == first.cmd
    await gateway.reply(second, ok(5))
    assert adding.result() == 5


async def test_C30_a_command_waits_too_when_it_is_made_while_its_room_could_not_be_joined_again_yet(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)

    # The room waits to join again. A command made now would only be answered with "not-joined".
    adding = await gateway.start(room.request("add", {"amount": 5}))
    impatient = await gateway.start(room.request("add", timeout=0.2))
    await gateway.wait(300)
    assert isinstance(impatient.exception(), OutcomeUnknownError)
    await gateway.reply(await gateway.until_sent("sys/join", 3), UNAVAILABLE)
    rejoin = await gateway.until_sent("sys/join", 4)
    assert gateway.sent("cmd/add") == []
    assert not adding.done()

    # It goes out once, as soon as the room is back. The one whose time was up does not.
    await gateway.deliver(snapshot())
    await gateway.reply(rejoin, JOINED)
    [command] = gateway.sent("cmd/add")
    await gateway.reply(command, ok(5))
    assert adding.result() == 5


async def test_a_command_fails_when_the_room_it_waits_for_turns_out_to_be_gone(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    await gateway.reply(await gateway.until_sent("sys/join", 2), UNAVAILABLE)
    adding = await gateway.start(room.request("add"))
    await gateway.reply(await gateway.until_sent("sys/join", 3), {"status": "error", "code": "room-not-found"})
    assert isinstance(adding.exception(), RoomClosedError)
    await gateway.wait(20_000)
    assert gateway.sent("cmd/add") == []


async def test_a_command_goes_out_at_once_from_a_handler_of_the_snapshot_that_shows_the_room_is_joined_again(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    results: list[Any] = []

    async def add(view: Any, _: object) -> None:
        if view["value"] == 1:
            results.append(await room.request("add"))

    room.on_snapshot(add)
    await gateway.deliver(snapshot(1, 1))
    [command] = gateway.sent("cmd/add")
    await gateway.reply(rejoin, JOINED)
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.reply(command, ok(5))
    assert results == [5]


async def test_C30_a_command_does_not_wait_for_the_other_rooms_of_the_client(gateway: ScriptedGateway) -> None:
    other = "counter/r2"
    client, room = await gateway.joined()
    joining = await gateway.start(client.join("counter", "r2"))
    await gateway.deliver(snapshot(room=other))
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    assert joining.result().key == other
    adding = await gateway.start(room.request("add"))
    await gateway.reconnected()
    await gateway.until_sent("sys/join", 4)

    # The other room does not answer. This one is back, and its command goes out, once.
    rejoins = {join.room: join for join in gateway.sent("sys/join")[2:]}
    await gateway.deliver(snapshot())
    await gateway.reply(rejoins[ROOM], JOINED)
    assert len(gateway.sent("cmd/add")) == 2
    await gateway.reply(rejoins[other], JOINED)
    assert len(gateway.sent("cmd/add")) == 2
    await gateway.reply(gateway.sent("cmd/add")[1], ok(5))
    assert adding.result() == 5


async def test_a_command_goes_out_again_when_the_server_could_not_reach_the_room(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    first = await gateway.until_sent("cmd/add", 1)
    await gateway.reply(first, UNAVAILABLE)
    second = await gateway.until_sent("cmd/add", 2)
    assert second.cmd == first.cmd
    assert 3000 <= second.at - first.at <= 3100
    await gateway.reply(second, ok(5))
    assert adding.result() == 5


async def test_C35_a_command_is_not_sent_again_when_its_time_ran_out_while_the_computer_slept(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 5}))
    await gateway.until_sent("cmd/add", 1)
    await gateway.wait(1000)
    await gateway.connection.end()
    # The timers stand still meanwhile. The one for the reconnect is the first to go on.
    gateway.sleep(660_000)
    await gateway.wait(500)
    await gateway.connection.accept()
    await gateway.deliver(snapshot())
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    assert isinstance(adding.exception(), OutcomeUnknownError)
    await gateway.wait(20_000)
    assert len(gateway.sent("cmd/add")) == 1


async def test_each_command_without_a_reply_is_sent_again_every_3_seconds(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    started = gateway.now()
    first = await gateway.start(room.request("one"))
    await gateway.wait(1000)
    second = await gateway.start(room.request("two"))
    await gateway.wait(20_000)
    for path, start in [("cmd/one", 0), ("cmd/two", 1000)]:
        times = [sent.at - started - start for sent in gateway.sent(path)]
        assert [round(time, -3) for time in times] == [0, 3000, 6000, 9000, 12_000]
        assert len({sent.cmd for sent in gateway.sent(path)}) == 1
    assert isinstance(first.exception(), OutcomeUnknownError)
    assert isinstance(second.exception(), OutcomeUnknownError)


async def test_a_command_reports_an_unknown_outcome_at_its_own_deadline_with_or_without_a_connection(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    short = await gateway.start(room.request("add", timeout=1))
    long = await gateway.start(room.request("add"))
    [first, _] = gateway.sent("cmd/add")
    await gateway.wait(500)
    await gateway.connection.end()
    await gateway.wait(600)
    assert isinstance(error := short.exception(), OutcomeUnknownError)
    assert error.command_id == first.cmd
    assert not long.done()
    await gateway.wait(14_000)
    assert isinstance(long.exception(), OutcomeUnknownError)


async def test_a_caller_who_is_cancelled_waits_no_longer_and_the_command_is_not_sent_again(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add"))
    adding.cancel()
    await gateway.settle()
    assert adding.cancelled()
    await gateway.wait(20_000)
    assert len(gateway.sent("cmd/add")) == 1


# What the app sends


async def test_a_command_whose_name_the_server_would_not_take_is_not_sent(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    published = len(gateway.published)
    for name in ["", "a/b", "ü", "a" * 129]:
        with pytest.raises(ValueError, match="must be 1 to 128 characters"):
            await room.request(name)
        with pytest.raises(ValueError, match="must be 1 to 128 characters"):
            room.send(name)
    assert len(gateway.published) == published


async def test_a_command_with_data_that_json_has_no_form_for_fails_and_sends_nothing(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    before = len(gateway.published)
    with pytest.raises(TypeError):
        await room.request("add", {"when": object()})
    with pytest.raises(ValueError, match="surrogates"):
        await room.request("say", {"text": "\ud83c"})
    with pytest.raises(ValueError, match="JSON"):
        room.send("add", math.nan)
    with pytest.raises(UnicodeEncodeError):
        room.send("say", "half of a pair: \ud83c")
    with pytest.raises(TypeError):
        await client.join("counter", "r2", options=object())
    assert len(gateway.published) == before


async def test_a_command_is_not_sent_when_1000_requests_are_waiting_already(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    waiting = [await gateway.start(room.request("add")) for _ in range(1000)]
    with pytest.raises(NotSentError):
        await room.request("add")
    await gateway.reply(gateway.sent("cmd/add")[0], ok())
    assert waiting[0].result() is None
    await gateway.start(room.request("last"))
    assert len(gateway.sent("cmd/last")) == 1


async def test_a_command_is_not_sent_when_1000_messages_wait_for_the_network_already(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    waiting = await gateway.start(room.request("add"))
    await gateway.connection.end()
    await gateway.wait(500)
    gateway.unsent = 1000
    await gateway.connection.accept()

    # The client's own messages have places of their own: the room is joined again.
    await gateway.deliver(snapshot())
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    with pytest.raises(NotSentError):
        room.send("add")
    with pytest.raises(NotSentError):
        await room.request("add")

    # One that may have arrived already keeps waiting, and goes out when there is room again.
    assert not waiting.done()
    gateway.unsent = 0
    assert (await gateway.until_sent("cmd/add", 2)).cmd == gateway.sent("cmd/add")[0].cmd


# What arrives


async def test_a_message_that_cannot_be_read_is_dropped_and_the_next_one_is_not(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    seen = watch(room)
    event = {"t": "changed", "room": ROOM, "ri": "i1", "se": "e1", "seq": 1}
    unusable: list[Any] = [
        None,
        [],
        {"t": "changed"},
        {"t": "changed", "room": ROOM},
        {"t": 1, "room": ROOM},
        {"t": "$snapshot", "room": ROOM, "ri": "i1", "se": "e1", "at": 3},
        event | {"seq": True},
        event | {"seq": 1.0},
        event | {"t": "$presence", "d": None},
        event | {"room": "counter/other"},
    ]
    for payload in [b"", b"{", b"\xff\xfe", b"[" * 100_000, *(json.dumps(each).encode() for each in unusable)]:
        gateway.connection.request.on_message(payload)
    await gateway.settle()

    # The presence event names no player: it is not shown, and the stream goes on behind it.
    await gateway.deliver(changed(2, 2))
    assert seen == ["S0", "E2#2"]


async def test_C43_no_more_members_are_kept_than_a_snapshot_could_list(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(max_incoming_message_bytes=4_096)
    told: list[str] = []
    room.on_presence(lambda member: told.append(member.player[:3]))

    async def present(seq: int, number: int, status: str = "online") -> None:
        data = {"player": f"p{number:02}" + "x" * 97, "status": status, "role": "abcdefgh"}
        await gateway.deliver(changed(seq, 0) | {"t": "$presence", "d": data})

    # Each takes 128 bytes at least, so 32 of them fill a message.
    for number in range(40):
        await present(number + 1, number)
    assert [member.player[:3] for member in room.members] == [f"p{number:02}" for number in range(32)]
    assert told == [f"p{number:02}" for number in range(40)]

    # One that is there changes, one leaves, and another one takes the place.
    await present(41, 5, "reconnecting")
    await present(42, 0, "left")
    await present(43, 50)
    await present(44, 51)
    names = [member.player[:3] for member in room.members]
    assert len(names) == 32
    assert names[-2:] == ["p05", "p50"]

    # A snapshot counts anew.
    await gateway.deliver(snapshot(50) | {"members": [{"player": "bob", "status": "online"}]})
    await present(51, 1)
    assert [member.player[:3] for member in room.members] == ["bob", "p01"]


async def test_events_that_wait_for_a_missing_one_are_limited_by_their_size_too(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined(max_incoming_message_bytes=4_096)
    seen = watch(room)
    await gateway.settle()
    # 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
    for seq in range(2, 19):
        await gateway.deliver(sized(changed(seq, seq), 4_000))
    await gateway.deliver(changed(1, 1))
    assert seen == ["S0", "E1#1"]
    [sync] = [await gateway.until_sent("sys/sync", 1)]
    await gateway.deliver(snapshot(2, 2))
    await gateway.reply(sync, RESYNCED)
    assert seen == ["S0", "E1#1", "S2", *(f"E{seq}#{seq}" for seq in range(3, 19))]


async def test_members_follow_presence_and_its_handlers_are_told(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    seen: list[Member] = []
    room.on_presence(seen.append)
    members = []
    for seq, status in enumerate(["online", "reconnecting", "online", "left"], 1):
        data = {"player": "bob", "status": status, "role": "black"}
        await gateway.deliver(changed(seq, 0) | {"t": "$presence", "d": data})
        members.append([member.status for member in room.members])
    assert [str(member.status) for member in seen] == ["online", "reconnecting", "online", "left"]
    assert members == [["online"], ["reconnecting"], ["online"], []]
    assert seen[0] == Member("bob", "black")
    assert room.you == Member("alice")

    # The player's own part follows too.
    await gateway.deliver(changed(5, 0) | {"t": "$presence", "d": {"player": "alice", "role": "owner"}})
    assert room.you == Member("alice", "owner")

    # A snapshot has them as they are.
    everyone = [{"player": "alice", "status": "online"}, {"player": "eve", "status": "reconnecting", "role": "white"}]
    await gateway.deliver(snapshot(6) | {"members": everyone, "you": {"player": "alice", "status": "online"}})
    assert room.members == (Member("alice"), Member("eve", "white", PresenceStatus.RECONNECTING))
    assert room.you == Member("alice")


# Handlers


async def test_a_handler_that_raises_stops_neither_the_others_nor_the_client(gateway: ScriptedGateway) -> None:
    errors: list[Exception] = []
    _, room = await gateway.joined(on_handler_error=errors.append)

    def broken(*_: object) -> None:
        raise LookupError("app bug")

    async def broken_later(*_: object) -> None:
        await asyncio.sleep(0)
        raise LookupError("app bug")

    async def cancelled(*_: object) -> None:
        raise asyncio.CancelledError

    for handler in (broken, broken_later, cancelled):
        room.on("changed", handler)
    seen = watch(room)
    await gateway.deliver(changed(1, 1), changed(2, 2))
    assert seen == ["S0", "E1#1", "E2#2"]
    assert [type(error) for error in errors] == [LookupError, LookupError, RuntimeError] * 2
    assert isinstance(errors[2].__cause__, asyncio.CancelledError)


async def test_a_function_for_errors_that_raises_itself_does_not_stop_the_client(
    gateway: ScriptedGateway, caplog: pytest.LogCaptureFixture
) -> None:
    def broken(*_: object) -> None:
        raise LookupError("app bug")

    _, room = await gateway.joined(on_handler_error=broken)
    room.on("changed", broken)
    seen = watch(room)
    await gateway.deliver(changed(1, 1), changed(2, 2))
    assert seen == ["S0", "E1#1", "E2#2"]
    assert [record.name for record in caplog.records] == ["grainwire"] * 2


async def test_the_error_of_a_handler_goes_to_the_log_unless_the_app_says_otherwise(
    gateway: ScriptedGateway, caplog: pytest.LogCaptureFixture
) -> None:
    _, room = await gateway.joined()
    room.on("changed", lambda data, _: data["nothing"])
    await gateway.deliver(changed(1, 1))
    [record] = caplog.records
    assert (record.name, record.levelname) == ("grainwire", "ERROR")
    assert record.exc_info
    assert record.exc_info[0] is KeyError


async def test_a_handler_is_not_called_any_more_once_it_is_removed_even_for_what_waits(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined()
    calls: list[object] = []

    def once(*arguments: object) -> None:
        calls.append(arguments[0])
        for remove in removes:
            remove()

    removes = [
        room.on("changed", once),
        room.on_any(once),
        room.on_presence(once),
        room.on_closed(once),
        client.on_state_change(once),
    ]
    presence = changed(3, 0) | {"t": "$presence", "d": {"player": "bob"}}
    for message in (changed(1, 1), changed(2, 2), presence):
        gateway.connection.request.on_message(json.dumps(message).encode())
    await gateway.settle()
    client.close()
    await gateway.settle()
    assert calls == [{"value": 1}]


async def test_handlers_are_called_one_at_a_time_and_in_order(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    seen: list[str] = []

    async def slow(data: Any, _: object) -> None:
        seen.append(f"start {data['value']}")
        await asyncio.sleep(0.01)
        seen.append(f"end {data['value']}")

    room.on("changed", slow)
    room.on_any(lambda name, data, meta: seen.append(f"{name} {data['value']} {meta.seq}"))
    await gateway.deliver(changed(1, 1), changed(2, 2))
    await gateway.wait(100)
    assert seen == ["start 1", "end 1", "changed 1 1", "start 2", "end 2", "changed 2 2"]


async def test_what_the_app_is_given_cannot_be_changed_by_accident(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    assert room.you is not None
    with pytest.raises(dataclasses.FrozenInstanceError):
        room.you.role = "owner"  # type: ignore[misc]
    assert isinstance(room.members, tuple)
    assert repr(room) == "<Room counter/r1>"
