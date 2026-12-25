//! The ordering traces that every client's tests run. docs/client-conformance.md says how to read them.

use std::sync::Arc;
use std::time::Duration;

use serde::Deserialize;

use super::golden::golden_file;
use crate::ordering::{Action, OrderingEngine, OrderingOptions};
use crate::protocol::{EventMessage, KeptEvent, SnapshotMessage, Stream};
use crate::{Data, Member, PresenceStatus};

const TICK: u64 = 10;

#[derive(Deserialize)]
struct Traces {
    traces: Vec<Trace>,
}

#[derive(Deserialize)]
struct Trace {
    name: String,
    #[serde(default)]
    options: TraceOptions,
    steps: Vec<Step>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct TraceOptions {
    gap_wait_ms: Option<u64>,
    sync_interval_ms: Option<u64>,
    sync_retry_ms: Option<u64>,
    max_buffered: Option<usize>,
    max_buffered_bytes: Option<u64>,
}

#[derive(Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Step {
    ms: u64,
    joined: Option<bool>,
    event: Option<TraceMessage>,
    snapshot: Option<TraceMessage>,
    in_sync: Option<bool>,
    resynced: Option<TraceMessage>,
    not_given: Option<u64>,
    #[serde(default)]
    gives: Vec<String>,
    current: Option<Current>,
}

#[derive(Clone, Default, Deserialize)]
#[serde(deny_unknown_fields)]
struct TraceMessage {
    #[serde(default)]
    ri: String,
    #[serde(default)]
    se: String,
    #[serde(default)]
    seq: u64,
    at: Option<u64>,
    #[serde(default)]
    h: u64,
    after: Option<u64>,
    #[serde(default)]
    missed: Vec<u64>,
    #[serde(default)]
    gap: bool,
    /// How many bytes the message counts for.
    #[serde(default)]
    bytes: usize,
}

#[derive(Clone, Deserialize)]
struct Current {
    ri: Option<String>,
    se: Option<String>,
    seq: u64,
    h: Option<u64>,
}

impl TraceMessage {
    fn stream(&self) -> Stream {
        Stream { ri: self.ri.clone(), se: self.se.clone() }
    }

    fn event(&self) -> EventMessage {
        EventMessage {
            stream: self.stream(),
            name: "changed".to_owned(),
            seq: self.seq,
            h: self.h,
            data: Data::default(),
            size: self.bytes,
        }
    }

    fn snapshot(&self) -> Arc<SnapshotMessage> {
        let kept = |h: &u64| KeptEvent { name: "said".to_owned(), h: *h, data: Data::default() };
        Arc::new(SnapshotMessage {
            stream: self.stream(),
            at: self.at.unwrap(),
            you: Member { player: "p".to_owned(), role: None, status: PresenceStatus::Online },
            members: Arc::default(),
            h: self.h,
            after: self.after,
            missed: self.missed.iter().map(kept).collect(),
            gap: self.gap,
            view: Data::default(),
            size: self.bytes,
        })
    }
}

pub(super) fn shown(actions: &[Action]) -> Vec<String> {
    let mut lines = Vec::new();
    for action in actions {
        match action {
            Action::Give(event) => {
                lines.push(format!("event {}/{}/{}", event.stream.ri, event.stream.se, event.seq));
            }
            Action::Show(applied) => {
                lines.extend(applied.replayed.iter().map(|kept| format!("replayed {}", kept.h)));
                let snapshot = &applied.snapshot;
                let gap = if applied.history_gap { " gap" } else { "" };
                lines.push(format!("snapshot {}/{}/{}{gap}", snapshot.stream.ri, snapshot.stream.se, snapshot.at));
            }
            Action::Sync => lines.push("sync".to_owned()),
        }
    }
    lines
}

/// One client that is told about one room.
struct Run {
    engine: OrderingEngine,
    ticked: u64,
}

fn ms(milliseconds: u64) -> Duration {
    Duration::from_millis(milliseconds)
}

impl Trace {
    fn run(&self) -> Result<(), String> {
        let options = OrderingOptions {
            gap_wait: ms(self.options.gap_wait_ms.unwrap_or(250)),
            sync_interval: ms(self.options.sync_interval_ms.unwrap_or(15_000)),
            sync_retry: ms(self.options.sync_retry_ms.unwrap_or(2_000)),
            max_buffered: self.options.max_buffered.unwrap_or(2_000),
            max_buffered_bytes: self.options.max_buffered_bytes.unwrap_or(16_777_216),
        };
        let mut run = Run { engine: OrderingEngine::new(options, Duration::ZERO), ticked: 0 };
        let name = &self.name;

        for (i, step) in self.steps.iter().enumerate() {
            // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
            run.silent_until(step.ms.saturating_sub(1)).map_err(|e| format!("{name}: before step {i}: {e}"))?;
            let actions = run.apply(step).map_err(|e| format!("{name}: step {i}: {e}"))?;
            if shown(&actions) != step.gives {
                let at = step.ms;
                return Err(format!("{name}: step {i}, at {at} ms, gives {:?}, not {:?}", shown(&actions), step.gives));
            }
            if let Some(want) = &step.current {
                let current = run.engine.current();
                let (ri, se) = current.stream.map(|stream| (stream.ri, stream.se)).unzip();
                let got = (ri, se, current.seq, current.h);
                if got != (want.ri.clone(), want.se.clone(), want.seq, want.h) {
                    return Err(format!("{name}: after step {i} the client is at {got:?}"));
                }
            }
        }
        // The tick of the last moment, when the last step is something that arrives.
        run.silent_until(self.steps.last().unwrap().ms).map_err(|e| format!("{name}: after the last step: {e}"))
    }
}

impl Run {
    /// Checks that every tick the trace does not mention gives nothing.
    fn silent_until(&mut self, until: u64) -> Result<(), String> {
        while self.ticked + TICK <= until {
            self.ticked += TICK;
            if !self.tick(self.ticked)?.is_empty() {
                return Err(format!("the tick at {} ms gives a sync", self.ticked));
            }
        }
        Ok(())
    }

    fn tick(&mut self, now: u64) -> Result<Vec<Action>, String> {
        // The client sleeps until `next_tick`, so that has to be the very moment at which a tick asks for a sync.
        let next = self.engine.next_tick();
        let is_due = self.engine.tick(ms(now));
        if is_due != next.is_some_and(|next| ms(now) >= next) {
            return Err(format!("next_tick is {next:?} at {now} ms, and the tick gives {is_due}"));
        }
        Ok(if is_due { vec![Action::Sync] } else { Vec::new() })
    }

    fn apply(&mut self, step: &Step) -> Result<Vec<Action>, String> {
        let now = ms(step.ms);
        if let Some(event) = &step.event {
            return Ok(self.engine.receive_event(event.event(), now));
        }
        if let Some(snapshot) = &step.snapshot {
            return Ok(self.engine.receive_snapshot(snapshot.snapshot(), now));
        }
        if let Some(resynced) = &step.resynced {
            return Ok(self.engine.confirm_resynced(&resynced.stream(), resynced.at, now));
        }
        if step.in_sync.is_some() {
            return Ok(self.engine.confirm_in_sync(now));
        }
        if let Some(h) = step.not_given {
            self.engine.history_not_given(h);
        } else if step.joined.is_some() {
            self.engine.expect_baseline(now);
        } else {
            self.ticked = step.ms;
            return self.tick(step.ms);
        }
        Ok(Vec::new())
    }
}

#[test]
fn c33_the_ordering_traces_all_pass() {
    for name in ["stream", "history", "handler-queue", "random"] {
        let file: Traces = serde_json::from_str(&golden_file(&format!("ordering/{name}"))).unwrap();
        assert!(file.traces.len() >= if name == "random" { 300 } else { 1 }, "{name} has {}", file.traces.len());
        let failures: Vec<_> = file.traces.iter().filter_map(|trace| trace.run().err()).collect();
        assert_eq!(failures, Vec::<String>::new(), "{name}");
    }
}

fn message(se: &str, seq: u64) -> TraceMessage {
    TraceMessage { ri: "i1".to_owned(), se: se.to_owned(), seq, at: Some(seq), ..TraceMessage::default() }
}

#[test]
fn a_trace_that_ends_when_something_arrives_is_checked_for_the_tick_of_that_moment() {
    // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
    let event = |ms, seq| Step { ms, event: Some(message("e1", seq)), ..Step::default() };
    let snapshot = Some(message("e1", 0));
    let first = Step { ms: 0, snapshot, gives: vec!["snapshot i1/e1/0".to_owned()], ..Step::default() };
    let tick = |gives| Step { ms: 260, gives, ..Step::default() };
    let steps = [first, event(10, 2), event(260, 3)];
    let run = |more: Option<Step>| {
        let steps = steps.iter().cloned().chain(more).collect();
        Trace { name: "it".to_owned(), options: TraceOptions::default(), steps }.run()
    };
    assert_eq!(run(None), Err("it: after the last step: the tick at 260 ms gives a sync".to_owned()));
    assert_eq!(run(Some(tick(vec!["sync".to_owned()]))), Ok(()));
    assert!(run(Some(tick(Vec::new()))).is_err());
}

#[test]
fn a_client_far_behind_holds_no_more_events_than_it_may() {
    let options = OrderingOptions {
        gap_wait: ms(250),
        sync_interval: ms(15_000),
        sync_retry: ms(2_000),
        max_buffered: 3,
        max_buffered_bytes: 100,
    };
    let mut engine = OrderingEngine::new(options, Duration::ZERO);
    engine.receive_snapshot(message("e1", 0).snapshot(), Duration::ZERO);
    let mut receive = |seq| shown(&engine.receive_event(message("e1", seq).event(), ms(1)));
    for seq in [2, 3, 3, 4, 5] {
        assert!(receive(seq).is_empty());
    }

    // The oldest, 2, was dropped: event 1 gives only itself.
    assert_eq!(receive(1), ["event i1/e1/1"]);
    assert_eq!(receive(2), ["event i1/e1/2", "event i1/e1/3", "event i1/e1/4", "event i1/e1/5"]);
}
