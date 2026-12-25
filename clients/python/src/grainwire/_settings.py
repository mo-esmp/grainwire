"""The options of a client, checked."""

import logging
import math
import secrets
import ssl
import string
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from urllib.parse import urlsplit

TokenProvider = Callable[[], str | Awaitable[str | None] | None]

_logger = logging.getLogger("grainwire")
_LONGEST_PATIENCE = 300
_name_characters = frozenset(string.ascii_letters + string.digits + "_.~-")


def log_handler_error(error: Exception) -> None:
    """What happens to a handler's error unless the app says otherwise."""
    _logger.error("A handler failed", exc_info=error)


def new_id() -> str:
    """32 random hexadecimal digits."""
    return secrets.token_hex(16)


def require_name(value: str, name: str) -> None:
    """Room types and ids, and the names of commands, follow the same rule as in the other clients; the server would
    refuse anything else."""
    if not 1 <= len(value) <= 128 or not _name_characters.issuperset(value):
        raise ValueError(f"{name} must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-', not {value!r}")


def milliseconds(seconds: float, name: str) -> int:
    """A time the app gave, in seconds, as the client counts it."""
    if math.isnan(seconds) or seconds < 0.001:
        raise ValueError(f"{name} must be a millisecond or more, not {seconds!r} seconds")
    # A year stands for any longer wait.
    return round(min(seconds, 31_536_000.0) * 1000)


def patience(seconds: float, name: str) -> int:
    """How long a request may wait for its reply. It is sent again until then, and the server remembers a command id for
    10 minutes: a command that is sent again later than that would run a second time."""
    if seconds > _LONGEST_PATIENCE:
        raise ValueError(f"{name} must be {_LONGEST_PATIENCE} seconds or less, not {seconds!r}")
    return milliseconds(seconds, name)


_LEAST_INCOMING_BYTES = 4_096
"""A server does not take a client that accepts less: its own short messages have to fit."""

_MOST_INCOMING_BYTES = 268_435_460
"""The largest packet MQTT has."""


@dataclass(frozen=True, slots=True, kw_only=True)
class Settings:
    """All times are in milliseconds."""

    url: str
    token: TokenProvider | None = None
    username: str = "token"
    client_id: str = field(default_factory=new_id)
    ssl_context: ssl.SSLContext | None = None
    sync_interval: int = 15_000
    gap_wait: int = 250
    request_timeout: int = 15_000
    retry_interval: int = 3_000
    reconnect_delay: int = 500
    max_reconnect_delay: int = 15_000
    connect_timeout: int = 10_000
    command_qos: int = 1
    inbox_qos: int = 0
    max_pending_handler_calls: int = 1000
    max_incoming_message_bytes: int = 1_048_576
    on_handler_error: Callable[[Exception], None] = log_handler_error

    def __post_init__(self) -> None:
        address = urlsplit(self.url)
        if address.scheme not in ("ws", "wss") or not address.hostname or address.port == 0:
            raise ValueError(f"url must be a ws:// or wss:// address, not {self.url!r}")
        if self.command_qos not in (1, 2):
            raise ValueError(f"command_qos must be 1 or 2, not {self.command_qos!r}")
        if self.inbox_qos not in (0, 1, 2):
            raise ValueError(f"inbox_qos must be 0, 1 or 2, not {self.inbox_qos!r}")
        if self.max_pending_handler_calls < 1:
            raise ValueError(f"max_pending_handler_calls must be positive, not {self.max_pending_handler_calls!r}")
        if not _LEAST_INCOMING_BYTES <= self.max_incoming_message_bytes <= _MOST_INCOMING_BYTES:
            raise ValueError(
                f"max_incoming_message_bytes must be {_LEAST_INCOMING_BYTES} to {_MOST_INCOMING_BYTES}, "
                f"not {self.max_incoming_message_bytes!r}"
            )

    @property
    def max_waiting_bytes(self) -> int:
        """The most bytes that may wait for the app, and in each room for a missing event: a few of the largest
        messages, so that one of them never fills it alone."""
        return 16 * self.max_incoming_message_bytes
