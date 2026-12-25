"""What the client needs of a connection. See ``_connection`` for the one there is."""

import ssl
from collections.abc import Callable
from dataclasses import dataclass
from typing import Protocol


@dataclass(frozen=True, slots=True)
class Accepted:
    """What the server said when it accepted a connection."""

    properties: tuple[tuple[str, str], ...] = ()
    """The user properties, in the server's order. One can come more than once."""
    maximum_qos: int = 2
    """The highest QoS the server takes."""


@dataclass(frozen=True, slots=True)
class TransportRequest:
    """What a connection is made with."""

    url: str
    client_id: str
    keep_alive: int
    """In seconds."""
    max_packet: int
    """The largest MQTT packet the client accepts, in bytes. A larger one ends the connection."""
    ssl_context: ssl.SSLContext | None
    on_message: Callable[[bytes], None]
    on_closed: Callable[[int | None], None]
    """Called once when an open connection ends and the client did not close it, with the reason code of the server's
    DISCONNECT if it sent one."""


class Connection(Protocol):
    """One connection to the server, used once. Everything is called, and calls back, on the client's event loop."""

    async def open(self, username: str, password: str | None) -> Accepted:
        """Raises ``ConnectError`` when the connection cannot be made."""
        ...

    async def subscribe(self, topic: str, qos: int) -> None:
        """Returns once the server has answered. Raises ``ConnectError`` when it refused."""
        ...

    def publish(
        self, topic: str, payload: bytes, qos: int, limit: int, is_late: Callable[[], bool] | None = None
    ) -> bool:
        """Sends a message without waiting. Returns False, and does not send it, when ``limit`` messages wait for the
        network or for the server's acknowledgement already. A message whose turn comes when ``is_late`` returns True is
        left out."""
        ...

    async def probe(self) -> None:
        """Returns when the server has answered."""
        ...

    def close(self) -> None:
        """Tells the server, and ends the connection or the attempt to make one. Can be called more than once."""
        ...


Transport = Callable[[TransportRequest], Connection]
