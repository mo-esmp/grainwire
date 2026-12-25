"""Calls the app's handlers one at a time, in the order they were queued."""

import asyncio
import inspect
from collections import deque
from collections.abc import Callable
from typing import Any

from ._settings import log_handler_error

_TURN = 32
"""How many handlers are called before the event loop's other work gets a turn."""


class Handler:
    """A handler the app added. It is not called any more once it was removed, even for what waits for it already."""

    __slots__ = ("function", "removed")

    def __init__(self, function: Callable[..., Any]) -> None:
        self.function = function
        self.removed = False


class HandlerQueue:
    """However slow a handler is, the client keeps reading its connection: what waits for the app waits here, where it
    is counted."""

    def __init__(
        self, limit: int, max_bytes: int, on_error: Callable[[Exception], None], on_caught_up: Callable[[], None]
    ) -> None:
        """
        :param limit: How many calls may wait. The queue does not enforce it: callers ask ``has_room`` before they queue
            the calls of a message that may be skipped, and queue the few that must not be lost (a closure, a state
            change) regardless.
        :param max_bytes: How many bytes the messages those calls are for may have. The same holds for it.
        :param on_error: Called with what a handler raises.
        :param on_caught_up: Called once after ``has_caught_up`` was false, when the app has worked off enough.
        """
        self._limit = limit
        self._max_bytes = max_bytes
        self._on_error = on_error
        self._on_caught_up = on_caught_up
        self._calls: deque[tuple[Handler, int, tuple[Any, ...]]] = deque()
        self._bytes = 0
        self._is_telling = False
        self._task: asyncio.Task[None] | None = None

    def has_room(self, calls: int, size: int) -> bool:
        """Whether the handler calls of one more message, which has ``size`` bytes, may be queued: they fit under the
        limits, or nothing is waiting (so a message with more handlers than the limit is not held back for good)."""
        return not self._calls or (len(self._calls) + calls <= self._limit and self._bytes + size <= self._max_bytes)

    def has_caught_up(self) -> bool:
        """True once the app has worked off at least half of what may wait. When it has not, ``on_caught_up`` tells once
        it has."""
        self._is_telling = not self._is_half_empty()
        return not self._is_telling

    def _is_half_empty(self) -> bool:
        return len(self._calls) <= self._limit // 2 and self._bytes <= self._max_bytes // 2

    def add(self, handler: Handler, *arguments: Any, size: int = 0) -> None:
        """Queues a call. ``size`` is its share of the bytes of the message it is for."""
        self._calls.append((handler, size, arguments))
        self._bytes += size
        if self._task is None:
            self._task = asyncio.get_running_loop().create_task(self._run())

    async def _run(self) -> None:
        # A task factory of the app can run a task at once, before `add` has noted it.
        await asyncio.sleep(0)
        called = 0
        try:
            while self._calls:
                handler, size, arguments = self._calls.popleft()
                self._bytes -= size
                if self._is_telling and self._is_half_empty():
                    self._is_telling = False
                    self._on_caught_up()
                if not handler.removed:
                    await self._call(handler, arguments)
                called += 1
                if called % _TURN == 0:
                    await asyncio.sleep(0)
        finally:
            self._task = None

    async def _call(self, handler: Handler, arguments: tuple[Any, ...]) -> None:
        try:
            result = handler.function(*arguments)
            if inspect.isawaitable(result):
                await result
        except asyncio.CancelledError as error:
            # Something the handler waited for was cancelled, unless it is this task: the program is ending then.
            task = asyncio.current_task()
            if task is None or task.cancelling():
                raise
            self._report(RuntimeError("A handler was cancelled."), error)
        except Exception as error:
            self._report(error)

    def _report(self, error: Exception, cause: BaseException | None = None) -> None:
        if cause is not None:
            error.__cause__ = cause
        try:
            self._on_error(error)
        except Exception as another:
            log_handler_error(another)
