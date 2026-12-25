"""A gateway the test scripts, in time the test controls."""

import asyncio
import json
import selectors
from collections.abc import Callable, Coroutine
from dataclasses import dataclass, field
from typing import Any, TypeVar

from grainwire import ClientState, ConnectError, EventMeta, GrainWireClient, Room, SnapshotInfo, UserChannel
from grainwire._core import ClientCore
from grainwire._settings import Settings
from grainwire._transport import Accepted, TransportRequest

T = TypeVar("T")
Json = dict[str, Any]

ROOM = "counter/r1"
"""The room of most tests here."""

JOINED: Json = {"status": "ok", "code": "joined"}
IN_SYNC: Json = {"status": "ok", "code": "in-sync"}
RESYNCED: Json = {"status": "ok", "code": "resynced"}
UNAVAILABLE: Json = {"status": "error", "code": "unavailable"}
NOT_JOINED: Json = {"status": "error", "code": "not-joined"}


def ok(data: Any = None) -> Json:
    return {"status": "ok", "d": data}


def snapshot(at: int = 0, value: int = 0, *, se: str = "e1", h: int | None = None, after: int | None = None,
             missed: list[tuple[int, int]] | None = None, gap: bool = False, room: str = ROOM) -> Json:  # fmt: skip
    """A snapshot of the room. ``missed`` has the history position and the value of each event of its catch-up."""
    message: Json = {"t": "$snapshot", "room": room, "ri": "i1", "se": se, "at": at, "d": {"value": value}}
    message |= {"members": [], "you": {"player": "alice", "status": "online"}}
    if h is not None:
        message["h"] = h
    if after is not None:
        message["after"] = after
    if missed is not None:
        message["missed"] = [{"t": "changed", "h": h, "d": {"value": value}} for h, value in missed]
    if gap:
        message["gap"] = True
    return message


def changed(seq: int, value: int, *, se: str = "e1", h: int | None = None) -> Json:
    message: Json = {"t": "changed", "room": ROOM, "ri": "i1", "se": se, "seq": seq, "d": {"value": value}}
    return message if h is None else message | {"h": h}


def sized(message: Json, size: int) -> Json:
    """The message with something in it that the client ignores, so that it has ``size`` bytes."""
    return message | {"pad": "x" * (size - len(json.dumps(message | {"pad": ""})))}


class _VirtualSelector(selectors.SelectSelector):
    """Does not wait: lets the time pass instead."""

    def __init__(self) -> None:
        super().__init__()
        self.elapsed = 0.0

    def select(self, timeout: float | None = None) -> list[tuple[selectors.SelectorKey, int]]:
        if timeout is None:
            raise RuntimeError("The test waits for something that will never come.")
        self.elapsed += max(timeout, 0)
        return super().select(0)


class VirtualLoop(asyncio.SelectorEventLoop):
    """An event loop on which time passes at once when nothing is left to do before the next timer."""

    def __init__(self) -> None:
        self._time = _VirtualSelector()
        super().__init__(self._time)

    def time(self) -> float:
        return self._time.elapsed

    @property
    def is_busy(self) -> bool:
        return bool(self._ready)  # type: ignore[attr-defined]

    @property
    def timers(self) -> int:
        return sum(not timer.cancelled() for timer in self._scheduled)  # type: ignore[attr-defined]


@dataclass
class Published:
    """What the client has published."""

    topic: str
    body: Json
    qos: int
    at: int

    @property
    def cmd(self) -> str:
        cmd: str = self.body["cmd"]
        return cmd

    @property
    def room(self) -> str:
        return "/".join(self.topic.split("/")[1:3])


@dataclass
class ScriptedConnection:
    """A connection the client asked for. The test decides what comes of it."""

    gateway: "ScriptedGateway"
    request: TransportRequest
    at: int
    """When the client asked for it."""
    opened: asyncio.Future[Accepted] = field(default_factory=lambda: asyncio.get_running_loop().create_future())
    subscribed: list[tuple[str, int]] = field(default_factory=list)
    probes: int = 0
    username: str | None = None
    password: str | None = None
    closed_by_client: bool = False

    async def accept(self, *, user_channel: bool = False, versions: tuple[str, ...] = (), maximum_qos: int = 2) -> None:
        """The server accepts the connection. It names each of ``versions`` as its protocol version, in a property of
        its own."""
        properties = [("gw-player", "alice"), *(("gw-protocol", version) for version in versions)]
        if user_channel:
            properties.append(("gw-user-channel", "1"))
        self.opened.set_result(Accepted(tuple(properties), maximum_qos))
        await self.gateway.settle()

    async def refuse(self, error: ConnectError) -> None:
        self.opened.set_exception(error)
        await self.gateway.settle()

    async def end(self, reason_code: int | None = None) -> None:
        """The connection ends, as the server's DISCONNECT says when it has a reason code."""
        self.request.on_closed(reason_code)
        await self.gateway.settle()

    # What the client calls

    async def open(self, username: str, password: str | None) -> Accepted:
        self.username = username
        self.password = password
        return await self.opened

    async def subscribe(self, topic: str, qos: int) -> None:
        self.subscribed.append((topic, qos))

    def publish(
        self, topic: str, payload: bytes, qos: int, limit: int, is_late: Callable[[], bool] | None = None
    ) -> bool:
        if self.gateway.unsent >= limit:
            return False
        self.gateway.published.append(Published(topic, json.loads(payload), qos, self.gateway.now()))
        return True

    async def probe(self) -> None:
        self.probes += 1
        if not self.gateway.answers_probes:
            await asyncio.get_running_loop().create_future()

    def close(self) -> None:
        self.closed_by_client = True


class ScriptedGateway:
    """Records what the client does, and the test decides what comes back."""

    def __init__(self) -> None:
        self.connections: list[ScriptedConnection] = []
        self.published: list[Published] = []
        self.answers_probes = True
        self.unsent = 0
        """How many messages wait for the network."""
        self.cores: list[ClientCore] = []
        # How long the computer has slept: the client's clock goes on then, and its timers do not.
        self._asleep = 0

    def now(self) -> int:
        """What the client's clock says."""
        return round(asyncio.get_running_loop().time() * 1000) + self._asleep

    @property
    def connection(self) -> ScriptedConnection:
        return self.connections[-1]

    def _open(self, request: TransportRequest) -> ScriptedConnection:
        connection = ScriptedConnection(self, request, self.now())
        self.connections.append(connection)
        return connection

    # Clients

    async def connecting(
        self, on_user_channel: Callable[[UserChannel], object] | None = None, **settings: Any
    ) -> asyncio.Task[GrainWireClient]:
        """Starts to connect. The random spread of the back-off is in its middle: every wait is exactly the delay."""
        core = ClientCore(
            Settings(url="ws://gateway.test/mqtt", client_id="c1", **settings), self._open, self.now, lambda: 0.5
        )
        self.cores.append(core)
        client = GrainWireClient(core)

        async def connect() -> GrainWireClient:
            await client._start(on_user_channel)
            return client

        return await self.start(connect())

    async def connected(self, *, maximum_qos: int = 2, **settings: Any) -> GrainWireClient:
        connecting = await self.connecting(**settings)
        await self.connection.accept(maximum_qos=maximum_qos)
        return connecting.result()

    async def joined(self, first: Json | None = None, **settings: Any) -> tuple[GrainWireClient, Room]:
        """A client that has joined the room and has its first snapshot."""
        client = await self.connected(**settings)
        return client, await self.join(client, first)

    async def join(self, client: GrainWireClient, first: Json | None = None) -> Room:
        joins = len(self.sent("sys/join"))
        joining = await self.start(client.join("counter", "r1"))
        await self.deliver(first or snapshot())
        await self.reply(await self.until_sent("sys/join", joins + 1), JOINED)
        return joining.result()

    async def reconnected(self, **accepted: Any) -> None:
        """The connection drops and the next one is accepted. The client then joins its rooms again."""
        before = len(self.connections)
        await self.connection.end()
        await self.wait(1000)
        assert len(self.connections) == before + 1, "the client reconnects within a second"
        await self.connection.accept(**accepted)

    async def start(self, work: Coroutine[Any, Any, T]) -> asyncio.Task[T]:
        """Lets the app make a call, and the client do what it does at once."""
        task = asyncio.get_running_loop().create_task(work)
        task.add_done_callback(lambda task: task.cancelled() or task.exception())
        await self.settle()
        return task

    # Messages

    def sent(self, path: str) -> list[Published]:
        """What the client has published to topics ending in ``path``, oldest first."""
        return [published for published in self.published if published.topic.endswith(f"/{path}")]

    async def until_sent(self, path: str, count: int) -> Published:
        """Lets time pass until the client has published ``count`` messages to ``path``."""
        started = self.now()
        while len(self.sent(path)) < count:
            assert self.now() - started < 20_000, f"the client publishes {path} number {count} within 20 s"
            await self.wait(10)
        return self.sent(path)[count - 1]

    async def deliver(self, *messages: Json) -> None:
        for message in messages:
            self.connection.request.on_message(json.dumps(message).encode())
        await self.settle()

    async def reply(self, to: Published, answer: Json) -> None:
        await self.deliver({"t": "$reply", "room": to.room, "cmd": to.cmd, **answer})

    # Time

    async def settle(self) -> None:
        """Runs everything that is ready to run."""
        loop = asyncio.get_running_loop()
        assert isinstance(loop, VirtualLoop)
        await asyncio.sleep(0)
        while loop.is_busy:  # noqa: ASYNC110
            await asyncio.sleep(0)

    async def wait(self, milliseconds: int) -> None:
        await asyncio.sleep(milliseconds / 1000)
        await self.settle()

    def sleep(self, milliseconds: int) -> None:
        """The computer sleeps: the clock goes on, the timers do not."""
        self._asleep += milliseconds

    def finish(self) -> None:
        for core in self.cores:
            core.close()
            assert core.state is ClientState.DISCONNECTED
        loop = asyncio.get_running_loop()
        assert isinstance(loop, VirtualLoop)
        assert loop.timers == 0, "a closed client leaves no timer behind"


def watch(room: Room) -> list[str]:
    """Records what a room shows the app: "S5" is a snapshot with value 5, "E6#2" an event with sequence number 2,
    "E6h9r" a replayed one at history position 9, and "S5!" a snapshot that tells of a gap."""
    seen: list[str] = []

    def on_snapshot(view: Any, info: SnapshotInfo) -> None:
        seen.append(f"S{view['value']}{'!' if info.history_gap else ''}")

    def on_changed(data: Any, meta: EventMeta) -> None:
        position = "" if meta.history_position is None else f"h{meta.history_position}"
        seen.append(f"E{data['value']}{position}r" if meta.replayed else f"E{data['value']}#{meta.seq}{position}")

    room.on_snapshot(on_snapshot)
    room.on("changed", on_changed)
    return seen
