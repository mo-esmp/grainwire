"""Runs the tests that are ``async def``: on an event loop whose time the test controls when it uses the ``gateway``."""

import asyncio
import inspect
from collections.abc import Iterator

import pytest
from live_server import LiveServer
from scripted_gateway import ScriptedGateway, VirtualLoop


@pytest.hookimpl(tryfirst=True)
def pytest_pyfunc_call(pyfuncitem: pytest.Function) -> bool | None:
    function = pyfuncitem.obj
    if not inspect.iscoroutinefunction(function):
        return None
    arguments = {name: pyfuncitem.funcargs[name] for name in inspect.signature(function).parameters}
    gateway = arguments.get("gateway")

    async def run() -> None:
        if not isinstance(gateway, ScriptedGateway):
            async with asyncio.timeout(60):
                await function(**arguments)
        else:
            await function(**arguments)
            gateway.finish()

    with asyncio.Runner(loop_factory=None if gateway is None else VirtualLoop) as runner:
        runner.run(run())
    return True


@pytest.fixture
def gateway() -> ScriptedGateway:
    return ScriptedGateway()


@pytest.fixture(scope="session")
def server() -> Iterator[LiveServer]:
    with LiveServer.start() as server:
        yield server
