"""What the app sees of a client."""

import ssl as _ssl
from collections.abc import Awaitable, Callable
from typing import Any

from ._connection import MqttConnection
from ._core import ClientCore
from ._handlers import Handler
from ._model import ClientState
from ._protocol import encode
from ._room import Remove, Room
from ._room_core import RoomCore
from ._settings import Settings, log_handler_error, milliseconds, new_id, patience, require_name
from ._user_channel import UserChannel


class GrainWireClient:
    """A client with a connection to a GrainWire gateway. Get one with ``await GrainWireClient.connect(...)``.

    Use it on the event loop it was made on. From another thread, go through ``asyncio.run_coroutine_threadsafe`` or
    ``loop.call_soon_threadsafe``. The client works until ``close()``, also when the app has let go of it; as a context
    manager (``async with``) it closes at the end of the block.
    """

    def __init__(self, core: ClientCore) -> None:
        """Not for the app: see ``connect()``."""
        self._core = core
        self._user = UserChannel(core.user_room)

    @classmethod
    async def connect(
        cls,
        url: str,
        *,
        token: Callable[[], str | Awaitable[str | None] | None] | None = None,
        username: str = "token",
        client_id: str | None = None,
        on_user_channel: Callable[[UserChannel], object] | None = None,
        ssl: _ssl.SSLContext | None = None,
        sync_interval: float = 15,
        gap_wait: float = 0.25,
        request_timeout: float = 15,
        retry_interval: float = 3,
        reconnect_delay: float = 0.5,
        max_reconnect_delay: float = 15,
        connect_timeout: float = 10,
        command_qos: int = 1,
        inbox_qos: int = 0,
        max_pending_handler_calls: int = 1000,
        max_incoming_message_bytes: int = 1_048_576,
        on_handler_error: Callable[[Exception], None] = log_handler_error,
    ) -> "GrainWireClient":
        """Connects to a gateway. The client then keeps the connection up: it reconnects by itself until ``close()``.

        All times are in seconds.

        :param url: The gateway's address, such as ``wss://example.com/mqtt``.
        :param token: Called for every attempt to connect, so that each one has a token that is still valid. A plain
            function or an ``async def``. What it raises fails the first connection, and makes a later one try again.
        :param username: The MQTT user name. What it means is up to the server's authenticator.
        :param client_id: The MQTT client id. A random one when it is None.
        :param on_user_channel: Adds the handlers of the user channel before the first connection, so that they miss
            nothing.
        :param ssl: How a ``wss://`` address is trusted; ``ssl.create_default_context()`` when it is None.
        :param sync_interval: A room that has been silent this long is checked against the server.
        :param gap_wait: How long to wait for a missing event before asking for a snapshot.
        :param request_timeout: How long a request waits for a reply before it fails with an ``OutcomeUnknownError``;
            300 at most, since it is sent again until then, and the server remembers a command for 10 minutes only.
        :param retry_interval: How often a request without a reply is sent again, with the same command id.
        :param reconnect_delay: The wait before the first try to reconnect. It doubles with every try, up to
            ``max_reconnect_delay``, and starts again once a connection has lasted as long as ``max_reconnect_delay``,
            or when the server closed it because its token expired.
        :param max_reconnect_delay: The longest wait between two tries to reconnect.
        :param connect_timeout: How long one attempt to connect may take, the token provider included.
        :param command_qos: The MQTT quality of service requests are published with, 1 or 2. A level holds inside one
            connection only: a higher one costs more packets and adds no guarantee across reconnects, which come from
            command ids and sequence numbers.
        :param inbox_qos: The highest MQTT quality of service the server may deliver at, 0 to 2. See ``command_qos``.
        :param max_pending_handler_calls: How many handler calls may wait for the app. Once this many wait, a room skips
            ahead: it calls no handlers for its events until the app has caught up, and then carries on from a fresh
            snapshot, as after a reconnect. Events the room keeps are not lost: they are replayed before that snapshot.
        :param max_incoming_message_bytes: The largest MQTT packet the client accepts, which bounds the largest
            snapshot, event or reply: 1 MiB by default, from 4,096 to 268,435,460 bytes. The server is told the limit. A
            larger packet ends the connection, and the client reconnects. The messages that wait for a slow app have 16
            times as many bytes at most, and so have the events of a room that wait for a missing one.
        :param on_handler_error: Called when a handler raises. The client carries on with the next handler. Unless the
            app sets this, the error goes to the logger ``grainwire``.
        :raises ConnectError: The connection cannot be made.
        :raises ValueError: The address or an option is not one the client takes.
        """
        settings = Settings(
            url=url,
            token=token,
            username=username,
            client_id=new_id() if client_id is None else client_id,
            ssl_context=ssl,
            sync_interval=milliseconds(sync_interval, "sync_interval"),
            gap_wait=milliseconds(gap_wait, "gap_wait"),
            request_timeout=patience(request_timeout, "request_timeout"),
            retry_interval=milliseconds(retry_interval, "retry_interval"),
            reconnect_delay=milliseconds(reconnect_delay, "reconnect_delay"),
            max_reconnect_delay=milliseconds(max_reconnect_delay, "max_reconnect_delay"),
            connect_timeout=milliseconds(connect_timeout, "connect_timeout"),
            command_qos=command_qos,
            inbox_qos=inbox_qos,
            max_pending_handler_calls=max_pending_handler_calls,
            max_incoming_message_bytes=max_incoming_message_bytes,
            on_handler_error=on_handler_error,
        )
        client = cls(ClientCore(settings, MqttConnection))
        await client._start(on_user_channel)
        return client

    async def _start(self, on_user_channel: Callable[[UserChannel], object] | None) -> None:
        if on_user_channel is not None:
            on_user_channel(self._user)
        await self._core.start()

    async def __aenter__(self) -> "GrainWireClient":
        return self

    async def __aexit__(self, *_: object) -> None:
        self.close()

    def __repr__(self) -> str:
        return f"<GrainWireClient {self.client_id} ({self.state})>"

    @property
    def client_id(self) -> str:
        """The MQTT client id."""
        return self._core.settings.client_id

    @property
    def state(self) -> ClientState:
        """Whether the client has a connection."""
        return self._core.state

    @property
    def player_id(self) -> str | None:
        """The player id the server took from the credentials."""
        return self._core.player_id

    @property
    def user(self) -> UserChannel | None:
        """This user's channel: notices the server sends the user outside any room. None when the server of the current
        connection does not offer one; the channel and its handlers stay, and come back with a connection to a server
        that offers it. The client joins it as part of every such connection. Handlers added here miss the notices of
        the first join; add them in ``on_user_channel`` of ``connect()`` to get those too."""
        return self._user if self._core.user_channel_offered else None

    def on_state_change(self, handler: Callable[[ClientState], Awaitable[object] | object]) -> Remove:
        """Calls ``handler(state)`` whenever ``state`` changes."""
        added = Handler(handler)
        self._core.state_handlers.append(added)

        def remove() -> None:
            added.removed = True
            if added in self._core.state_handlers:
                self._core.state_handlers.remove(added)

        return remove

    async def join(
        self,
        type: str,
        id: str,
        *,
        create: bool = False,
        options: Any = None,
        data: Any = None,
        handlers: Callable[[Room], object] | None = None,
    ) -> Room:
        """Joins a room, and creates it when ``create`` is set and it does not exist. Returns once the first snapshot
        has been processed, so the room has its ``view``, ``members`` and ``you``. Joining a room this client is already
        in returns the same room. Calls for the same room at the same time share one join: it is made with the arguments
        of the first.

        :param type: The room's type, as in ``[RoomType("chess")]`` on the server.
        :param id: The room's id among the rooms of its type.
        :param create: Create the room when it does not exist.
        :param options: The room's settings, used only when the room is created.
        :param data: What the app sends with the join, such as a role or an invite code. It is sent again when the
            client joins again after a reconnect.
        :param handlers: Called with the room before the join is sent, to add its handlers. For an app that waits for
            something else before it could add them to the room this returns: handlers that are added right after the
            join miss nothing, and later ones miss the events that arrive in between.
        :raises RejectedError: The room refuses.
        :raises RoomError: The room cannot be joined.
        :raises OutcomeUnknownError: No reply arrived in time, or no snapshot followed it: the player may then be a
            member of the room, and joining again is safe.
        :raises NotConnectedError: There is no connection.
        :raises NotSentError: The server does not take requests at the quality of service of ``command_qos``.
        :raises ValueError: ``type`` or ``id`` is not 1 to 128 characters of ``A-Z a-z 0-9 _ . ~ -``.
        """
        # Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
        require_name(type, "type")
        require_name(id, "id")

        def prepare(core: RoomCore) -> None:
            if core.room is None:
                core.room = Room(core, type, id)
            if handlers is not None:
                handlers(core.room)

        core = await self._core.join(f"{type}/{id}", create, encode(options), encode(data), prepare)
        assert core.room is not None
        return core.room

    def pause(self) -> None:
        """Closes the connection until ``resume()``, and tells the server so at once. For a program that knows it will
        stand still. The rooms stay, and so does the player's seat for the room's grace period on the server. Requests
        in flight wait, and are sent again after ``resume()`` unless their time is up by then. Does nothing when the
        client is paused or closed already."""
        self._core.pause()

    def resume(self) -> None:
        """Connects again after ``pause()``. Without a pause it checks the connection there is, or tries again at once
        when the client is reconnecting: call it when the network has changed. Every room then catches up with what it
        missed. Does nothing when the client is closed."""
        self._core.resume()

    def close(self) -> None:
        """Closes the connection for good. A request that was sent and has no reply yet fails with an
        ``OutcomeUnknownError``, everything else that waits with a ``NotConnectedError``."""
        self._core.close()
