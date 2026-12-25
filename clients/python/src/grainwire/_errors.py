"""What the calls of this library fail with."""

from ._model import ClosedReason


class GrainWireError(Exception):
    """The base of this library's errors.

    An argument or an option the client does not take is a ``ValueError`` instead.
    """


class RejectedError(GrainWireError):
    """The room refused the request. Nothing changed."""

    code: str
    """The room's code for the refusal: ``rejected``, or one of the app's own."""
    reason: str | None
    """The room's words for it, when it gave any."""

    def __init__(self, code: str, reason: str | None = None) -> None:
        super().__init__(reason or code)
        self.code = code
        self.reason = reason


class RoomError(GrainWireError):
    """The request could not be processed. Nothing changed."""

    code: str
    """What went wrong, such as ``room-not-found`` or ``handler-error``."""
    reason: str | None
    """More about it, when the server gave any."""

    def __init__(self, code: str, reason: str | None = None) -> None:
        super().__init__(f"{code} ({reason})" if reason else code)
        self.code = code
        self.reason = reason


class OutcomeUnknownError(GrainWireError):
    """No reply arrived in time, or before the client was closed. The command may or may not have been applied: this is
    not a rejection. The room's next snapshot or events will show what happened."""

    command_id: str
    """The id of the command. The server's logs name it."""

    def __init__(self, command_id: str) -> None:
        super().__init__("No reply arrived; the outcome of the request is unknown.")
        self.command_id = command_id


class NotConnectedError(GrainWireError):
    """The request was not sent because there is no connection right now, or, for a ``send()``, because the room has not
    been joined again yet after a reconnect."""

    def __init__(self) -> None:
        super().__init__("Not connected.")


class NotSentError(GrainWireError):
    """The request was not sent, and sending it again at once would not help: the server takes no message at the MQTT
    quality of service ``command_qos`` asks for, too many requests are waiting for their reply already, or too many
    messages wait for a slow connection. Nothing changed."""


class RoomClosedError(GrainWireError):
    """The room is closed for this client."""

    reason: ClosedReason
    """Why it closed."""

    def __init__(self, reason: ClosedReason) -> None:
        super().__init__(f"The room is closed ({reason}).")
        self.reason = reason


class ConnectError(GrainWireError):
    """The connection could not be made: the server refused it, did not answer, or speaks another version of the
    protocol."""

    reason_code: int | None
    """The MQTT reason code of a refusal by the server; None when it was not the server that refused."""

    def __init__(self, message: str, reason_code: int | None = None) -> None:
        super().__init__(message)
        self.reason_code = reason_code
