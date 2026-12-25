"""The ordering traces that every client's tests run. docs/client-conformance.md says how to read them."""

import json
from typing import Any

import pytest
from live_server import REPOSITORY

from grainwire import Member
from grainwire._ordering import (
    ApplySnapshot,
    GiveEvent,
    OrderingAction,
    OrderingEngine,
    OrderingOptions,
    StreamPosition,
)
from grainwire._protocol import EventMessage, KeptEvent, SnapshotMessage

Json = dict[str, Any]

TICK = 10
FILES = REPOSITORY / "docs" / "protocol-golden" / "ordering"


def shown(actions: list[OrderingAction]) -> list[str]:
    lines = []
    for action in actions:
        if isinstance(action, GiveEvent):
            lines.append(f"event {action.event.ri}/{action.event.se}/{action.event.seq}")
        elif isinstance(action, ApplySnapshot):
            lines += [f"replayed {kept.h}" for kept in action.replayed]
            snapshot = action.snapshot
            lines.append(f"snapshot {snapshot.ri}/{snapshot.se}/{snapshot.at}{' gap' if action.history_gap else ''}")
        else:
            lines.append("sync")
    return lines


def event_of(event: Json) -> EventMessage:
    return EventMessage("changed", event["ri"], event["se"], event["seq"], event.get("h"), size=event.get("bytes", 0))


def snapshot_of(snapshot: Json) -> SnapshotMessage:
    return SnapshotMessage(
        ri=snapshot["ri"],
        se=snapshot["se"],
        at=snapshot["at"],
        you=Member("p"),
        h=snapshot.get("h"),
        after=snapshot.get("after"),
        missed=tuple(KeptEvent("said", h) for h in snapshot.get("missed", ())),
        gap=snapshot.get("gap", False),
    )


class Trace:
    """One client that is told about one room."""

    def __init__(self, trace: Json) -> None:
        options = trace.get("options", {})
        self._engine = OrderingEngine(
            OrderingOptions(
                gap_wait=options.get("gapWaitMs", 250),
                sync_interval=options.get("syncIntervalMs", 15_000),
                sync_retry=options.get("syncRetryMs", 2_000),
                max_buffered=options.get("maxBuffered", 2_000),
                max_buffered_bytes=options.get("maxBufferedBytes", 16 * 1_048_576),
            ),
            0,
        )
        self._name = trace["name"]
        self._steps = trace["steps"]
        self._ticked = 0

    def run(self) -> None:
        for index, step in enumerate(self._steps):
            ms = step["ms"]
            # What arrives at a moment comes before the tick of that moment, which may be a step of its own.
            self._silent_until(ms - 1, f"before step {index}")
            where = f"{self._name}: step {index}, at {ms} ms"
            assert shown(self._apply(step, ms)) == step.get("gives", []), where
            if current := step.get("current"):
                assert self._engine.current == StreamPosition(
                    current.get("ri"), current.get("se"), current["seq"], current.get("h")
                ), where

        # The tick of the last moment, when the last step is something that arrives.
        self._silent_until(self._steps[-1]["ms"], "after the last step")

    def _silent_until(self, ms: int, where: str) -> None:
        """Every tick the trace does not mention gives nothing."""
        while self._ticked + TICK <= ms:
            self._ticked += TICK
            given = shown(self._tick(self._ticked))
            assert given == [], f"{self._name}: the tick at {self._ticked} ms, {where}"

    def _tick(self, now: int) -> list[OrderingAction]:
        # The client sleeps until next_tick, so that has to be the very moment at which a tick asks for a sync.
        moment = self._engine.next_tick
        actions = self._engine.tick(now)
        due = moment is not None and now >= moment
        assert bool(actions) == due, f"{self._name}: next_tick is {moment} at {now} ms"
        return actions

    def _apply(self, step: Json, ms: int) -> list[OrderingAction]:
        match step:
            case {"event": event}:
                return self._engine.receive_event(event_of(event), ms)
            case {"snapshot": snapshot}:
                return self._engine.receive_snapshot(snapshot_of(snapshot), ms)
            case {"resynced": sent}:
                return self._engine.confirm_resynced(sent.get("ri"), sent.get("se"), sent.get("at"), ms)
            case {"inSync": True}:
                return self._engine.confirm_in_sync(ms)
            case {"notGiven": position}:
                self._engine.history_not_given(position)
                return []
            case {"joined": True}:
                self._engine.expect_baseline(ms)
                return []
            case _:
                self._ticked = ms
                return self._tick(ms)


@pytest.mark.parametrize("file", ["stream.json", "history.json", "handler-queue.json", "random.json"])
def test_C33_the_ordering_traces_all_pass(file: str) -> None:
    traces = json.loads((FILES / file).read_text(encoding="utf-8"))["traces"]
    assert len(traces) == 300 if file == "random.json" else traces
    for trace in traces:
        Trace(trace).run()


def test_a_trace_that_ends_when_something_arrives_is_checked_for_the_tick_of_that_moment() -> None:
    # Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
    steps: list[Json] = [
        {"ms": 0, "snapshot": {"ri": "i1", "se": "e1", "at": 0}, "gives": ["snapshot i1/e1/0"]},
        {"ms": 10, "event": {"ri": "i1", "se": "e1", "seq": 2}},
        {"ms": 260, "event": {"ri": "i1", "se": "e1", "seq": 3}},
    ]
    with pytest.raises(AssertionError, match="short: the tick at 260 ms, after the last step"):
        Trace({"name": "short", "steps": steps}).run()
    Trace({"name": "whole", "steps": [*steps, {"ms": 260, "gives": ["sync"]}]}).run()


def test_a_client_far_behind_holds_no_more_events_than_it_may() -> None:
    engine = OrderingEngine(OrderingOptions(max_buffered=3), 0)
    engine.receive_snapshot(snapshot_of({"ri": "i1", "se": "e1", "at": 0}), 0)
    for seq in [2, 3, 3, 4, 5]:
        assert engine.receive_event(event_of({"ri": "i1", "se": "e1", "seq": seq}), 1) == []

    # The oldest, 2, was dropped: event 1 gives only itself.
    assert shown(engine.receive_event(event_of({"ri": "i1", "se": "e1", "seq": 1}), 2)) == ["event i1/e1/1"]
    assert shown(engine.receive_event(event_of({"ri": "i1", "se": "e1", "seq": 2}), 2)) == [
        f"event i1/e1/{seq}" for seq in (2, 3, 4, 5)
    ]
