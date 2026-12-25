"""The same example messages the server's tests are checked against (docs/protocol-golden)."""

import json

from live_server import REPOSITORY
from scripted_gateway import JOINED, Json, Published, ScriptedGateway, ok, snapshot

from grainwire import ClosedInfo, ClosedReason, Member, PresenceStatus, RejectedError, RoomError
from grainwire._ordering import ApplySnapshot, GiveEvent, OrderingEngine, OrderingOptions, StreamPosition
from grainwire._protocol import EventMessage, KeptEvent, ReplyMessage, SnapshotMessage, member_of, read_message

FILES = REPOSITORY / "docs" / "protocol-golden"


def golden(name: str) -> object:
    read = read_message((FILES / f"{name}.json").read_bytes())
    assert read is not None
    return read[1]


def event(name: str) -> EventMessage:
    message = golden(name)
    assert isinstance(message, EventMessage)
    return message


def snapshot_message(name: str) -> SnapshotMessage:
    message = golden(name)
    assert isinstance(message, SnapshotMessage)
    return message


def reply(name: str) -> ReplyMessage:
    message = golden(name)
    assert isinstance(message, ReplyMessage)
    return message


def written(name: str) -> object:
    return json.loads((FILES / f"{name}.json").read_bytes())


def shown(published: Published) -> Json:
    """The body the client wrote, with the command id of the example in place of its random one."""
    return published.body | {"cmd": "0b6e"}


def test_C34_every_message_a_server_sends_is_read() -> None:
    names = [file.stem for file in FILES.glob("*.json") if not file.stem.startswith("client-")]
    assert len(names) >= 13
    for name in names:
        golden(name)


def test_C34_the_messages_of_a_stream_flow_through_the_ordering_engine() -> None:
    engine = OrderingEngine(OrderingOptions(), 0)
    first = snapshot_message("snapshot")
    [action] = engine.receive_snapshot(first, 0)
    assert isinstance(action, ApplySnapshot)
    assert first.you == Member("alice", "white")
    assert len(first.members) == 2
    for name in ["event", "event-no-data", "presence"]:
        [given] = engine.receive_event(event(name), 1)
        assert isinstance(given, GiveEvent)
    assert engine.current == StreamPosition("c1a0", "7f30", 44)
    assert member_of(event("presence").data) == Member("bob", "black", PresenceStatus.RECONNECTING)


def test_C34_the_replies_carry_the_fields_the_client_relies_on() -> None:
    assert (reply("reply-ok").cmd, reply("reply-ok").data, reply("reply-ok").error) == (
        "0b6e",
        {"accepted": True},
        None,
    )
    rejected = reply("reply-rejected").error
    assert isinstance(rejected, RejectedError)
    assert (rejected.code, rejected.reason) == ("rejected", "illegal move")
    error = reply("reply-error").error
    assert isinstance(error, RoomError)
    assert error.code == "room-not-found"
    resynced = reply("reply-resynced")
    assert (resynced.status, resynced.code) == ("ok", "resynced")
    assert (resynced.ri, resynced.se, resynced.at) == ("c1a0", "7f30", 41)
    assert golden("closed") == ClosedInfo(ClosedReason.KICKED, "bye")


def test_C34_a_kept_events_position_a_snapshots_catch_up_and_a_page_of_history_are_read() -> None:
    engine = OrderingEngine(OrderingOptions(), 0)
    message = snapshot_message("snapshot-missed")
    [action] = engine.receive_snapshot(message, 0)
    assert isinstance(action, ApplySnapshot)
    assert action.history_gap
    assert action.replayed == (KeptEvent("said", 1005, {"text": "a"}), KeptEvent("cleared", 1009))
    assert (message.at, message.h, message.after) == (0, 1010, 1004)
    assert engine.current == StreamPosition("c1a0", "9b21", 0, 1010)

    kept = event("event-kept")
    assert (kept.name, kept.seq, kept.h, kept.data) == ("said", 42, 1007, {"text": "hi"})
    page = reply("reply-history")
    assert (page.status, page.ri, page.next) == ("ok", "c1a0", 998)
    assert [(kept.name, kept.h) for kept in page.events] == [("said", 998), ("cleared", 1001)]


def test_C34_the_user_channel_is_named_the_same_whoever_the_user_is() -> None:
    read = read_message((FILES / "event-user.json").read_bytes())
    assert read is not None
    assert read[0] == "$user/me"
    assert (event("event-user").name, event("event-user").seq, event("event-user").h) == ("invite", 3, 12)


async def test_C34_the_client_writes_its_requests_as_the_examples_show(gateway: ScriptedGateway) -> None:
    def state(se: str, at: int) -> Json:
        return snapshot(at, se=se, room="chess/r1") | {"ri": "c1a0"}

    client = await gateway.connected()
    joining = await gateway.start(
        client.join("chess", "r1", create=True, options={"minutes": 10}, data={"role": "player"})
    )
    [join] = gateway.sent("sys/join")
    assert shown(join) == written("client-join")
    await gateway.deliver(state("7f30", 42))
    await gateway.reply(join, {"status": "ok", "code": "created"})
    room = joining.result()

    moving = await gateway.start(room.request("move", {"from": "e2", "to": "e4"}))
    [move] = gateway.sent("cmd/move")
    assert shown(move) == written("client-command")
    await gateway.reply(move, ok())
    assert moving.result() is None
    await gateway.start(room.sync())
    assert shown(gateway.sent("sys/sync")[0]) == written("client-sync")
    await gateway.start(room.history(before=1005, limit=50))
    assert shown(gateway.sent("sys/history")[0]) == written("client-history")

    # It has seen the event at 1004 when it joins again.
    await gateway.deliver({"t": "said", "room": "chess/r1", "ri": "c1a0", "se": "7f30", "seq": 43, "h": 1004})
    await gateway.reconnected()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert shown(rejoin) == written("client-rejoin")
    await gateway.reply(rejoin, JOINED)


async def test_text_is_sent_as_it_is(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    room.send("say", {"text": 'Zürich 🎲 \x00 "quoted"', "big": 2**60, "none": None})
    [said] = gateway.sent("cmd/say")
    assert said.body["d"] == {"text": 'Zürich 🎲 \x00 "quoted"', "big": 2**60, "none": None}
