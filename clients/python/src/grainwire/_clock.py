"""The time by which the client's deadlines are kept."""

import sys
import time


def system_clock() -> int:
    """The time in milliseconds, from any starting point. It never goes back, and goes on while the computer sleeps,
    where the system has a clock that does: the clock the event loop uses can stand still then."""
    # Linux and Android stop the monotonic clock in their sleep. On macOS, time.monotonic() stops, and this one does
    # not.
    if sys.platform == "linux" or sys.platform == "android":
        return time.clock_gettime_ns(time.CLOCK_BOOTTIME) // 1_000_000
    if sys.platform == "darwin":
        return time.clock_gettime_ns(time.CLOCK_MONOTONIC) // 1_000_000
    return time.monotonic_ns() // 1_000_000
