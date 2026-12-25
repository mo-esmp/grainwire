"""A network between the client and the test server, which can go silent, stand still or speak TLS."""

import asyncio
import contextlib
import ssl
import subprocess
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from pathlib import Path


class Network:
    """Passes TCP connections on to the test server."""

    def __init__(self, server: int) -> None:
        self._server = server
        self._silent = 0
        self._flows = asyncio.Event()
        self._flows.set()
        self._passing: list[asyncio.Task[None]] = []
        self._writers: list[asyncio.StreamWriter] = []
        self.port = 0
        self.opened = 0
        """Connections made so far."""
        self.closed = 0
        """How many of them the client has closed."""
        self.sent = bytearray()
        """What the client sent on the newest connection."""

    @staticmethod
    @asynccontextmanager
    async def open(server: int, tls: ssl.SSLContext | None = None) -> AsyncIterator["Network"]:
        network = Network(server)
        listener = await asyncio.start_server(network._accept, "127.0.0.1", 0, ssl=tls)
        network.port = listener.sockets[0].getsockname()[1]
        try:
            yield network
        finally:
            listener.close()
            network._flows.set()
            for task in network._passing:
                task.cancel()
            await asyncio.gather(*network._passing, return_exceptions=True)
            for writer in network._writers:
                writer.transport.abort()

    @property
    def url(self) -> str:
        return f"ws://127.0.0.1:{self.port}/mqtt"

    def frames(self) -> list[tuple[int, bytes]]:
        """The WebSocket frames of the newest connection that the client sent, as their first byte and what they
        hold."""
        data = bytes(self.sent).partition(b"\r\n\r\n")[2]
        frames = []
        while data:
            assert data[1] & 128, "a client masks what it sends"
            start, size = 2, data[1] & 127
            if size >= 126:
                start = 4 if size == 126 else 10
                size = int.from_bytes(data[2:start])
            mask = data[start : start + 4]
            masked = data[start + 4 : start + 4 + size]
            frames.append((data[0], bytes(byte ^ mask[i % 4] for i, byte in enumerate(masked))))
            data = data[start + 4 + size :]
        return frames

    def lose_connections(self) -> None:
        """The connections that are there pass nothing on any more, and nobody is told. New ones work."""
        self._silent = self.opened

    def cut(self) -> None:
        """Every connection ends, and nobody says why."""
        for writer in self._writers:
            writer.transport.abort()

    def stand_still(self) -> None:
        """Nothing passes until ``go_on``. What the client sends fills the buffers on the way."""
        self._flows.clear()

    def go_on(self) -> None:
        self._flows.set()

    def to_client(self, data: bytes) -> None:
        """Puts something into what the server sends on the newest connection."""
        self._writers[-2].write(data)

    async def _accept(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self.opened += 1
        self.sent.clear()
        number = self.opened
        server_reader, server_writer = await asyncio.open_connection("127.0.0.1", self._server)
        self._writers += [writer, server_writer]

        def from_client(data: bytes) -> None:
            if number == self.opened:
                self.sent.extend(data)

        self._passing += [
            asyncio.create_task(self._pass(number, reader, server_writer, from_client, self._client_closed)),
            asyncio.create_task(self._pass(number, server_reader, writer, lambda _: None, lambda: None)),
        ]

    def _client_closed(self) -> None:
        self.closed += 1

    async def _pass(
        self,
        number: int,
        reader: asyncio.StreamReader,
        writer: asyncio.StreamWriter,
        passed: Callable[[bytes], None],
        ended: Callable[[], None],
    ) -> None:
        with contextlib.suppress(OSError):
            while data := await reader.read(65536):
                await self._flows.wait()
                if number > self._silent:
                    passed(data)
                    writer.write(data)
                    await writer.drain()
        ended()
        writer.close()


class Certificate:
    """A certificate for the host name ``localhost`` that nobody has signed."""

    def __init__(self, directory: Path) -> None:
        self._certificate = directory / "certificate.pem"
        self._key = directory / "key.pem"
        subprocess.run(
            [
                *("openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes"),
                *("-days", "2", "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost"),
                *("-keyout", self._key, "-out", self._certificate),
            ],
            check=True,
            capture_output=True,
        )

    def of_server(self) -> ssl.SSLContext:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(self._certificate, self._key)
        return context

    def trusted(self) -> ssl.SSLContext:
        """For a client that trusts it."""
        return ssl.create_default_context(cafile=str(self._certificate))
