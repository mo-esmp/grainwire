"""The client's MQTT connection, against the test server and against one that the test scripts: what the other scripted
tests take for granted."""

import asyncio
import json
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from typing import Any

import pytest
from live_server import LiveServer
from network import Certificate, Network
from waiting import until

from grainwire import ClientState, ConnectError, GrainWireClient, NotSentError, Room
from grainwire._connection import MqttConnection
from grainwire._protocol import inbox_topic
from grainwire._settings import new_id
from grainwire._transport import Accepted, TransportRequest


@asynccontextmanager
async def connected(url: str, **options: Any) -> AsyncIterator[GrainWireClient]:
    async with await GrainWireClient.connect(url, username="alice", reconnect_delay=0.1, **options) as client:
        yield client


class Direct:
    """The transport by itself, without a client."""

    def __init__(self, url: str) -> None:
        self.messages: list[Any] = []
        self.closed: list[int | None] = []
        self.client_id = f"direct-{new_id()}"
        self.connection = MqttConnection(
            TransportRequest(
                url=url,
                client_id=self.client_id,
                keep_alive=60,
                max_packet=1_048_576,
                ssl_context=None,
                on_message=lambda payload: self.messages.append(json.loads(payload)),
                on_closed=self.closed.append,
            )
        )

    async def open(self) -> Accepted:
        accepted = await self.connection.open("alice", None)
        await self.connection.subscribe(inbox_topic(self.client_id), 0)
        return accepted

    def publish(self, path: str, body: dict[str, object], *, qos: int = 1, limit: int = 1000) -> bool:
        return self.connection.publish(f"rooms/counter/{path}", json.dumps(body).encode(), qos, limit)


async def add(room: Room, amount: int) -> Any:
    return await room.request("add", {"amount": amount})


async def test_a_network_that_went_silent_is_found_by_resume_and_its_socket_is_closed(server: LiveServer) -> None:
    async with Network.open(server.port) as network, connected(network.url) as client:
        states: list[ClientState] = []
        client.on_state_change(states.append)
        room = await client.join("counter", new_id(), create=True)
        assert await add(room, 1) == 1

        # On a connection that answers, resume() changes nothing.
        client.resume()
        await asyncio.sleep(0.3)
        assert (network.opened, states) == (1, [])

        network.lose_connections()
        client.resume()
        await until(lambda: len(states) == 2, "the client finds out and is back", 5)
        assert states == [ClientState.RECONNECTING, ClientState.CONNECTED]
        assert await add(room, 1) == 2
        await until(lambda: network.closed == 1, "the old socket is closed", 5)
        assert network.opened == 2


async def test_the_reason_the_server_gives_for_closing_arrives_once(server: LiveServer) -> None:
    direct = Direct(server.url)
    accepted = await direct.connection.open("alice", "expires-in-ms:700")
    assert dict(accepted.properties)["gw-player"] == "alice"
    assert accepted.maximum_qos == 2
    await until(lambda: direct.closed, "the server closes")
    await asyncio.sleep(0.2)
    assert direct.closed == [0xA0]
    direct.connection.close()
    direct.connection.close()


async def test_a_connection_that_is_cut_says_so_once_and_without_a_reason(server: LiveServer) -> None:
    async with Network.open(server.port) as network:
        direct = Direct(network.url)
        await direct.open()
        network.cut()
        await until(lambda: direct.closed, "the connection ends")
        await asyncio.sleep(0.2)
        assert direct.closed == [None]
        with pytest.raises(ConnectError):
            await direct.connection.probe()


async def test_a_connection_that_is_closed_says_nothing_more_also_when_it_was_still_being_made(
    server: LiveServer,
) -> None:
    direct = Direct(server.url)
    await direct.open()
    direct.publish("x/sys/leave", {"cmd": "c1"})
    direct.connection.close()

    async with Network.open(server.port) as network:
        network.stand_still()
        slow = Direct(network.url)
        opening = asyncio.create_task(slow.open())
        await until(lambda: network.opened == 1, "the attempt has begun")
        slow.connection.close()
        with pytest.raises(ConnectError):
            await opening
        network.go_on()
        await until(lambda: network.closed == 1, "the socket is closed")
    for each in (direct, slow):
        assert (each.messages, each.closed) == ([], [])


async def test_closing_sends_what_waits_and_tells_the_server(server: LiveServer) -> None:
    async with Network.open(server.port) as network:
        direct = Direct(network.url)
        await direct.open()
        for number in range(3):
            direct.publish("x/sys/leave", {"cmd": f"c{number}"})
        direct.connection.close()
        await until(lambda: network.closed == 1, "the socket is closed")
        *_, (_, last), (closing, _) = network.frames()
        assert closing == 0x88  # the WebSocket's own goodbye, behind MQTT's
        assert all(f"c{number}".encode() in last for number in range(3))
        assert last.endswith(b"\xe0\x00")

        # With a network that takes nothing, it takes a second and no more.
        direct = Direct(network.url)
        await direct.open()
        network.stand_still()
        direct.publish("x/sys/leave", {"cmd": "c", "pad": "x" * 5_000_000})
        direct.connection.close()
        await asyncio.sleep(1.5)
        network.go_on()
        await until(lambda: network.closed == 2, "the socket is closed")
        assert direct.closed == []


async def test_nothing_is_left_running_when_the_app_ends_right_after_closing(server: LiveServer) -> None:
    async with connected(server.url) as client:
        await client.join("counter", new_id(), create=True)
    await asyncio.sleep(0.5)
    assert asyncio.all_tasks() == {asyncio.current_task()}


async def test_a_server_that_is_not_there_or_speaks_something_else_is_a_connect_error(server: LiveServer) -> None:
    for url in ["ws://127.0.0.1:1/mqtt", f"ws://127.0.0.1:{server.port}/health", "ws://no-such-host.invalid/mqtt"]:
        with pytest.raises(ConnectError) as failed:
            await GrainWireClient.connect(url, connect_timeout=8)
        assert failed.value.reason_code is None


async def test_the_query_of_the_address_reaches_the_server(server: LiveServer) -> None:
    # Asked for in the address, as a client of a later protocol version would.
    direct = Direct(f"{server.url}?gw-format=msgpack")
    accepted = await direct.open()
    assert ("gw-format", "msgpack") in accepted.properties
    direct.connection.close()


async def test_a_subscription_the_server_refuses_fails(server: LiveServer) -> None:
    direct = Direct(server.url)
    await direct.connection.open("alice", None)
    with pytest.raises(ConnectError) as failed:
        await direct.connection.subscribe(inbox_topic("somebody-else"), 0)
    assert failed.value.reason_code is not None
    assert failed.value.reason_code >= 0x80
    direct.connection.close()


async def test_a_ping_of_the_server_is_answered_and_the_connection_goes_on(server: LiveServer) -> None:
    async with Network.open(server.port) as network, connected(network.url) as client:
        room = await client.join("counter", new_id(), create=True)
        network.to_client(b"\x89\x04ping")
        await until(lambda: (0x8A, b"ping") in network.frames(), "the answer")
        assert await add(room, 1) == 1
        assert network.opened == 1


@pytest.mark.parametrize("qos", [1, 2])
async def test_C36_a_leave_and_the_join_right_behind_it_reach_the_server_in_that_order(
    server: LiveServer, qos: int
) -> None:
    direct = Direct(server.url)
    await direct.open()
    room = f"{new_id()}/"
    replies: dict[str, str] = {}

    async def reply(cmd: str) -> str:
        def look() -> bool:
            replies.update({m["cmd"]: m["status"] for m in direct.messages if m["t"] == "$reply"})
            return cmd in replies

        await until(look, f"the reply to {cmd}")
        return replies[cmd]

    direct.publish(f"{room}sys/join", {"cmd": "join0", "create": True}, qos=qos)
    assert await reply("join0") == "ok"
    for i in range(1, 51):
        direct.publish(f"{room}sys/leave", {"cmd": f"leave{i}"}, qos=qos)
        direct.publish(f"{room}sys/join", {"cmd": f"join{i}"}, qos=qos)
        assert await reply(f"join{i}") == "ok"
        direct.publish(f"{room}cmd/add", {"cmd": f"add{i}", "d": {"amount": 1}}, qos=qos)
        assert await reply(f"add{i}") == "ok"
    direct.connection.close()


@pytest.mark.parametrize("qos", [0, 1, 2])
async def test_a_connection_that_stands_still_takes_so_many_messages_and_no_more_and_sends_all_it_took(
    server: LiveServer, qos: int
) -> None:
    async with Network.open(server.port) as network:
        direct = Direct(network.url)
        await direct.open()
        network.stand_still()
        large: dict[str, object] = {"cmd": "c", "pad": "x" * 30_000}

        def publish(limit: int, body: dict[str, object] = large) -> bool:
            return direct.publish("x/sys/leave", body, qos=qos, limit=limit)

        # The network's own buffers take some of them, at QoS 0 for good, and they can grow for a while.
        taken = refused = 0
        while refused < 2 and taken < 2000:
            if publish(100):
                taken += 1
                refused = 0
                await asyncio.sleep(0)
            else:
                refused += 1
                await asyncio.sleep(0.3)
        assert 100 <= taken < 2000
        # Those with a higher limit still have places.
        assert publish(200)

        # It takes one with a limit of 1 only when nothing of the others waits any more.
        network.go_on()
        await until(lambda: publish(1, {"cmd": "last"}), "every message to leave")
        await direct.connection.probe()
        await until(lambda: any(m["cmd"] == "last" for m in direct.messages), "the answer to the last one")
        assert direct.closed == []
        assert network.opened == 1
        direct.connection.close()


async def test_an_app_that_sends_faster_than_the_network_is_told_so(server: LiveServer) -> None:
    async with Network.open(server.port) as network, connected(network.url) as client:
        room = await client.join("counter", new_id(), create=True)
        network.stand_still()

        def flood() -> None:
            for _ in range(5000):
                # Not one that comes back to this client: the server closes a connection for which too much waits.
                room.send("say-to-others", {"text": "x" * 10_000})

        with pytest.raises(NotSentError):
            flood()
        # The client's own messages, the answer to resume() say, still have places.
        client.resume()
        network.go_on()
        await asyncio.sleep(1)
        assert client.state is ClientState.CONNECTED
        assert network.opened == 1


async def test_messages_are_sent_in_order_and_large_ones_arrive_whole(server: LiveServer) -> None:
    async with connected(server.url) as client:
        room = await client.join("counter", new_id(), create=True)
        said: list[str] = []
        room.on("said", lambda data, _: said.append(data["text"]))
        for number in range(500):
            room.send("say", {"text": str(number)})
            # The server drops commands of a client that has too many under way.
            if number % 20 == 0:
                await room.request("typing")
        await until(lambda: len(said) == 500, "every message")
        assert said == [str(number) for number in range(500)]

        large = "abcdefgh" * 5000
        await room.request("say", {"text": large})
        await until(lambda: len(said) == 501, "the large one")
        assert said[-1] == large


@pytest.fixture(scope="module")
def certificate(tmp_path_factory: pytest.TempPathFactory) -> Certificate:
    return Certificate(tmp_path_factory.mktemp("certificate"))


async def test_connects_over_TLS_to_a_host_whose_certificate_is_trusted(
    server: LiveServer, certificate: Certificate
) -> None:
    async with Network.open(server.port, certificate.of_server()) as network:
        url = f"wss://localhost:{network.port}/mqtt"
        async with connected(url, ssl=certificate.trusted()) as client:
            room = await client.join("counter", new_id(), create=True)
            said: list[str] = []
            room.on("said", lambda data, _: said.append(data["text"]))
            assert await add(room, 2) == 2
            # More than one TLS record each, and several at once.
            texts = [str(i) * 30_000 for i in range(5)]
            await asyncio.gather(*(room.request("say", {"text": text}) for text in texts))
            await until(lambda: len(said) == 5, "the large ones")
            assert sorted(said) == texts


async def test_refuses_a_certificate_that_nobody_it_trusts_has_signed(
    server: LiveServer, certificate: Certificate
) -> None:
    async with Network.open(server.port, certificate.of_server()) as network:
        with pytest.raises(ConnectError, match="certificate"):
            await GrainWireClient.connect(f"wss://localhost:{network.port}/mqtt")


async def test_refuses_a_trusted_certificate_that_is_for_another_host(
    server: LiveServer, certificate: Certificate
) -> None:
    async with Network.open(server.port, certificate.of_server()) as network:
        with pytest.raises(ConnectError, match="certificate"):
            await GrainWireClient.connect(f"wss://127.0.0.1:{network.port}/mqtt", ssl=certificate.trusted())
