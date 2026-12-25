"""How MQTT's packets are written and read, and what the connection makes of a server that a test scripts."""

import asyncio
import random
from collections.abc import AsyncIterator, Awaitable, Callable
from contextlib import asynccontextmanager

import pytest
from waiting import until
from websockets.asyncio.server import ServerConnection, serve

from grainwire import ConnectError
from grainwire import _mqtt as mqtt
from grainwire._connection import MqttConnection
from grainwire._transport import Accepted, TransportRequest

MAX_PACKET = 268_435_460

# Packets


def test_a_packets_size_takes_as_many_bytes_as_it_needs() -> None:
    for size, header in [
        (127, b"\x30\x7f"),
        (128, b"\x30\x80\x01"),
        (16_383, b"\x30\xff\x7f"),
        (16_384, b"\x30\x80\x80\x01"),
        (2_097_152, b"\x30\x80\x80\x80\x01"),
    ]:
        packet = mqtt.publish_packet("a", bytes(size - 4), 0, 0)
        assert packet[: len(header)] == header
        [(first, body)] = mqtt.PacketReader(MAX_PACKET).read(packet)
        assert len(body) == size
        assert mqtt.read_publish(first, body) == (0, 0, bytes(size - 4))


def test_the_packets_of_a_client_are_what_the_specification_says() -> None:
    assert mqtt.connect_packet("id", "alice", "ü", 60, 0x01020304) == (
        b"\x10\x1f\x00\x04MQTT\x05\xc2\x00\x3c\x05\x27\x01\x02\x03\x04\x00\x02id\x00\x05alice\x00\x02\xc3\xbc"
    )
    assert mqtt.connect_packet("id", "", None, 60, 4096) == (
        b"\x10\x16\x00\x04MQTT\x05\x82\x00\x3c\x05\x27\x00\x00\x10\x00\x00\x02id\x00\x00"
    )
    assert mqtt.subscribe_packet(258, "a/b", 2) == b"\x82\x09\x01\x02\x00\x00\x03a/b\x02"
    assert mqtt.publish_packet("a", b"xy", 0, 0) == b"\x30\x06\x00\x01a\x00xy"
    assert mqtt.publish_packet("a", b"xy", 1, 7) == b"\x32\x08\x00\x01a\x00\x07\x00xy"
    assert mqtt.publish_packet("a", b"xy", 2, 7) == b"\x34\x08\x00\x01a\x00\x07\x00xy"
    assert mqtt.acknowledgement(mqtt.PUBACK, 7) == b"\x40\x02\x00\x07"
    assert mqtt.acknowledgement(mqtt.PUBREL, 7) == b"\x62\x02\x00\x07"
    with pytest.raises(ValueError, match="too long"):
        mqtt.connect_packet("id", "a" * 65_536, None, 60, 4096)


def test_packets_are_found_however_they_are_cut() -> None:
    packets = [mqtt.publish_packet("t", bytes([i]) * size, 1, i) for i, size in enumerate([0, 5, 200, 20_000, 1], 1)]
    data = b"".join(packets)
    cuts = random.Random(1)
    for _ in range(200):
        reader = mqtt.PacketReader(MAX_PACKET)
        found: list[bytes] = []
        start = 0
        while start < len(data):
            end = start + cuts.choice([1, 2, 3, 100, 5000, 30_000])
            found += [mqtt.read_publish(first, body)[2] for first, body in reader.read(data[start:end])]
            start = end
        assert found == [bytes([i]) * size for i, size in enumerate([0, 5, 200, 20_000, 1], 1)]


def test_C42_a_packet_larger_than_the_client_accepts_is_an_error_before_it_is_there() -> None:
    largest = mqtt.publish_packet("t", bytes(4096 - 3 - 4), 0, 0)
    assert len(largest) == 4096
    [(first, body)] = mqtt.PacketReader(4096).read(largest)
    assert len(mqtt.read_publish(first, body)[2]) == 4096 - 3 - 4
    larger = mqtt.publish_packet("t", bytes(4096 - 3 - 3), 0, 0)
    for start in [larger, larger[:3], b"\x20\xff\xff\xff\x7f"]:
        with pytest.raises(mqtt.MalformedPacketError):
            list(mqtt.PacketReader(4096).read(start))
    reader = mqtt.PacketReader(4096)
    assert list(reader.read(larger[:2])) == []
    with pytest.raises(mqtt.MalformedPacketError):
        list(reader.read(larger[2:3]))


PROPERTIES = (
    b"\x24\x01"  # maximum QoS
    b"\x21\x00\x14"  # receive maximum
    b"\x27\x00\x01\x00\x00"  # maximum packet size
    b"\x0b\x80\x01"  # subscription identifier
    b"\x12\x00\x02id"  # assigned client identifier
    b"\x16\x00\x01\xff"  # authentication data
    b"\x26\x00\x01a\x00\x01b"
    b"\x26\x00\x01a\x00\x00"
    b"\x1f\x00\x03why"
)


def test_the_properties_of_a_servers_answer_are_read_and_unknown_ones_are_an_error() -> None:
    answer = mqtt.read_answer(b"\x00\x87" + bytes([len(PROPERTIES)]) + PROPERTIES, is_connack=True)
    assert answer.code == 0x87
    assert answer.number(mqtt.MAXIMUM_QOS, 2) == 1
    assert answer.number(mqtt.RECEIVE_MAXIMUM, 0) == 20
    assert answer.number(mqtt.SERVER_KEEP_ALIVE, 60) == 60
    assert answer.user_properties == (("a", "b"), ("a", ""))
    assert answer.reason == "why (0x87)"
    assert mqtt.Answer(0x87).reason == "not authorized (0x87)"
    assert mqtt.Answer(0x9A).reason == "0x9A"
    assert mqtt.read_answer(b"", is_connack=False) == mqtt.Answer(0)
    assert mqtt.read_answer(b"\xa0", is_connack=False) == mqtt.Answer(0xA0)
    with pytest.raises(mqtt.MalformedPacketError):
        mqtt.read_answer(b"\x00\x00\x02\x7e\x01", is_connack=True)


def test_a_packet_that_ends_too_early_is_malformed_and_nothing_worse() -> None:
    connack = b"\x00\x00" + bytes([len(PROPERTIES)]) + PROPERTIES
    for end in [0, 1, *range(3, len(connack))]:
        with pytest.raises(mqtt.MalformedPacketError):
            mqtt.read_answer(connack[:end], is_connack=True)
    publish = b"\x00\x01a\x00\x07\x02\x01\x00payload"
    for end in range(8):
        with pytest.raises(mqtt.MalformedPacketError):
            mqtt.read_publish(0x32, publish[:end])
    assert mqtt.read_publish(0x32, publish) == (1, 7, b"payload")
    for end in range(2):
        with pytest.raises(mqtt.MalformedPacketError):
            mqtt.read_acknowledgement(b"\x00\x07"[:end])
    with pytest.raises(mqtt.MalformedPacketError):
        mqtt.read_suback(b"\x00\x01\x00")
    with pytest.raises(mqtt.MalformedPacketError):
        list(mqtt.PacketReader(MAX_PACKET).read(b"\x30\xff\xff\xff\xff\x01"))


# A connection

CONNACK = b"\x20\x03\x00\x00\x00"


class Server:
    """The server's side of one connection."""

    def __init__(self, socket: ServerConnection) -> None:
        self._socket = socket
        self._reader = mqtt.PacketReader(MAX_PACKET)
        self._packets: list[tuple[int, bytes]] = []

    async def next(self, type: int) -> bytes:
        """The body of the next packet, which is of this type."""
        async with asyncio.timeout(5):
            while not self._packets:
                message = await self._socket.recv()
                assert isinstance(message, bytes)
                self._packets += self._reader.read(message)
        first, body = self._packets.pop(0)
        assert first & 0xF0 == type
        return body

    async def nothing_comes(self) -> None:
        with pytest.raises(TimeoutError):
            async with asyncio.timeout(0.1):
                self._packets += self._reader.read(await self._socket.recv(decode=False))
        assert self._packets == []

    async def send(self, *packets: bytes) -> None:
        await self._socket.send(b"".join(packets))

    def stand_still(self) -> None:
        self._socket.transport.pause_reading()

    def go_on(self) -> None:
        self._socket.transport.resume_reading()

    async def send_text(self) -> None:
        await self._socket.send("text")


class Client:
    def __init__(self, port: int) -> None:
        self.messages: list[bytes] = []
        self.closed: list[int | None] = []
        self.connection = MqttConnection(
            TransportRequest(
                f"ws://127.0.0.1:{port}", "id", 60, MAX_PACKET, None, self.messages.append, self.closed.append
            )
        )

    async def open(self) -> Accepted:
        return await self.connection.open("alice", None)

    def publish(
        self, *payloads: bytes, qos: int, limit: int = 1000, is_late: Callable[[], bool] | None = None
    ) -> list[bool]:
        return [self.connection.publish("t", payload, qos, limit, is_late) for payload in payloads]


@asynccontextmanager
async def scripted(script: Callable[[Server], Awaitable[None]]) -> AsyncIterator[Client]:
    """A client, and a server that does what the script says and then waits for the client to go."""
    failures: list[BaseException] = []

    async def handle(socket: ServerConnection) -> None:
        try:
            await script(Server(socket))
        except BaseException as failure:
            failures.append(failure)
            raise
        await socket.wait_closed()

    async with serve(handle, "127.0.0.1", 0, max_size=None) as server:
        client = Client(next(iter(server.sockets)).getsockname()[1])
        try:
            yield client
        finally:
            client.connection.close()
    if failures:
        raise failures[0]


async def test_a_refusal_says_why() -> None:
    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(b"\x20\x09\x00\x87\x06\x1f\x00\x03why")

    async with scripted(script) as client:
        with pytest.raises(ConnectError, match=r"why \(0x87\)") as refused:
            await client.open()
        assert refused.value.reason_code == 0x87
        assert client.closed == []


@pytest.mark.parametrize("what", ["a text", "not a packet", "a packet cut short"])
async def test_what_is_not_MQTT_ends_the_connection(what: str) -> None:
    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK)
        if what == "a text":
            await server.send_text()
            await server.send(b"\x30\x05\x00\x01a\x00x")
        else:
            await server.send(b"\x30\xff\xff\xff\xff" if what == "not a packet" else b"\x30\x02\x00\x09")

    async with scripted(script) as client:
        await client.open()
        await until(lambda: client.closed, "the end")
        assert client.closed == [None]
        assert client.messages == []


async def test_no_more_messages_are_on_their_way_than_the_server_allows() -> None:
    done = asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(b"\x20\x06\x00\x00\x03\x21\x00\x02")  # two at the same time
        first, second = await server.next(mqtt.PUBLISH), await server.next(mqtt.PUBLISH)
        assert (first[-1:], second[-1:]) == (b"a", b"b")
        await server.nothing_comes()
        await server.send(mqtt.acknowledgement(mqtt.PUBACK, int.from_bytes(first[3:5])))
        third = await server.next(mqtt.PUBLISH)
        assert third[-1:] == b"c"
        await server.nothing_comes()
        done.set()

    async with scripted(script) as client:
        await client.open()
        assert client.publish(b"a", b"b", b"c", b"d", b"e", qos=1, limit=4) == [True] * 4 + [False]
        async with asyncio.timeout(5):
            await done.wait()


async def test_C35_a_message_whose_time_is_up_before_the_server_takes_another_one_is_not_sent() -> None:
    acknowledge, done, time_is_up = asyncio.Event(), asyncio.Event(), asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(b"\x20\x06\x00\x00\x03\x21\x00\x01")  # one at a time
        first = await server.next(mqtt.PUBLISH)
        await acknowledge.wait()
        await server.send(mqtt.acknowledgement(mqtt.PUBACK, int.from_bytes(first[3:5])))
        assert (await server.next(mqtt.PUBLISH))[-1:] == b"d"
        done.set()

    async with scripted(script) as client:
        await client.open()
        client.publish(b"a", b"b", b"c", qos=1, is_late=time_is_up.is_set)
        client.publish(b"d", qos=1)
        await asyncio.sleep(0.05)
        time_is_up.set()
        acknowledge.set()
        async with asyncio.timeout(5):
            await done.wait()


@pytest.mark.parametrize("qos", [0, 1])
async def test_C35_a_message_whose_time_is_up_before_the_network_takes_it_is_not_sent(qos: int) -> None:
    read_on, done, time_is_up = asyncio.Event(), asyncio.Event(), asyncio.Event()
    large = 0

    async def script(server: Server) -> None:
        await server.next(0x10)
        server.stand_still()
        await server.send(b"\x20\x06\x00\x00\x03\x21\x00\x04")  # four at the same time
        await read_on.wait()
        server.go_on()
        for _ in range(large):
            assert len(await server.next(mqtt.PUBLISH)) > 20_000_000
        # The two that were late have left their places to these.
        for last in b"def":
            assert (await server.next(mqtt.PUBLISH))[-1] == last
        done.set()

    async with scripted(script) as client:
        await client.open()
        # Windows can take a message of any size at once, but then no other.
        while client.publish(bytes(20_000_000), qos=0, limit=1) == [True]:
            large += 1
            await asyncio.sleep(0.05)
        client.publish(b"b", b"c", qos=qos, is_late=time_is_up.is_set)
        client.publish(b"d", b"e", b"f", qos=qos)
        assert client.publish(b"g", qos=qos, limit=6) == [False]
        time_is_up.set()
        read_on.set()
        async with asyncio.timeout(10):
            await done.wait()
        await until(lambda: client.publish(b"h", qos=qos, limit=5) == [True], "the places are free")


async def test_a_message_at_QoS_2_is_over_when_the_server_has_completed_or_refused_it() -> None:
    done = asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(b"\x20\x06\x00\x00\x03\x21\x00\x01")  # one at a time
        first = await server.next(mqtt.PUBLISH)
        id = int.from_bytes(first[3:5])
        await server.send(mqtt.acknowledgement(mqtt.PUBREC, id))
        assert await server.next(mqtt.PUBREL) == first[3:5]
        await server.nothing_comes()
        await server.send(mqtt.acknowledgement(mqtt.PUBCOMP, id))
        second = await server.next(mqtt.PUBLISH)
        assert second[-1:] == b"b"
        await server.send(b"\x50\x03" + second[3:5] + b"\x87")
        assert (await server.next(mqtt.PUBLISH))[-1:] == b"c"
        done.set()

    async with scripted(script) as client:
        await client.open()
        client.publish(b"a", b"b", b"c", qos=2)
        async with asyncio.timeout(5):
            await done.wait()


async def test_messages_are_acknowledged_and_given_once() -> None:
    done = asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK, *(mqtt.publish_packet("t", bytes([97 + qos]), qos, 7) for qos in range(3)))
        assert await server.next(mqtt.PUBACK) == b"\x00\x07"
        assert await server.next(mqtt.PUBREC) == b"\x00\x07"
        await server.send(mqtt.acknowledgement(mqtt.PUBREL, 7))
        assert await server.next(mqtt.PUBCOMP) == b"\x00\x07"
        done.set()

    async with scripted(script) as client:
        await client.open()
        async with asyncio.timeout(5):
            await done.wait()
        assert client.messages == [b"a", b"b", b"c"]


async def test_a_server_that_sends_and_does_not_read_the_answers_loses_the_connection() -> None:
    read_all, is_stuck, more, over = asyncio.Event(), asyncio.Event(), asyncio.Event(), asyncio.Event()
    pubrel = mqtt.acknowledgement(mqtt.PUBREL, 7)

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK)
        # The answers that a server has read count no more.
        await server.send(pubrel * 20_000)
        for _ in range(20_000):
            await server.next(mqtt.PUBCOMP)
        server.stand_still()
        read_all.set()
        await is_stuck.wait()
        await server.send(pubrel * 90_000, mqtt.publish_packet("t", b"a", 0, 0))
        await more.wait()
        await server.send(pubrel * 20_000)
        await over.wait()
        server.go_on()

    async with scripted(script) as client:
        await client.open()
        async with asyncio.timeout(20):
            await read_all.wait()
        # Windows can take a message of any size at once, but then no other.
        await until(lambda: client.publish(bytes(20_000_000), qos=0, limit=1) == [False], "a network that is full")
        is_stuck.set()
        await until(lambda: client.messages, "the message behind the first ones")
        assert client.closed == []
        more.set()
        await until(lambda: client.closed, "the end")
        assert client.closed == [None]
        over.set()


async def test_the_keep_alive_is_the_servers_and_finds_a_server_that_does_not_answer() -> None:
    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(b"\x20\x06\x00\x00\x03\x13\x00\x01")  # one second
        for _ in range(2):
            async with asyncio.timeout(1):
                await server.next(0xC0)
            await server.send(b"\xd0\x00")
        await server.next(0xC0)

    async with scripted(script) as client:
        await client.open()
        started = asyncio.get_running_loop().time()
        await until(lambda: client.closed, "the end")
        assert client.closed == [None]
        assert 2.9 < asyncio.get_running_loop().time() - started < 4


async def test_closing_waits_until_the_network_has_taken_what_was_sent() -> None:
    done = asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK)
        await asyncio.sleep(0.3)
        assert len(await server.next(mqtt.PUBLISH)) > 20_000_000  # more than the buffers on the way hold
        await server.next(mqtt.DISCONNECT)
        done.set()

    async with scripted(script) as client:
        await client.open()
        client.publish(bytes(20_000_000), qos=0)
        client.connection.close()
        async with asyncio.timeout(5):
            await done.wait()


async def test_a_probe_waits_for_the_answer() -> None:
    answered = asyncio.Event()

    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK)
        await server.next(0xC0)
        await asyncio.sleep(0.2)
        answered.set()
        await server.send(b"\xd0\x00")

    async with scripted(script) as client:
        await client.open()
        await client.connection.probe()
        assert answered.is_set()


async def test_a_call_of_the_app_goes_on_before_the_next_packet_is_read() -> None:
    async def script(server: Server) -> None:
        await server.next(0x10)
        await server.send(CONNACK, *(mqtt.publish_packet("t", bytes([i]), 0, 0) for i in range(100)))

    async with scripted(script) as client:

        async def app() -> int:
            await client.open()
            return len(client.messages)

        assert await app() == 0
        await until(lambda: len(client.messages) == 100, "the messages")
