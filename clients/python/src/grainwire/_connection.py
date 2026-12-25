"""One MQTT connection over a WebSocket. This is the only file that names the WebSocket library."""

import asyncio
import contextlib
import ssl
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass
from typing import Any
from urllib.parse import urlsplit

from websockets.asyncio.client import ClientConnection, connect
from websockets.exceptions import WebSocketException
from websockets.typing import Subprotocol

from . import _mqtt as mqtt
from ._errors import ConnectError
from ._requests import settle
from ._transport import Accepted, TransportRequest

_GOODBYE = 1.0
"""How long the last bytes may take to leave when the connection is closed, in seconds."""

_WRITE = 32 * 1024
"""About how many bytes of packets that wait go out in one WebSocket message."""

_MORE_PACKETS = 1024 * 1024
"""How many bytes of other packets one WebSocket message may have beside the largest one."""

_NO_RECEIVE_MAXIMUM = 65_535

_MAX_UNSENT_ANSWERS = 100_000
"""The most answers to packets of the server that may wait for the network. A server that keeps to MQTT leaves at most
65,535 messages unanswered. One that sends more and reads nothing ends the connection, and does not fill the memory."""


@dataclass(eq=False, slots=True)
class _Message:
    """A message of the app that waits to be sent."""

    topic: str
    payload: bytes
    qos: int
    is_late: Callable[[], bool] | None
    packet_id: int = 0


class MqttConnection:
    def __init__(self, request: TransportRequest) -> None:
        self._request = request
        self._loop = asyncio.get_running_loop()
        self._running: asyncio.Task[None] | None = None
        # There from the moment the socket is, and the task that writes to it.
        self._socket: ClientConnection | None = None
        self._writing: asyncio.Task[None] | None = None
        self._goodbye: asyncio.Task[None] | None = None
        self._is_open = False
        self._is_closed = False
        self._accepted: asyncio.Future[Accepted] = self._loop.create_future()

        # The answers to subscribe requests, by packet id, and to pings, oldest first.
        self._subscribing: dict[int, asyncio.Future[int]] = {}
        self._pings: deque[asyncio.Future[None]] = deque()
        self._keep_alive = request.keep_alive
        self._keep_alive_timer: asyncio.TimerHandle | None = None
        self._keep_alive_ping: asyncio.Future[None] | None = None

        # Packets the network has not taken yet, each with the message it stands for, if any.
        self._outgoing: deque[tuple[bytes, _Message | None]] = deque()
        self._has_outgoing = asyncio.Event()
        # How many of them are messages at QoS 0, which are over once they are written.
        self._unwritten = 0
        # How many stand for no message. But for a few they are answers to packets of the server.
        self._unsent_answers = 0
        # Messages the server has not acknowledged, by packet id, and those that wait because it takes no more of them
        # at the same time.
        self._unacknowledged: set[int] = set()
        self._receive_maximum = _NO_RECEIVE_MAXIMUM
        self._waiting: deque[_Message] = deque()
        self._last_packet_id = 0

    # The client's calls

    async def open(self, username: str, password: str | None) -> Accepted:
        request = self._request
        self._put(mqtt.connect_packet(request.client_id, username, password, request.keep_alive, request.max_packet))
        self._running = self._loop.create_task(self._run())
        return await self._accepted

    async def subscribe(self, topic: str, qos: int) -> None:
        if self._is_closed:
            raise ConnectError("The connection ended.")
        packet_id = self._next_packet_id()
        answer: asyncio.Future[int] = self._loop.create_future()
        self._subscribing[packet_id] = answer
        self._put(mqtt.subscribe_packet(packet_id, topic, qos))
        code = await answer
        if code >= 0x80:
            raise ConnectError(f"The server refused the subscription to the inbox: {mqtt.Answer(code).reason}.", code)

    async def probe(self) -> None:
        if self._is_closed:
            raise ConnectError("The connection ended.")
        await self._ping()

    def publish(
        self, topic: str, payload: bytes, qos: int, limit: int, is_late: Callable[[], bool] | None = None
    ) -> bool:
        if self._unwritten + len(self._unacknowledged) + len(self._waiting) >= limit:
            return False
        if self._is_closed:
            return True  # the client hears of it in a moment
        message = _Message(topic, payload, qos, is_late)
        if qos and len(self._unacknowledged) >= self._receive_maximum:
            self._waiting.append(message)
        else:
            self._publish(message)
        return True

    def close(self) -> None:
        if self._is_closed:
            return
        self._put(mqtt.DISCONNECT_PACKET)
        self._end(ConnectError("The connection was closed."))
        if self._socket is not None and self._writing is not None:
            self._goodbye = self._loop.create_task(self._say_goodbye(self._socket, self._writing))
        elif self._running is not None:
            self._running.cancel()

    # The WebSocket

    async def _run(self) -> None:
        """Opens the socket, and reads it to its end."""
        try:
            socket = await self._connect()
        except (OSError, EOFError, ValueError, WebSocketException) as failure:
            error = ConnectError(f"The connection could not be made: {failure}")
            error.__cause__ = failure
            self._ended(error)
            return
        self._socket = socket
        self._writing = self._loop.create_task(self._write(socket))
        reason_code = None
        try:
            reason_code = await self._read(socket)
        finally:
            self._ended(ConnectError("The connection ended.", reason_code))

    async def _connect(self) -> ClientConnection:
        request = self._request
        options: dict[str, Any] = {}
        if urlsplit(request.url).scheme == "wss":
            options["ssl"] = request.ssl_context or ssl.create_default_context()
        # Without the library's own pings, time limits and compression: MQTT has its keep-alive, the client its connect
        # timeout, and the messages are small.
        return await connect(
            request.url,
            subprotocols=[Subprotocol("mqtt")],
            compression=None,
            open_timeout=None,
            ping_interval=None,
            close_timeout=_GOODBYE,
            max_size=request.max_packet + _MORE_PACKETS,
            **options,
        )

    async def _read(self, socket: ClientConnection) -> int | None:
        """Returns when the connection has ended, with the reason code if the server gave one."""
        reader = mqtt.PacketReader(self._request.max_packet)
        with contextlib.suppress(WebSocketException, mqtt.MalformedPacketError):
            async for message in socket:
                if isinstance(message, str):
                    return None  # not MQTT
                for first, body in reader.read(message):
                    if (reason_code := self._received(first, body)) is not None:
                        return reason_code
                    # A call of the app that this packet ended goes on before the next packet is read: an app that adds
                    # its handlers right after a join misses nothing. And the event loop's other work gets its turn.
                    await asyncio.sleep(0)
        return None

    async def _write(self, socket: ClientConnection) -> None:
        """Sends what waits, until the connection is closed and nothing waits any more."""
        outgoing = self._outgoing
        with contextlib.suppress(WebSocketException):
            while outgoing or not self._is_closed:
                if not outgoing:
                    self._has_outgoing.clear()
                    await self._has_outgoing.wait()
                    continue
                packets, size, unwritten = [], 0, 0
                while outgoing and size < _WRITE:
                    packet, message = outgoing.popleft()
                    if message is None:
                        self._unsent_answers -= 1
                    else:
                        unwritten += message.qos == 0
                        if message.is_late is not None and message.is_late():
                            self._acknowledged(message.packet_id)
                            continue
                    packets.append(packet)
                    size += len(packet)
                if packets:
                    await socket.send(b"".join(packets))
                self._unwritten -= unwritten
            await socket.close()

    def _put(self, packet: bytes, message: _Message | None = None) -> None:
        if self._is_closed:
            return
        self._outgoing.append((packet, message))
        if message is None:
            self._unsent_answers += 1
        elif message.qos == 0:
            self._unwritten += 1
        self._has_outgoing.set()

    async def _say_goodbye(self, socket: ClientConnection, writing: asyncio.Task[None]) -> None:
        """Lets what waits go out, the DISCONNECT last, and closes the socket."""
        try:
            await asyncio.wait([writing], timeout=_GOODBYE)
        finally:
            writing.cancel()
            socket.transport.abort()

    # What arrives

    def _received(self, first: int, body: bytes) -> int | None:
        """Handles one packet. Returns the reason code when the server ends the connection."""
        if self._unsent_answers > _MAX_UNSENT_ANSWERS:
            raise mqtt.MalformedPacketError("The server sends, and does not read the answers.")
        type = first & 0xF0
        if type == mqtt.PUBLISH:
            qos, packet_id, payload = mqtt.read_publish(first, body)
            if qos:
                self._put(mqtt.acknowledgement(mqtt.PUBACK if qos == 1 else mqtt.PUBREC, packet_id))
            # At QoS 2 too, and not only once the server has released it: a server sends nothing twice on the same
            # connection.
            if not self._is_closed:
                self._request.on_message(payload)
        elif type in (mqtt.PUBACK, mqtt.PUBCOMP):
            self._acknowledged(mqtt.read_acknowledgement(body)[0])
        elif type == mqtt.PUBREC:
            packet_id, code = mqtt.read_acknowledgement(body)
            if code < 0x80:
                self._put(mqtt.acknowledgement(mqtt.PUBREL, packet_id))
            else:
                self._acknowledged(packet_id)
        elif type == mqtt.PUBREL:
            self._put(mqtt.acknowledgement(mqtt.PUBCOMP, mqtt.read_acknowledgement(body)[0]))
        elif type == mqtt.PINGRESP:
            if self._pings:
                settle(self._pings.popleft(), None)
        elif type == mqtt.SUBACK:
            packet_id, code = mqtt.read_suback(body)
            if (answer := self._subscribing.pop(packet_id, None)) is not None:
                settle(answer, code)
        elif type == mqtt.CONNACK:
            self._connected(mqtt.read_answer(body, is_connack=True))
        elif type == mqtt.DISCONNECT:
            return mqtt.read_answer(body, is_connack=False).code
        return None

    def _connected(self, answer: mqtt.Answer) -> None:
        if self._accepted.done():
            return
        if answer.code >= 0x80:
            self._accepted.set_exception(
                ConnectError(f"The server refused the connection: {answer.reason}.", answer.code)
            )
            return
        self._is_open = True
        self._receive_maximum = answer.number(mqtt.RECEIVE_MAXIMUM, _NO_RECEIVE_MAXIMUM)
        self._keep_alive = answer.number(mqtt.SERVER_KEEP_ALIVE, self._keep_alive)
        self._stay_alive()
        self._accepted.set_result(Accepted(answer.user_properties, answer.number(mqtt.MAXIMUM_QOS, 2)))

    def _acknowledged(self, packet_id: int) -> None:
        """The server has a message, or it was left out: another one can go."""
        self._unacknowledged.discard(packet_id)
        if self._waiting and not self._is_closed and len(self._unacknowledged) < self._receive_maximum:
            self._publish(self._waiting.popleft())

    def _publish(self, message: _Message) -> None:
        if message.qos:
            message.packet_id = self._next_packet_id()
            self._unacknowledged.add(message.packet_id)
        self._put(mqtt.publish_packet(message.topic, message.payload, message.qos, message.packet_id), message)

    def _next_packet_id(self) -> int:
        while True:
            self._last_packet_id = self._last_packet_id % 65_535 + 1
            if self._last_packet_id not in self._unacknowledged and self._last_packet_id not in self._subscribing:
                return self._last_packet_id

    # The keep-alive

    def _ping(self) -> asyncio.Future[None]:
        answer: asyncio.Future[None] = self._loop.create_future()
        self._pings.append(answer)
        self._put(mqtt.PINGREQ_PACKET)
        return answer

    def _stay_alive(self) -> None:
        """Sends a ping well before the server would miss the client, and ends the connection when the one before had no
        answer. A server that asks for no keep-alive gets none."""
        if self._keep_alive_ping is not None and not self._keep_alive_ping.done():
            self._ended(ConnectError("The connection ended."))
        elif self._keep_alive:
            if self._keep_alive_timer is not None:
                self._keep_alive_ping = self._ping()
            self._keep_alive_timer = self._loop.call_later(self._keep_alive * 0.75, self._stay_alive)

    # The end

    def _ended(self, error: ConnectError) -> None:
        """The connection ended without the client closing it, or could not be made."""
        if self._is_closed:
            return
        self._end(error)
        if self._writing is not None:
            self._writing.cancel()
        if self._socket is not None:
            self._socket.transport.abort()
        if self._is_open:
            self._request.on_closed(error.reason_code)

    def _end(self, error: ConnectError) -> None:
        """Ends the calls that wait."""
        self._is_closed = True
        if self._keep_alive_timer is not None:
            self._keep_alive_timer.cancel()
        waiting: list[asyncio.Future[Any]] = [self._accepted, *self._subscribing.values(), *self._pings]
        for future in waiting:
            if not future.done():
                future.set_exception(error)
                future.exception()  # looked at: the caller may be gone
