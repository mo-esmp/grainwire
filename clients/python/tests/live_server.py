"""The real server the live tests run against: tests/GrainWire.TestHost, which also loses messages and cuts connections
when told to. One is started for the whole test run."""

import asyncio
import http.client
import os
import socket
import subprocess
import time
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from urllib.parse import urlencode

REPOSITORY = Path(__file__).resolve().parents[3]


class LiveServer:
    def __init__(self, port: int) -> None:
        self.port = port

    @property
    def url(self) -> str:
        return f"ws://127.0.0.1:{self.port}/mqtt"

    @staticmethod
    @contextmanager
    def start() -> Iterator["LiveServer"]:
        # The test host is built for net10.0 and net11.0.
        framework = os.environ.get("GRAINWIRE_TEST_FRAMEWORK", "net11.0")
        project = REPOSITORY / "tests" / "GrainWire.TestHost"
        assembly = project / "bin" / "Debug" / framework / "GrainWire.TestHost.dll"
        if not assembly.exists():
            subprocess.run(["dotnet", "build", project, "-f", framework, "-v", "q"], check=True)

        # A port that was free a moment ago.
        with socket.create_server(("127.0.0.1", 0)) as listener:
            port = listener.getsockname()[1]
        process = subprocess.Popen(["dotnet", assembly, "--port", str(port)], stdout=subprocess.DEVNULL)
        try:
            server = LiveServer(port)
            deadline = time.monotonic() + 90
            while True:
                try:
                    server._ask("GET", "health")
                    break
                except OSError:
                    assert process.poll() is None, "the test server runs"
                    assert time.monotonic() < deadline, "the test server starts in time"
                    time.sleep(0.25)
            yield server
        finally:
            process.kill()
            process.wait()

    def _ask(self, method: str, path: str) -> str:
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        try:
            connection.request(method, f"/{path}")
            response = connection.getresponse()
            text = response.read().decode()
        finally:
            connection.close()
        assert response.status == 200, f"{path} failed: {response.status} {text}"
        return text

    async def _control(self, path: str, **query: object) -> str:
        """A control request. Returns the server's answer."""
        return await asyncio.to_thread(self._ask, "POST", f"control/{path}?{urlencode(query)}")

    async def drop(self, client_id: str, type: str, count: int) -> None:
        """Loses the next ``count`` messages of this type to the client."""
        await self._control("drop", clientId=client_id, type=type, count=count)

    async def disconnect(self, client_id: str) -> None:
        """Cuts the client's connection, like a network failure."""
        await self._control("disconnect", clientId=client_id)

    async def notify(self, player: str, game: str, *, keep: bool, pad: int = 0) -> str:
        """Sends a notice to a user."""
        return await self._control("notify", player=player, name="invite", game=game, keep=str(keep).lower(), pad=pad)
