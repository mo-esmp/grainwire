"""Making a connection and keeping one, against a gateway the test scripts."""

import asyncio
import gc
import sys
import weakref
from typing import Any

import pytest
from scripted_gateway import JOINED, ScriptedGateway, changed, ok, snapshot, watch

from grainwire import (
    ClientState,
    ConnectError,
    GrainWireClient,
    NotConnectedError,
    NotSentError,
    OutcomeUnknownError,
    Room,
)
from grainwire._transport import Accepted

# The first connection


async def test_a_first_connection_that_is_refused_fails_with_the_reason_of_the_server(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.refuse(ConnectError("Not authorized.", 0x87))
    assert isinstance(error := connecting.exception(), ConnectError)
    assert error.reason_code == 0x87
    await gateway.wait(60_000)
    assert len(gateway.connections) == 1


async def test_a_first_connection_that_takes_too_long_fails_and_is_not_tried_again(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting(connect_timeout=2000)
    await gateway.wait(2000)
    assert isinstance(connecting.exception(), ConnectError)
    assert gateway.connection.closed_by_client
    await gateway.wait(60_000)
    assert len(gateway.connections) == 1


async def test_a_first_connection_waits_for_its_token_no_longer_than_for_the_rest(gateway: ScriptedGateway) -> None:
    token: asyncio.Future[str] = asyncio.get_running_loop().create_future()
    connecting = await gateway.connecting(connect_timeout=2000, token=lambda: asyncio.shield(token))
    await gateway.wait(2000)
    assert isinstance(connecting.exception(), ConnectError)
    token.set_result("late")
    await gateway.wait(1000)
    assert gateway.connections == []


async def test_a_first_connection_fails_with_the_token_providers_own_error(gateway: ScriptedGateway) -> None:
    def signed_out() -> str:
        raise LookupError("signed out")

    connecting = await gateway.connecting(token=signed_out)
    assert isinstance(connecting.exception(), LookupError)
    assert gateway.connections == []


async def test_a_first_connection_that_ends_the_moment_it_is_made_fails(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    connection = gateway.connection
    connection.opened.set_result(Accepted())
    connection.request.on_closed(0x8B)
    await gateway.settle()
    assert isinstance(error := connecting.exception(), ConnectError)
    assert error.reason_code == 0x8B
    assert connection.closed_by_client


async def test_a_first_connection_is_given_up_when_its_caller_is(gateway: ScriptedGateway) -> None:
    connecting = await gateway.connecting()
    connecting.cancel()
    await gateway.settle()
    assert connecting.cancelled()
    assert gateway.connection.closed_by_client
    await gateway.wait(60_000)
    assert len(gateway.connections) == 1


# The protocol version


@pytest.mark.parametrize("versions", [(), ("1",), ("1", "1")])
async def test_C25_the_client_goes_on_with_a_server_that_names_its_version_or_none(
    gateway: ScriptedGateway, versions: tuple[str, ...]
) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(versions=versions)
    client = connecting.result()
    assert (client.state, client.player_id, client.client_id) == (ClientState.CONNECTED, "alice", "c1")
    assert len(gateway.connection.subscribed) == 1


@pytest.mark.parametrize("versions", [("2",), ("1", "2"), ("2", "1")])
async def test_C26_a_first_connection_to_a_server_of_another_version_fails_and_names_both_versions(
    gateway: ScriptedGateway, versions: tuple[str, ...]
) -> None:
    connecting = await gateway.connecting()
    await gateway.connection.accept(versions=versions)
    assert isinstance(error := connecting.exception(), ConnectError)
    assert error.reason_code is None
    assert str(error) == "The server speaks version 2 of the GrainWire protocol, and this client speaks version 1."
    assert gateway.connection.subscribed == []
    assert gateway.connection.closed_by_client
    await gateway.wait(60_000)
    assert len(gateway.connections) == 1


async def test_C27_the_client_keeps_trying_after_a_reconnect_until_a_server_speaks_its_version(
    gateway: ScriptedGateway,
) -> None:
    client, _ = await gateway.joined()
    await gateway.connection.end()

    # Servers are being updated: the next few connections reach one that speaks version 2 only.
    for wait in [500, 1000, 2000]:
        ended_at = gateway.now()
        await gateway.wait(wait)
        assert gateway.connection.at - ended_at == wait
        await gateway.connection.accept(versions=("2",))
        assert gateway.connection.closed_by_client
        assert gateway.connection.subscribed == []
        assert client.state is ClientState.RECONNECTING

    assert len(gateway.sent("sys/join")) == 1
    await gateway.wait(4000)
    await gateway.connection.accept(versions=("1",))
    assert client.state is ClientState.CONNECTED
    await gateway.until_sent("sys/join", 2)


# The reconnect back-off


async def wait_after_end(gateway: ScriptedGateway, reason_code: int | None = None) -> int:
    """The connection ends, or an attempt fails. Returns how long the client waits before it tries again."""
    attempts = len(gateway.connections)
    ended_at = gateway.now()
    await gateway.connection.end(reason_code)
    while len(gateway.connections) == attempts:
        assert gateway.now() - ended_at < 60_000, "the client tries to reconnect within 60 s"
        await gateway.wait(25)
    return gateway.connection.at - ended_at


async def test_C28_the_back_off_is_kept_when_every_connection_ends_soon_after_it_was_made(
    gateway: ScriptedGateway,
) -> None:
    await gateway.connected(reconnect_delay=100, max_reconnect_delay=2000)
    waits = []
    for _ in range(6):
        waits.append(await wait_after_end(gateway))
        await gateway.connection.accept()
    assert waits == [100, 200, 400, 800, 1600, 2000]


async def test_C28_the_back_off_starts_again_once_a_connection_has_lasted_as_long_as_the_longest_wait(
    gateway: ScriptedGateway,
) -> None:
    await gateway.connected(reconnect_delay=100, max_reconnect_delay=2000)
    assert await wait_after_end(gateway) == 100
    await gateway.connection.accept()
    assert await wait_after_end(gateway) == 200
    await gateway.connection.accept()
    await gateway.wait(2000)
    assert await wait_after_end(gateway) == 100


async def test_the_back_off_starts_again_with_a_new_token_when_the_token_expired(gateway: ScriptedGateway) -> None:
    tokens = 0

    async def token() -> str:
        nonlocal tokens
        tokens += 1
        return f"t{tokens}"

    await gateway.connected(reconnect_delay=100, max_reconnect_delay=2000, token=token)
    assert await wait_after_end(gateway) == 100
    await gateway.connection.accept()
    assert await wait_after_end(gateway) == 200
    await gateway.connection.accept()
    assert await wait_after_end(gateway, 0xA0) == 100
    assert (gateway.connection.username, gateway.connection.password) == ("token", "t4")

    # Closed for another reason, it goes on where it was.
    await gateway.connection.accept()
    assert await wait_after_end(gateway, 0x8B) == 200


async def test_the_back_off_goes_on_while_the_server_cannot_be_reached_or_the_token_provider_fails(
    gateway: ScriptedGateway,
) -> None:
    tokens = 0

    def token() -> str:
        nonlocal tokens
        tokens += 1
        if tokens == 4:
            raise LookupError("no token")
        return f"t{tokens}"

    await gateway.connected(reconnect_delay=100, max_reconnect_delay=2000, token=token)
    await gateway.wait(5000)

    # The first wait is short, because the connection had lasted. No attempt after it connects.
    assert await wait_after_end(gateway) == 100
    waits = []
    # The attempt after 400 ms has no token, so it opens no connection: 400 and 800 make one wait of 1,200.
    for wait in [200, 1200, 1600, 2000]:
        failed_at = gateway.now()
        await gateway.connection.refuse(ConnectError("Nobody there."))
        await gateway.wait(wait)
        waits.append(gateway.connection.at - failed_at)
    assert waits == [200, 1200, 1600, 2000]


async def test_an_attempt_that_takes_too_long_is_given_up(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    await gateway.connection.end()
    await gateway.wait(500)
    hanging = gateway.connection
    await gateway.wait(10_000)
    assert hanging.closed_by_client
    await gateway.wait(1000)
    await gateway.connection.accept()
    assert len(gateway.connections) == 3
    assert client.state is ClientState.CONNECTED


async def test_a_token_that_does_not_come_is_given_up_and_another_one_is_asked_for(gateway: ScriptedGateway) -> None:
    tokens: list[asyncio.Future[str]] = []

    def token() -> asyncio.Future[str]:
        tokens.append(asyncio.get_running_loop().create_future())
        if len(tokens) == 1:
            tokens[0].set_result("t1")
        return tokens[-1]

    client = await gateway.connected(token=token)
    await gateway.connection.end()
    await gateway.wait(500 + 10_000 + 1000)
    assert len(tokens) == 3
    assert tokens[1].cancelled()
    assert len(gateway.connections) == 1
    tokens[2].set_result("t3")
    await gateway.settle()
    assert gateway.connection.password == "t3"
    await gateway.connection.accept()
    assert client.state is ClientState.CONNECTED


async def test_what_arrives_on_a_connection_the_client_has_left_is_not_read(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    seen = watch(room)
    left = gateway.connection
    await gateway.reconnected()
    left.request.on_message(b'{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"d":{"value":1}}')
    left.request.on_closed(None)
    await gateway.settle()
    assert seen == ["S0"]
    assert client.state is ClientState.CONNECTED


# The MQTT quality of service


async def test_requests_go_out_at_qos_1_and_the_inbox_comes_at_qos_0_by_default(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    assert gateway.connection.subscribed == [("clients/c1/inbox", 0)]
    room = await gateway.join(client)
    await gateway.start(room.request("add"))
    room.send("add")
    assert [published.qos for published in gateway.published] == [1, 1, 1]


async def test_the_qos_the_app_asks_for_is_used_for_every_request_and_for_the_inbox(gateway: ScriptedGateway) -> None:
    client = await gateway.connected(command_qos=2, inbox_qos=2)
    assert gateway.connection.subscribed == [("clients/c1/inbox", 2)]
    room = await gateway.join(client)
    await gateway.start(room.request("add"))
    room.send("add")
    assert [published.qos for published in gateway.published] == [2, 2, 2]


async def test_a_request_fails_at_once_when_the_server_takes_no_message_at_its_qos(gateway: ScriptedGateway) -> None:
    client = await gateway.connected(command_qos=2, maximum_qos=1)
    with pytest.raises(NotSentError, match="QoS 2"):
        await client.join("counter", "r1")
    assert gateway.published == []


async def test_a_request_that_an_earlier_connection_may_have_delivered_keeps_waiting(gateway: ScriptedGateway) -> None:
    client = await gateway.connected(command_qos=2, request_timeout=5000)
    room = await gateway.join(client)
    adding = await gateway.start(room.request("add"))
    await gateway.reconnected(maximum_qos=1)
    await gateway.wait(3000)
    assert not adding.done()
    await gateway.wait(3000)
    assert isinstance(adding.exception(), OutcomeUnknownError)
    assert len(gateway.sent("cmd/add")) == 1
    with pytest.raises(NotSentError):
        room.send("add")

    # The room is not joined again and again on this connection; the next one takes the join.
    await gateway.wait(30_000)
    assert len(gateway.sent("sys/join")) == 1
    await gateway.reconnected()
    await gateway.until_sent("sys/join", 2)


@pytest.mark.parametrize(
    "options",
    [
        {"command_qos": 0},
        {"command_qos": 3},
        {"inbox_qos": 3},
        {"inbox_qos": -1},
        {"gap_wait": 0},
        {"request_timeout": -1},
        {"request_timeout": 301},
        {"connect_timeout": float("nan")},
        {"max_pending_handler_calls": 0},
        {"max_incoming_message_bytes": 4_095},
        {"max_incoming_message_bytes": 268_435_461},
        {"url": "https://example.com"},
        {"url": "ws://"},
        {"url": "ws://example.com:99999"},
    ],
)
async def test_options_are_checked_before_anything_is_sent(options: dict[str, Any]) -> None:
    arguments: dict[str, Any] = {"url": "ws://127.0.0.1:1/mqtt"} | options
    with pytest.raises(ValueError, match=r"must be|out of range"):
        await GrainWireClient.connect(**arguments)


# The end of a client


async def test_C41_a_request_that_was_sent_has_an_unknown_outcome_when_the_client_is_closed(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined()
    sent = await gateway.start(room.request("add"))
    await gateway.reconnected()
    held_back = await gateway.start(room.request("add"))
    client.close()
    await gateway.settle()
    # The server may have done the first one, and only its reply is missing.
    unknown = sent.exception()
    assert isinstance(unknown, OutcomeUnknownError)
    assert unknown.command_id == gateway.sent("cmd/add")[0].cmd
    assert isinstance(held_back.exception(), NotConnectedError)
    assert len(gateway.sent("cmd/add")) == 1


async def test_a_closed_client_ends_what_waits_and_tells_the_app(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    states: list[ClientState] = []
    client.on_state_change(states.append)
    waiting = [
        await gateway.start(work)
        for work in (room.request("add"), room.history(), room.history(), client.join("counter", "r2"))
    ]
    syncing = await gateway.start(room.sync())
    client.close()
    await gateway.settle()
    # The second page waits for the first one, and was not sent.
    ends = [OutcomeUnknownError, OutcomeUnknownError, NotConnectedError, NotConnectedError]
    assert [type(task.exception()) for task in waiting] == ends
    assert syncing.done()
    assert states == [ClientState.DISCONNECTED]
    assert gateway.connection.closed_by_client
    for work in (room.request("add"), room.sync(), client.join("counter", "r3")):
        with pytest.raises(NotConnectedError):
            await work
    await room.leave()


async def test_a_join_fails_when_the_app_closes_the_client_while_it_adds_its_handlers(
    gateway: ScriptedGateway,
) -> None:
    client = await gateway.connected()
    with pytest.raises(NotConnectedError):
        await client.join("counter", "r1", handlers=lambda _: client.close())
    core = gateway.cores[0]
    assert (gateway.published, core.rooms, core._pending, core._joining) == ([], {}, {}, {})


async def test_a_join_somebody_waits_for_already_fails_when_the_app_closes_the_client_while_it_adds_its_handlers(
    gateway: ScriptedGateway,
) -> None:
    client = await gateway.connected()
    first = await gateway.start(client.join("counter", "r1"))
    with pytest.raises(NotConnectedError):
        await client.join("counter", "r1", handlers=lambda _: client.close())
    await gateway.settle()
    assert isinstance(first.exception(), NotConnectedError)


@pytest.mark.skipif(sys.version_info < (3, 12), reason="Python 3.11 has no eager tasks")
async def test_a_client_works_in_an_app_whose_tasks_start_at_once(gateway: ScriptedGateway) -> None:
    asyncio.get_running_loop().set_task_factory(getattr(asyncio, "eager_task_factory"))  # noqa: B009
    client, room = await gateway.joined()
    seen = watch(room)
    await gateway.settle()
    await gateway.deliver(changed(1, 1))
    await gateway.deliver(changed(2, 2))
    assert seen == ["S0", "E1#1", "E2#2"]
    client.resume()
    await gateway.wait(5000)
    assert gateway.connection.probes == 1
    assert client.state is ClientState.CONNECTED


async def test_a_client_closes_at_the_end_of_its_block(gateway: ScriptedGateway) -> None:
    async with await gateway.connected() as client:
        assert repr(client) == "<GrainWireClient c1 (connected)>"
    assert client.state is ClientState.DISCONNECTED
    assert gateway.connection.closed_by_client


async def test_a_closed_client_does_not_stay_in_memory(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()

    class App:
        """Handlers often hold the client, and the client holds them."""

        def __init__(self, client: GrainWireClient, room: Room) -> None:
            self.client = client
            client.on_state_change(self.handle)
            room.on("changed", self.handle)
            room.on_snapshot(self.handle)
            room.on_presence(self.handle)
            room.on_closed(self.handle)

        async def handle(self, *_: object) -> None: ...

    app = weakref.ref(App(client, room))
    core = weakref.ref(client._core)
    adding = await gateway.start(room.request("add"))
    await gateway.deliver(changed(1, 1))
    assert app() is not None
    client.close()
    await gateway.settle()

    # The app's side goes at once, and needs no garbage collection.
    gc.disable()
    try:
        assert isinstance(adding.exception(), OutcomeUnknownError)
        assert app() is None
    finally:
        gc.enable()

    # The rest refers to itself, as an asyncio program does everywhere.
    del client, room, adding
    gateway.cores.clear()
    gateway.connections.clear()
    gc.collect()
    assert core() is None


async def test_a_refused_call_changes_nothing_for_the_ones_after_it(gateway: ScriptedGateway) -> None:
    _, room = await gateway.joined()
    adding = await gateway.start(room.request("add"))
    await gateway.reply(gateway.sent("cmd/add")[0], {"status": "rejected", "code": "no"})
    assert adding.exception() is not None
    again = await gateway.start(room.request("add"))
    await gateway.reply(gateway.sent("cmd/add")[1], ok(1))
    assert again.result() == 1
    await gateway.reconnected()
    await gateway.deliver(snapshot(1, 1))
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    assert len(gateway.sent("cmd/add")) == 2
