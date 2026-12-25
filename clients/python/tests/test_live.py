"""The real client against a real GrainWire server (tests/GrainWire.TestHost), which also loses messages and cuts
connections on purpose."""

import asyncio
import re
import time
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from typing import Any

import pytest
from live_server import LiveServer
from waiting import until

from grainwire import (
    ClientState,
    ClosedInfo,
    ClosedReason,
    ConnectError,
    EventMeta,
    GrainWireClient,
    Member,
    NotConnectedError,
    OutcomeUnknownError,
    PresenceStatus,
    RejectedError,
    Room,
    RoomClosedError,
    RoomError,
    SnapshotInfo,
    UserChannel,
)
from grainwire._settings import new_id

ONE = {"amount": 1}


class Seen:
    """What a room of the test server shows the app."""

    def __init__(self, room: Room) -> None:
        self.values: list[int] = []
        self.seqs: list[int] = []
        self.snapshots: list[int] = []
        self.said: list[str] = []
        self.positions: list[int | None] = []
        self.presence: list[Member] = []
        room.on_snapshot(self._on_snapshot)
        room.on("changed", self._on_changed)
        room.on("said", self._on_said)
        room.on_presence(self.presence.append)

    def _on_snapshot(self, view: Any, _: SnapshotInfo) -> None:
        self.snapshots.append(view["value"])
        self.values.append(view["value"])

    def _on_changed(self, data: Any, meta: EventMeta) -> None:
        self.values.append(data["value"])
        self.seqs.append(meta.seq)

    def _on_said(self, data: Any, meta: EventMeta) -> None:
        self.said.append(f"{data['text']} (replayed)" if meta.replayed else data["text"])
        self.positions.append(meta.history_position)

    def count(self, player: str, status: PresenceStatus) -> int:
        return sum(member.player == player and member.status is status for member in self.presence)


class App:
    """The clients of one test, which are closed at its end."""

    def __init__(self, server: LiveServer) -> None:
        self.server = server
        self.clients: list[GrainWireClient] = []

    async def open(self, player: str, **options: Any) -> GrainWireClient:
        options = {"reconnect_delay": 0.1, "max_reconnect_delay": 0.5} | options
        client = await GrainWireClient.connect(self.server.url, username=player, **options)
        self.clients.append(client)
        return client

    async def open_away_for_long(self, player: str) -> GrainWireClient:
        """A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is
        half a second of grace after the room hears of the lost connection, which it does at once or, when that call is
        lost, when the gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the
        delay."""
        return await self.open(player, reconnect_delay=3, max_reconnect_delay=4)

    async def drop(self, client: GrainWireClient, type: str, count: int) -> None:
        await self.server.drop(client.client_id, type, count)

    async def disconnect(self, client: GrainWireClient) -> None:
        await self.server.disconnect(client.client_id)


@asynccontextmanager
async def running(server: LiveServer) -> AsyncIterator[App]:
    app = App(server)
    try:
        yield app
    finally:
        for client in app.clients:
            client.close()


# Some of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both at
# QoS 2, which the gateway honours in both directions.
both_qos = pytest.mark.parametrize(
    "qos", [{}, {"command_qos": 2, "inbox_qos": 2}], ids=["the default QoS", "QoS 2 both ways"]
)


@both_qos
async def test_C01_joins_sends_commands_and_receives_events_in_order(server: LiveServer, qos: dict[str, int]) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice", **qos)
        bob = await app.open("bob", **qos)
        assert alice.player_id == "alice"

        alice_room = await alice.join("counter", id, create=True, options={"start": 10})
        assert (alice_room.view["value"], alice_room.view["viewer"]) == (10, "alice")
        assert alice_room.you == Member("alice", "owner")
        bob_room = await bob.join("counter", id, data={"role": "spectator"})
        assert bob_room.you == Member("bob", "spectator")
        assert {member.player for member in bob_room.members} == {"alice", "bob"}
        await until(lambda: len(alice_room.members) == 2, "alice sees bob join")

        seen = Seen(bob_room)
        for i in range(1, 21):
            assert await alice_room.request("add", ONE) == 10 + i
        await until(lambda: len(seen.seqs) == 20, "bob receives 20 events")
        assert seen.seqs == list(range(1, 21))
        assert seen.values == list(range(10, 31))

        # Joining again returns the same room object.
        assert await bob.join("counter", id) is bob_room


@both_qos
async def test_C05_reconnects_by_itself_gets_the_state_back_and_goes_on_without_duplicates(
    server: LiveServer, qos: dict[str, int]
) -> None:
    async with running(server) as app:
        id = new_id()
        alice, bob = await app.open("alice", **qos), await app.open("bob", **qos)
        alice_room = await alice.join("counter", id, create=True)
        bob_sees = Seen(await bob.join("counter", id))
        alice_sees = Seen(alice_room)
        states: list[ClientState] = []
        bob.on_state_change(states.append)

        await alice_room.request("add", ONE)
        await app.disconnect(bob)
        await until(lambda: ClientState.RECONNECTING in states, "bob notices the drop")
        await alice_room.request("add", ONE)  # bob misses this one, or gets it right after he is back
        await until(lambda: states[-1] is ClientState.CONNECTED, "bob reconnects")
        await until(lambda: len(bob_sees.snapshots) >= 2, "bob gets a new snapshot")
        await until(lambda: bob_sees.values[-1] == 2, "bob has the missed change")
        await until(lambda: alice_sees.count("bob", PresenceStatus.ONLINE), "alice sees bob back")
        await alice_room.request("add", ONE)
        await until(lambda: bob_sees.values[-1] == 3, "bob receives the next event")

        # What the app saw never went backwards and never repeated an event.
        assert bob_sees.values == sorted(bob_sees.values)
        assert len(set(bob_sees.seqs)) == len(bob_sees.seqs)
        assert alice_sees.count("bob", PresenceStatus.LEFT) == 0


@both_qos
async def test_C08_sends_a_request_again_whose_reply_was_lost_and_the_command_still_runs_once(
    server: LiveServer, qos: dict[str, int]
) -> None:
    async with running(server) as app:
        alice = await app.open("alice", retry_interval=0.3, **qos)
        room = await alice.join("pcounter", new_id(), create=True)
        await app.drop(alice, "$reply", 1)
        assert await room.request("add", {"amount": 5}) == 5
        assert await room.request("add", {"amount": 0}) == 5


async def test_C02_completes_a_join_only_once_the_room_has_its_first_snapshot_even_when_that_is_lost(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        await app.drop(alice, "$snapshot", 1)

        # Two callers at once share the join and get the same, ready room.
        room, other = await asyncio.gather(
            *(alice.join("counter", id, create=True, options={"start": 4}) for _ in range(2))
        )
        assert room is other
        assert room.view["value"] == 4
        assert room.you == Member("alice", "owner")
        assert await room.request("add", ONE) == 5


async def test_C03_reports_refusals_and_failures_as_different_errors(server: LiveServer) -> None:
    async with running(server) as app:
        alice = await app.open("alice")
        with pytest.raises(RoomError) as failed:
            await alice.join("counter", new_id())
        assert failed.value.code == "room-not-found"
        with pytest.raises(RoomError):
            await alice.join("no-such-type", new_id(), create=True)
        with pytest.raises(RejectedError) as rejected:
            await alice.join("counter", new_id(), create=True, options={"deny": True})
        assert rejected.value.code == "create-denied"

        room = await alice.join("counter", new_id(), create=True)
        with pytest.raises(RejectedError) as rejected:
            await room.request("add-then-reject", {"amount": 5})
        assert (rejected.value.code, rejected.value.reason) == ("custom-code", "nope")
        with pytest.raises(RoomError) as failed:
            await room.request("add-then-throw", {"amount": 5})
        assert failed.value.code == "handler-error"
        with pytest.raises((RoomError, RejectedError)):
            await room.request("no-such-command")
        assert await room.request("add", ONE) == 1  # none of the above changed anything

        with pytest.raises(ConnectError) as refused:
            await app.open("x", client_id="short")
        assert refused.value.reason_code == 0x85


async def test_C04_follows_presence(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("short-grace", id, create=True)
        seen = Seen(alice_room)
        await bob.join("short-grace", id)
        await until(lambda: seen.count("bob", PresenceStatus.ONLINE), "bob online")

        bob.close()
        await until(lambda: seen.count("bob", PresenceStatus.RECONNECTING), "bob reconnecting")
        assert [m.status for m in alice_room.members if m.player == "bob"] == [PresenceStatus.RECONNECTING]
        await until(lambda: seen.count("bob", PresenceStatus.LEFT), "bob left")
        assert [member.player for member in alice_room.members] == ["alice"]


async def test_C06_converges_when_the_last_event_is_lost_and_the_room_goes_quiet(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob", sync_interval=0.8)
        alice_room = await alice.join("counter", id, create=True)
        seen = Seen(await bob.join("counter", id))
        await app.drop(bob, "changed", 1)
        await alice_room.request("add", {"amount": 7})
        await until(lambda: 7 in seen.snapshots, "bob catches up through a sync", 6)
        assert seen.seqs == []  # the event itself was never delivered; its effect arrived with the snapshot
        await alice_room.request("add", ONE)
        await until(lambda: seen.values[-1] == 8, "events continue after the snapshot")


async def test_C07_repairs_a_gap_in_the_middle_of_the_stream(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("counter", id, create=True)
        seen = Seen(await bob.join("counter", id))
        await alice_room.request("add", ONE)
        await app.drop(bob, "changed", 1)
        await alice_room.request("add", ONE)  # lost
        await alice_room.request("add", ONE)  # arrives, but cannot be placed yet
        await until(lambda: seen.values[-1:] == [3], "bob ends on the right value")
        assert seen.values == sorted(seen.values)
        assert len(seen.snapshots) >= 2  # the first one, and the one that closed the gap
        await alice_room.request("add", ONE)
        await until(lambda: seen.values[-1] == 4, "and keeps following")


async def test_C09_reports_an_unknown_outcome_not_a_rejection_when_no_reply_ever_arrives(server: LiveServer) -> None:
    async with running(server) as app:
        alice = await app.open("alice", retry_interval=0.2, request_timeout=1)
        room = await alice.join("counter", new_id(), create=True)
        await app.drop(alice, "$reply", 1000)
        with pytest.raises(OutcomeUnknownError):
            await room.request("add", {"amount": 5})
        await app.drop(alice, "$reply", 0)
        assert await room.request("add", {"amount": 0}) == 5  # it was applied, exactly once


async def test_C10_finishes_a_request_that_was_in_flight_when_the_connection_dropped(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice, bob = await app.open("alice"), await app.open("bob")
        room = await alice.join("counter", id, create=True)
        bob_sees = Seen(await bob.join("counter", id))

        # The command is applied, but its reply is lost and then the connection goes too.
        await app.drop(alice, "$reply", 1)
        in_flight = asyncio.create_task(room.request("add-async", {"amount": 3}))
        await until(lambda: bob_sees.values[-1:] == [3], "the command to be applied")
        await app.disconnect(alice)

        # After the reconnect it is sent again under the same command id, and the room answers from its memory.
        assert await in_flight == 3
        assert await room.request("add", {"amount": 0}) == 3


async def test_C11_fails_fast_instead_of_queueing_while_there_is_no_connection(server: LiveServer) -> None:
    async with running(server) as app:
        alice = await app.open("alice", reconnect_delay=2, max_reconnect_delay=2)
        room = await alice.join("counter", new_id(), create=True)
        await app.disconnect(alice)
        await until(lambda: alice.state is ClientState.RECONNECTING, "alice notices the drop")
        with pytest.raises(NotConnectedError):
            await room.request("add", ONE)
        with pytest.raises(NotConnectedError):
            room.send("add", ONE)
        await until(lambda: alice.state is ClientState.CONNECTED, "alice reconnects", 8)
        assert await room.request("add", ONE) == 1


async def test_C12_keeps_a_player_with_two_clients_online_while_both_reconnect(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        watcher = await app.open("watcher")
        watcher_room = await watcher.join("seconds-grace", id, create=True)
        watcher_sees = Seen(watcher_room)
        clients = [await app.open("alice") for _ in range(2)]
        sees = [Seen(await client.join("seconds-grace", id)) for client in clients]
        await asyncio.gather(*map(app.disconnect, clients))
        await until(lambda: all(client.state is ClientState.CONNECTED for client in clients), "both reconnect")
        await asyncio.sleep(3.5)  # longer than this room type's grace period

        await watcher_room.request("add", {"amount": 4})
        await until(lambda: all(seen.values[-1] == 4 for seen in sees), "both receive the event")
        assert sees[0].seqs[-1] == sees[1].seqs[-1]
        assert watcher_sees.count("alice", PresenceStatus.LEFT) == 0
        assert [m.status for m in watcher_room.members if m.player == "alice"] == [PresenceStatus.ONLINE]


async def test_C13_reconnects_with_a_new_token_when_the_server_closes_for_an_expired_one(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        tokens = 0

        def token() -> str:
            nonlocal tokens
            tokens += 1
            return f"expires-in-ms:{1500 if tokens <= 2 else 60_000}"

        bob = await app.open("bob")
        # Longer than a connection lasts here, so that lasting does not start the back-off again.
        alice = await app.open("alice", max_reconnect_delay=10, token=token)
        alice_room = await alice.join("counter", id, create=True)
        bob_room = await bob.join("counter", id)
        alice_sees, bob_sees = Seen(alice_room), Seen(bob_room)
        states: list[tuple[ClientState, float]] = []
        alice.on_state_change(lambda state: states.append((state, time.monotonic())))

        await until(lambda: tokens == 3 and alice.state is ClientState.CONNECTED, "alice's token expires twice")
        await until(lambda: len(states) == 4, "alice is told")
        assert [state for state, _ in states] == [ClientState.RECONNECTING, ClientState.CONNECTED] * 2
        # The first delay each time, 0.1 s with its spread, and not twice as much the second time.
        assert all(states[i + 1][1] - states[i][1] < 1 for i in (0, 2))
        await until(lambda: len(alice_sees.snapshots) >= 2, "alice joins her room again")
        assert await alice_room.request("add", ONE) == 1
        await until(lambda: bob_sees.values[-1] == 1, "bob receives alice's change")
        assert alice_room.you == Member("alice", "owner")
        assert bob_sees.count("alice", PresenceStatus.LEFT) == 0


async def test_C14_closes_a_room_whose_rejoin_cannot_be_read_and_does_not_try_again(server: LiveServer) -> None:
    async with running(server) as app:
        alice = await app.open("alice")
        room = await alice.join("strict-return", new_id(), create=True, data="nonsense")
        closed: list[ClosedInfo] = []
        room.on_closed(closed.append)
        await app.disconnect(alice)
        await until(lambda: closed, "the room closes because its rejoin cannot be read")
        assert closed[0].reason is ClosedReason.REMOVED
        assert re.match("The payload could not be read", closed[0].message or "")
        await until(lambda: alice.state is ClientState.CONNECTED, "alice is connected again")
        await asyncio.sleep(0.3)  # a rejoin tried again would come within a few reconnect delays
        assert len(closed) == 1
        assert alice.state is ClientState.CONNECTED


async def test_C15_tells_the_app_when_it_is_kicked_when_the_room_closes_and_when_the_room_is_lost(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("counter", id, create=True)
        bob_room = await bob.join("counter", id)
        closed: list[tuple[str, ClosedInfo]] = []
        alice_room.on_closed(lambda info: closed.append(("alice", info)))
        bob_room.on_closed(lambda info: closed.append(("bob", info)))
        await alice_room.request("kick", {"player": "bob"})
        await until(lambda: len(closed) == 1, "bob is told")
        with pytest.raises(RoomClosedError):
            await bob_room.request("add", ONE)
        await alice_room.request("close")
        await until(lambda: len(closed) == 2, "alice is told")
        assert closed == [
            ("bob", ClosedInfo(ClosedReason.KICKED, "bye")),
            ("alice", ClosedInfo(ClosedReason.CLOSED, "done")),
        ]

        # An in-memory room whose server-side state disappears.
        lost = await alice.join("counter", new_id(), create=True)
        await lost.request("deactivate")
        await until(lambda: lost.is_closed, "alice learns the room is lost")
        assert lost.closed_reason is ClosedReason.LOST


async def test_C16_follows_a_room_with_storage_that_restarted_without_the_app_doing_anything(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        alice = await app.open("alice")
        room = await alice.join("pcounter", new_id(), create=True)
        seen = Seen(room)
        await room.request("add", {"amount": 9})
        await room.request("deactivate")
        await until(lambda: 9 in seen.snapshots, "a snapshot from the restarted room")
        assert await room.request("add", ONE) == 10
        await until(lambda: seen.values[-1] == 10, "events flow in the new epoch")
        assert not room.is_closed


async def test_C17_stops_following_a_room_after_leaving_it(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("counter", id, create=True)
        bob_room = await bob.join("counter", id)
        seen = Seen(bob_room)
        await bob_room.leave()
        await alice_room.request("add", ONE)
        await asyncio.sleep(0.3)
        assert seen.seqs == []
        assert bob_room.closed_reason is ClosedReason.LEFT
        with pytest.raises(RoomClosedError):
            await bob_room.request("add", ONE)


async def test_C18_gets_every_kept_event_once_and_in_order_across_a_reconnect_and_pages_back_to_older_ones(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("counter", id, create=True)

        async def say(text: str) -> None:
            await alice_room.request("say", {"text": text})

        await say("before bob")
        bob_room = await bob.join("counter", id)
        seen = Seen(bob_room)
        await say("one")
        await until(lambda: len(seen.said) == 1, "bob receives the first kept event")
        await app.disconnect(bob)
        await until(lambda: bob.state is ClientState.RECONNECTING, "bob notices the drop")
        await say("two")  # bob misses these, or gets them right after joining again
        await alice_room.request("typing")
        await say("three")
        await until(lambda: len(seen.said) == 3, "bob has the kept events he missed")
        await say("four")
        await until(lambda: len(seen.said) == 4, "bob has every kept event")

        # Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
        assert [text.split(" (")[0] for text in seen.said] == ["one", "two", "three", "four"]
        assert seen.positions == [2, 3, 4, 5]

        # What was kept before bob joined is one page back. It was sent to every member, so he can read it.
        page = await bob_room.history()
        assert [(kept.name, kept.position, kept.data["text"]) for kept in page.events] == [("said", 1, "before bob")]
        assert not page.more
        assert (await bob_room.history()).events == ()

        # A named position reads from there, however often.
        named = await bob_room.history(limit=2, before=5)
        assert [kept.position for kept in named.events] == [3, 4]
        assert named.more


async def test_C19_replays_kept_events_that_were_lost_on_the_way_before_the_snapshot_that_repairs_the_gap(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob")
        alice_room = await alice.join("counter", id, create=True)
        bob_room = await bob.join("counter", id)
        seen: list[str] = []

        def on_said(data: Any, meta: EventMeta) -> None:
            seen.append(f"{data['text']} (replayed)" if meta.replayed else data["text"])

        bob_room.on_snapshot(lambda _, info: seen.append("snapshot with a gap" if info.history_gap else "snapshot"))
        bob_room.on("said", on_said)

        # The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the
        # room's answer to bob's place brings the two that were lost, and the third again, which is not given twice.
        await app.drop(bob, "said", 2)
        for text in ["one", "two", "three"]:
            await alice_room.request("say", {"text": text})
        await until(lambda: len(seen) == 5, "bob has the kept events that were lost")
        await alice_room.request("say", {"text": "four"})
        await until(lambda: "four" in seen, "bob receives the next kept event")
        assert seen == ["snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"]


async def test_C20_gets_what_was_kept_while_it_was_out_after_it_was_removed_before_anything_was_kept(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open_away_for_long("bob")

        # In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
        alice_room = await alice.join("quiet", id, create=True)
        alice_sees = Seen(alice_room)
        seen = Seen(await bob.join("quiet", id))
        await alice_room.request("add", ONE)
        await until(lambda: seen.values[-1:] == [1], "bob receives an event")
        await app.disconnect(bob)
        await until(lambda: alice_sees.count("bob", PresenceStatus.LEFT), "bob is removed")
        await alice_room.request("say", {"text": "one"})
        await alice_room.request("say", {"text": "two"})
        await until(lambda: len(seen.said) == 2, "bob has what was kept while he was out", 15)
        assert seen.said == ["one (replayed)", "two (replayed)"]
        await alice_room.request("say", {"text": "three"})
        await until(lambda: len(seen.said) == 3, "bob receives the next kept event")
        assert seen.said[-1] == "three"


async def test_C21_follows_the_room_again_after_it_was_removed_while_away(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open_away_for_long("bob")
        alice_room = await alice.join("quick", id, create=True)
        alice_sees = Seen(alice_room)
        bob_room = await bob.join("quick", id)
        seen = Seen(bob_room)
        for _ in range(3):
            await alice_room.request("add", ONE)
        await until(lambda: seen.values[-1:] == [3], "bob receives three events")
        await app.disconnect(bob)
        await until(lambda: alice_sees.count("bob", PresenceStatus.LEFT), "bob is removed")
        await alice_room.request("add", {"amount": 10})
        await alice_room.request("say", {"text": "while bob was out"})

        # Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
        await until(lambda: alice_sees.count("bob", PresenceStatus.ONLINE) == 2, "bob is back", 15)
        await until(lambda: seen.snapshots[-1] == 13, "bob has the state as it is now")
        assert seen.said == ["while bob was out (replayed)"]

        # and the events after it, none of them dropped as one he already has.
        await alice_room.request("add", ONE)
        await until(lambda: seen.values[-1] == 14, "bob receives the next event")
        assert not bob_room.is_closed


async def test_C22_gets_notices_from_server_code_on_every_client_of_its_user_from_the_moment_it_is_connected(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        player = f"user-{new_id()}"
        seen: tuple[list[str], list[str]] = ([], [])

        def follow(into: list[str]) -> Callable[[UserChannel], object]:
            return lambda user: user.on("invite", lambda data, _: into.append(data["game"]))

        first = await app.open(player, on_user_channel=follow(seen[0]))

        # Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
        assert await server.notify(player, "g1", keep=False) == "Sent"
        second = await app.open(player, on_user_channel=follow(seen[1]))
        assert await server.notify(player, "g2", keep=True) == "Sent"
        await until(lambda: len(seen[0]) == 2 and len(seen[1]) == 1, "both get the notices")
        assert seen == (["g1", "g2"], ["g2"])
        assert first.user is not None
        assert second.user is not None


async def test_C23_gives_a_new_client_the_notices_kept_while_the_user_had_nothing_open_before_live_ones(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        player = f"user-{new_id()}"
        assert await server.notify(player, "g1", keep=True) == "Kept"
        assert await server.notify(player, "lost", keep=False) == "Dropped"
        seen: list[tuple[str, bool]] = []
        await app.open(
            player,
            on_user_channel=lambda user: user.on(
                "invite", lambda data, meta: seen.append((data["game"], meta.replayed))
            ),
        )
        await until(lambda: len(seen) == 1, "the kept notice")
        assert await server.notify(player, "g2", keep=False) == "Sent"
        await until(lambda: len(seen) == 2, "the live notice")
        assert seen == [("g1", True), ("g2", False)]


async def test_C24_pages_the_history_of_a_new_client_on_from_its_catch_up_however_early_the_app_asks(
    server: LiveServer,
) -> None:
    async with running(server) as app:
        player = f"user-{new_id()}"

        # Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
        for game in ["g1", "g2", "g3"]:
            assert await server.notify(player, game, keep=True, pad=20_000) == "Kept"
        user = (await app.open(player)).user
        assert user is not None
        pages = [await user.history(limit=1) for _ in range(2)]
        assert [(kept.position, kept.data["game"]) for page in pages for kept in page.events] == [(2, "g2"), (1, "g1")]


async def test_C42_reconnects_and_goes_on_after_a_message_larger_than_it_accepts(server: LiveServer) -> None:
    async with running(server) as app:
        player = f"user-{new_id()}"
        client = await app.open(player, max_incoming_message_bytes=4_096, reconnect_delay=0.1)
        room = await client.join("counter", new_id(), create=True)
        states: list[ClientState] = []
        client.on_state_change(states.append)
        # The server does not keep it. One that it keeps would come again with every snapshot.
        assert await server.notify(player, "g1", keep=False, pad=5_000) == "Sent"
        await until(lambda: len(states) == 2, "a new connection")
        assert states == [ClientState.RECONNECTING, ClientState.CONNECTED]
        assert await room.request("add", ONE) == 1


async def test_comes_back_with_its_rooms_after_pause_and_resume_and_keeps_its_seat(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob", reconnect_delay=5, max_reconnect_delay=5)
        alice_room = await alice.join("counter", id, create=True)
        alice_sees = Seen(alice_room)
        bob_room = await bob.join("counter", id)
        seen = Seen(bob_room)
        bob.pause()
        assert bob.state is ClientState.PAUSED
        await until(lambda: alice_sees.count("bob", PresenceStatus.RECONNECTING), "alice sees bob away")
        await alice_room.request("add", ONE)
        await alice_room.request("say", {"text": "hello"})
        with pytest.raises(NotConnectedError):
            await bob_room.request("add", ONE)

        started = time.monotonic()
        bob.resume()
        await until(lambda: seen.said and seen.snapshots[-1] == 1, "bob has caught up")
        assert time.monotonic() - started < 3  # not after the back-off of 5 s
        assert seen.said == ["hello (replayed)"]
        assert await bob_room.request("add", ONE) == 2
        assert alice_sees.count("bob", PresenceStatus.LEFT) == 0

        # On a connection that is there, resume() only looks.
        states: list[ClientState] = []
        bob.on_state_change(states.append)
        bob.resume()
        await asyncio.sleep(0.5)
        assert states == []
        assert await bob_room.request("add", ONE) == 3


async def test_sends_and_reads_text_and_numbers_as_they_are(server: LiveServer) -> None:
    async with running(server) as app:
        alice = await app.open("alice")
        room = await alice.join("counter", new_id(), create=True)
        seen = Seen(room)
        text = 'Zürich 🎲 \x00 "quoted"'
        await room.request("say", {"text": text})
        await until(lambda: seen.said, "the text comes back")
        assert seen.said == [text]
        assert await room.request("stamp", {"at": 2**53 + 1}) == 2**53 + 1


async def test_follows_a_room_that_sends_faster_than_the_app_handles(server: LiveServer) -> None:
    async with running(server) as app:
        id = new_id()
        alice = await app.open("alice")
        bob = await app.open("bob", max_pending_handler_calls=20)
        alice_room = await alice.join("counter", id, create=True)
        bob_room = await bob.join("counter", id)
        values: list[int] = []

        async def slow(data: Any, _: object) -> None:
            values.append(data["value"])
            await asyncio.sleep(0.002)

        bob_room.on_snapshot(lambda view, _: values.append(view["value"]))
        bob_room.on("changed", slow)
        for _ in range(10):
            await asyncio.gather(*(alice_room.request("add", ONE) for _ in range(30)))
        await until(lambda: values[-1] == 300, "bob ends where the room is")
        assert values == sorted(values)
