"""A client that is paused, and a computer that slept, against a gateway the test scripts."""

import asyncio

import pytest
from scripted_gateway import IN_SYNC, JOINED, ScriptedGateway, VirtualLoop, changed, ok, snapshot, watch

from grainwire import ClientState, ConnectError, NotConnectedError, OutcomeUnknownError


async def test_pause_closes_the_connection_stops_every_timer_and_tells_the_app(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    states: list[ClientState] = []
    client.on_state_change(states.append)
    client.pause()
    await gateway.settle()
    assert gateway.connection.closed_by_client
    assert states == [ClientState.PAUSED]
    loop = asyncio.get_running_loop()
    assert isinstance(loop, VirtualLoop)
    assert loop.timers == 0
    await gateway.wait(3_600_000)
    assert len(gateway.connections) == 1
    client.pause()
    await gateway.settle()
    assert len(states) == 1


async def test_a_paused_client_fails_new_requests_and_keeps_the_ones_that_wait(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    adding = await gateway.start(room.request("add", {"amount": 1}))
    first = await gateway.until_sent("cmd/add", 1)
    client.pause()
    late = await gateway.start(room.request("add"))
    joining = await gateway.start(client.join("counter", "r2"))
    assert isinstance(late.exception(), NotConnectedError)
    assert isinstance(joining.exception(), NotConnectedError)
    await gateway.wait(2000)
    assert not adding.done()

    # It goes out again under its own id once the room is back.
    client.resume()
    await gateway.settle()
    await gateway.connection.accept()
    rejoin = await gateway.until_sent("sys/join", 2)
    assert len(gateway.sent("cmd/add")) == 1
    await gateway.deliver(snapshot())
    await gateway.reply(rejoin, JOINED)
    _, second = gateway.sent("cmd/add")
    assert second.cmd == first.cmd
    await gateway.reply(second, ok(1))
    assert adding.result() == 1


async def test_pause_stops_an_attempt_to_reconnect(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    await gateway.connection.end()
    client.pause()
    await gateway.wait(60_000)
    assert len(gateway.connections) == 1
    client.resume()
    await gateway.settle()
    assert len(gateway.connections) == 2
    await gateway.wait(100)
    client.pause()
    assert gateway.connection.closed_by_client
    await gateway.wait(60_000)
    assert len(gateway.connections) == 2
    assert client.state is ClientState.PAUSED


async def test_resume_connects_at_once_with_a_new_token_and_the_rooms_catch_up(gateway: ScriptedGateway) -> None:
    tokens = iter(["t1", "t2"])
    client = await gateway.connected(token=lambda: next(tokens))
    room = await gateway.join(client)
    seen = watch(room)
    client.pause()
    await gateway.wait(20_000)
    client.resume()
    assert client.state is ClientState.RECONNECTING
    await gateway.settle()
    assert gateway.connection.password == "t2"
    await gateway.connection.accept()
    rejoin = await gateway.until_sent("sys/join", 2)
    await gateway.deliver(snapshot(7, 7))
    await gateway.reply(rejoin, JOINED)
    await gateway.deliver(changed(8, 8))
    assert seen == ["S0", "S7", "E8#8"]


async def test_C35_a_request_whose_time_ran_out_during_a_pause_is_never_sent_again(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    adding = await gateway.start(room.request("add"))
    await gateway.until_sent("cmd/add", 1)
    client.pause()
    await gateway.wait(60_000)
    assert not adding.done()
    client.resume()
    await gateway.settle()
    assert isinstance(adding.exception(), OutcomeUnknownError)

    # The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again,
    # the command could run twice.
    await gateway.connection.accept()
    await gateway.deliver(snapshot())
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    await gateway.wait(20_000)
    assert len(gateway.sent("cmd/add")) == 1


async def test_C35_the_longest_wait_an_app_can_ask_for_ends_before_the_server_forgets_the_command(
    gateway: ScriptedGateway,
) -> None:
    client, room = await gateway.joined(request_timeout=300_000)
    with pytest.raises(ValueError, match="timeout must be 300 seconds or less, not 900"):
        await room.request("add", timeout=900)
    calls = [await gateway.start(room.request("add")), await gateway.start(room.request("add", timeout=300))]
    client.pause()
    await gateway.wait(660_000)
    client.resume()
    await gateway.settle()
    await gateway.connection.accept()
    await gateway.deliver(snapshot())
    await gateway.reply(await gateway.until_sent("sys/join", 2), JOINED)
    await gateway.wait(20_000)
    assert [type(call.exception()) for call in calls] == [OutcomeUnknownError] * 2
    assert len(gateway.sent("cmd/add")) == 2


async def test_resume_does_not_wait_for_the_back_off(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    await gateway.connection.end()
    client.resume()
    await gateway.settle()
    assert len(gateway.connections) == 2

    # Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
    client.resume()
    await gateway.settle()
    assert len(gateway.connections) == 2
    hanging = gateway.connection
    await gateway.wait(3000)
    client.resume()
    await gateway.settle()
    assert hanging.closed_by_client
    assert len(gateway.connections) == 3
    await gateway.connection.accept()
    assert client.state is ClientState.CONNECTED


async def test_resume_goes_on_with_the_back_off_when_it_cannot_connect(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    client.pause()
    client.resume()
    await gateway.settle()
    await gateway.connection.refuse(ConnectError("No network."))
    await gateway.wait(500)
    assert len(gateway.connections) == 3
    assert client.state is ClientState.RECONNECTING


async def test_resume_checks_a_connection_that_is_there_and_keeps_it_when_the_server_answers(
    gateway: ScriptedGateway,
) -> None:
    client, _ = await gateway.joined()
    client.resume()
    await gateway.settle()
    assert gateway.connection.probes == 1
    [sync] = gateway.sent("sys/sync")
    await gateway.reply(sync, IN_SYNC)
    await gateway.wait(10_000)
    assert len(gateway.connections) == 1
    assert client.state is ClientState.CONNECTED


async def test_resume_replaces_a_connection_on_which_no_answer_comes_within_3_seconds(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    states: list[ClientState] = []
    client.on_state_change(states.append)
    gateway.answers_probes = False
    dead = gateway.connection
    client.resume()
    client.resume()
    await gateway.wait(2900)
    assert dead.probes == 1
    assert len(gateway.connections) == 1
    await gateway.wait(100)
    assert dead.closed_by_client
    assert len(gateway.connections) == 2
    await gateway.connection.accept()
    await gateway.until_sent("sys/join", 2)
    assert states == [ClientState.RECONNECTING, ClientState.CONNECTED]


async def test_a_check_ends_with_its_connection_and_leaves_the_next_one_alone(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    gateway.answers_probes = False
    client.resume()
    await gateway.reconnected()
    await gateway.wait(10_000)
    assert len(gateway.connections) == 2
    assert client.state is ClientState.CONNECTED


async def test_resume_starts_the_back_off_again(gateway: ScriptedGateway) -> None:
    client, _ = await gateway.joined()
    await gateway.connection.end()
    for wait in [500, 1000, 2000]:
        await gateway.wait(wait)
        await gateway.connection.refuse(ConnectError("No network."))
    client.resume()
    await gateway.settle()
    await gateway.connection.refuse(ConnectError("No network."))
    made = len(gateway.connections)
    await gateway.wait(500)
    assert len(gateway.connections) == made + 1


async def test_pause_and_resume_do_nothing_on_a_closed_client(gateway: ScriptedGateway) -> None:
    client, room = await gateway.joined()
    adding = await gateway.start(room.request("add"))
    client.close()
    client.resume()
    client.pause()
    client.close()
    await gateway.wait(60_000)
    assert client.state is ClientState.DISCONNECTED
    assert isinstance(adding.exception(), OutcomeUnknownError)
    assert len(gateway.connections) == 1


async def test_a_timer_that_comes_late_makes_the_client_check_the_connection(gateway: ScriptedGateway) -> None:
    await gateway.joined()
    gateway.answers_probes = False
    await gateway.wait(1000)
    gateway.sleep(600_000)
    assert gateway.connection.probes == 0
    await gateway.wait(2500)
    assert gateway.connections[0].probes == 1
    await gateway.wait(3000)
    assert len(gateway.connections) == 2


async def test_the_connection_is_checked_as_soon_as_the_app_does_something_after_a_long_sleep(
    gateway: ScriptedGateway,
) -> None:
    _, room = await gateway.joined()
    await gateway.wait(1000)
    gateway.sleep(600_000)
    await gateway.start(room.request("add"))
    await gateway.wait(10)
    assert gateway.connection.probes == 1
    assert len(gateway.sent("sys/sync")) == 1


async def test_a_short_sleep_makes_no_check(gateway: ScriptedGateway) -> None:
    await gateway.joined()
    await gateway.wait(1000)
    gateway.sleep(3000)
    await gateway.wait(20_000)
    assert gateway.connection.probes == 0


async def test_a_quiet_client_wakes_once_per_sync_interval_for_all_of_its_rooms(gateway: ScriptedGateway) -> None:
    client = await gateway.connected()
    for index in range(20):
        joining = await gateway.start(client.join("counter", f"q{index}"))
        await gateway.deliver(snapshot(room=f"counter/q{index}"))
        await gateway.reply(await gateway.until_sent("sys/join", index + 1), JOINED)
        assert joining.done()

    wakes = set()
    answered = 0
    for _ in range(600):
        await gateway.wait(100)
        for sync in gateway.sent("sys/sync")[answered:]:
            answered += 1
            wakes.add(sync.at)
            await gateway.reply(sync, IN_SYNC)
    assert 60 <= answered <= 80
    assert len(wakes) <= 4
