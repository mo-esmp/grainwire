"""The part of MQTT 5 the client needs: how its packets are written and read. Nothing here knows of a connection.

A server's packets are read leniently: what the client has no use for is passed over, not checked.
"""

import struct
from collections.abc import Iterator
from dataclasses import dataclass

CONNACK = 0x20
PUBLISH = 0x30
PUBACK = 0x40
PUBREC = 0x50
PUBREL = 0x60
PUBCOMP = 0x70
SUBACK = 0x90
PINGRESP = 0xD0
DISCONNECT = 0xE0

PINGREQ_PACKET = b"\xc0\x00"
DISCONNECT_PACKET = b"\xe0\x00"

SERVER_KEEP_ALIVE = 0x13
REASON_STRING = 0x1F
RECEIVE_MAXIMUM = 0x21
MAXIMUM_QOS = 0x24
USER_PROPERTY = 0x26
MAXIMUM_PACKET_SIZE = 0x27

# How the value of a property is written, by its identifier: a number of so many bytes, or one of the kinds below.
_VARIABLE, _BINARY, _PAIR = 0, -1, -2
_PROPERTIES = {
    **dict.fromkeys((0x01, 0x17, 0x19, MAXIMUM_QOS, 0x25, 0x28, 0x29, 0x2A), 1),
    **dict.fromkeys((SERVER_KEEP_ALIVE, RECEIVE_MAXIMUM, 0x22, 0x23), 2),
    **dict.fromkeys((0x02, 0x11, 0x18, MAXIMUM_PACKET_SIZE), 4),
    0x0B: _VARIABLE,
    **dict.fromkeys((0x03, 0x08, 0x09, 0x12, 0x15, 0x16, 0x1A, 0x1C, REASON_STRING), _BINARY),
    USER_PROPERTY: _PAIR,
}

_REFUSALS = {
    0x81: "malformed packet",
    0x82: "protocol error",
    0x84: "unsupported protocol version",
    0x85: "client identifier not valid",
    0x86: "bad user name or password",
    0x87: "not authorized",
    0x88: "server unavailable",
    0x89: "server busy",
    0x8A: "banned",
    0x95: "packet too large",
    0x97: "quota exceeded",
    0x9F: "connection rate exceeded",
}


class MalformedPacketError(Exception):
    """What arrived is not MQTT 5."""


@dataclass(frozen=True, slots=True)
class Answer:
    """What the server says in a CONNACK or a DISCONNECT."""

    code: int
    properties: tuple[tuple[int, int | bytes | tuple[str, str]], ...] = ()

    def number(self, property: int, default: int) -> int:
        value = next((value for name, value in self.properties if name == property), default)
        return value if isinstance(value, int) else default

    @property
    def user_properties(self) -> tuple[tuple[str, str], ...]:
        return tuple(value for _, value in self.properties if isinstance(value, tuple))

    @property
    def reason(self) -> str:
        """The reason in words, with the server's own if it gave any."""
        words = _REFUSALS.get(self.code, "")
        for name, value in self.properties:
            if name == REASON_STRING and isinstance(value, bytes):
                words = value.decode(errors="replace")
        return f"{words} (0x{self.code:02X})" if words else f"0x{self.code:02X}"


# Writing


def connect_packet(client_id: str, username: str, password: str | None, keep_alive: int, max_packet: int) -> bytes:
    # A clean start and no session: the server remembers nothing of the client between connections.
    flags = 0x02 | 0x80 | (0x40 if password is not None else 0)
    properties = struct.pack("!BBI", 5, MAXIMUM_PACKET_SIZE, max_packet)
    body = _string("MQTT") + struct.pack("!BBH", 5, flags, keep_alive) + properties
    body += _string(client_id) + _string(username)
    if password is not None:
        body += _string(password)
    return _packet(0x10, body)


def subscribe_packet(packet_id: int, topic: str, qos: int) -> bytes:
    return _packet(0x82, struct.pack("!HB", packet_id, 0) + _string(topic) + bytes([qos]))


def publish_packet(topic: str, payload: bytes, qos: int, packet_id: int) -> bytes:
    name = _string(topic)
    if qos == 0:
        return _packet(PUBLISH, name + b"\0" + payload)
    return _packet(PUBLISH | qos << 1, name + struct.pack("!HB", packet_id, 0) + payload)


def acknowledgement(type: int, packet_id: int) -> bytes:
    """PUBACK, PUBREC, PUBREL or PUBCOMP, which says that all went well."""
    return struct.pack("!BBH", type | (0x02 if type == PUBREL else 0), 2, packet_id)


def _packet(first: int, body: bytes) -> bytes:
    size = len(body)
    header = bytearray([first])
    while size > 127:
        header.append(size & 127 | 128)
        size >>= 7
    header.append(size)
    return bytes(header) + body


def _string(text: str) -> bytes:
    data = text.encode()
    if len(data) > 65_535:
        raise ValueError("A string is too long for MQTT: 65,535 bytes at most.")
    return struct.pack("!H", len(data)) + data


# Reading


class PacketReader:
    """Cuts what arrives into packets. A WebSocket message can hold several of them, or a part of one."""

    def __init__(self, max_packet: int) -> None:
        """:param max_packet: The largest packet to accept. A larger one is an error as soon as its length is there."""
        self._max_packet = max_packet
        self._rest = bytearray()
        self._needed = 0

    def read(self, data: bytes) -> Iterator[tuple[int, bytes]]:
        """The first byte and the body of every packet that is complete."""
        if self._rest:
            self._rest += data
            if len(self._rest) < self._needed:
                return
            data = bytes(self._rest)
            self._rest.clear()
        start = self._needed = 0
        while start < len(data):
            size, body = _variable(data, start + 1)
            if body >= 0 and body + size - start > self._max_packet:
                raise MalformedPacketError("The packet is larger than the client accepts.")
            if body < 0 or body + size > len(data):
                self._rest += data[start:]
                self._needed = max(0, body + size - start)
                break
            yield data[start], data[body : body + size]
            start = body + size


def read_answer(body: bytes, *, is_connack: bool) -> Answer:
    if is_connack:
        body = body[1:]  # says whether there is a session, and there is none
    if not body:
        if is_connack:
            raise MalformedPacketError
        return Answer(0)
    return Answer(body[0], tuple(_read_properties(body, 1)) if len(body) > 1 else ())


def read_publish(first: int, body: bytes) -> tuple[int, int, bytes]:
    """The QoS, the packet id (0 at QoS 0) and the payload."""
    qos = first >> 1 & 3
    position = 2 + _number(body, 0, 2)
    packet_id = 0
    if qos:
        packet_id = _number(body, position, 2)
        position += 2
    size, position = _variable(body, position)
    if position < 0 or position + size > len(body):
        raise MalformedPacketError
    return qos, packet_id, body[position + size :]


def read_acknowledgement(body: bytes) -> tuple[int, int]:
    """The packet id and the reason code, which is left out when all went well."""
    return _number(body, 0, 2), body[2] if len(body) > 2 else 0


def read_suback(body: bytes) -> tuple[int, int]:
    """The packet id and the reason code of the one subscription there is."""
    if len(body) < 4:
        raise MalformedPacketError
    return _number(body, 0, 2), body[-1]


def _read_properties(body: bytes, position: int) -> Iterator[tuple[int, int | bytes | tuple[str, str]]]:
    size, position = _variable(body, position)
    end = position + size
    if position < 0 or end > len(body):
        raise MalformedPacketError
    while position < end:
        name = body[position]
        position += 1
        kind = _PROPERTIES.get(name)
        value: int | bytes | tuple[str, str]
        if kind is None:
            raise MalformedPacketError
        if kind == _VARIABLE:
            value, position = _variable(body, position)
            if position < 0:
                raise MalformedPacketError
        elif kind == _BINARY:
            value, position = _binary(body, position)
        elif kind == _PAIR:
            key, position = _binary(body, position)
            text, position = _binary(body, position)
            value = key.decode(errors="replace"), text.decode(errors="replace")
        else:
            value = _number(body, position, kind)
            position += kind
        yield name, value


def _number(data: bytes, position: int, size: int) -> int:
    if position + size > len(data):
        raise MalformedPacketError
    return int.from_bytes(data[position : position + size])


def _binary(data: bytes, position: int) -> tuple[bytes, int]:
    end = position + 2 + _number(data, position, 2)
    if end > len(data):
        raise MalformedPacketError
    return data[position + 2 : end], end


def _variable(data: bytes, position: int) -> tuple[int, int]:
    """A number of one to four bytes, and the position behind it: -1 when not all of it has arrived."""
    value = 0
    for shift in (0, 7, 14, 21):
        if position >= len(data):
            return 0, -1
        byte = data[position]
        position += 1
        value |= (byte & 127) << shift
        if byte < 128:
            return value, position
    raise MalformedPacketError
