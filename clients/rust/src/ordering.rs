use std::collections::{HashMap, VecDeque};
use std::sync::Arc;
use std::time::Duration;

use crate::protocol::{EventMessage, KeptEvent, SnapshotMessage, Stream};

const MAX_RETIRED: usize = 16;

/// The times and limits of an [`OrderingEngine`].
#[derive(Clone, Copy)]
pub(crate) struct OrderingOptions {
    /// How long to wait for a missing event before asking the server for a snapshot.
    pub(crate) gap_wait: Duration,
    /// A room that has been silent this long is checked against the server.
    pub(crate) sync_interval: Duration,
    /// The least time between two sync requests while the client is still behind.
    pub(crate) sync_retry: Duration,
    /// Events held while waiting for a missing one.
    pub(crate) max_buffered: usize,
    /// The most bytes those events may have. One event is held whatever its size.
    pub(crate) max_buffered_bytes: u64,
}

/// What the client does with something that arrived, or because time has passed.
#[derive(Debug)]
pub(crate) enum Action {
    /// Give the app an event.
    Give(EventMessage),
    /// Give the app a snapshot, with what it replays.
    Show(AppliedSnapshot),
    /// Ask the server whether the client is where the room is.
    Sync,
}

#[derive(Debug)]
pub(crate) struct AppliedSnapshot {
    pub(crate) snapshot: Arc<SnapshotMessage>,
    /// The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the
    /// snapshot.
    pub(crate) replayed: Vec<KeptEvent>,
    /// True when kept events may have been missed that are not in `replayed`.
    pub(crate) history_gap: bool,
    /// The client's place in the room's history before this snapshot. A caller that does not give the app the snapshot and
    /// its replayed events passes it, plus one, to [`OrderingEngine::history_not_given`].
    pub(crate) place: u64,
}

/// How far a client has got in a room's stream, as a sync request names it.
#[derive(Clone, Debug, Default, PartialEq)]
pub(crate) struct Position {
    /// None before the first snapshot.
    pub(crate) stream: Option<Stream>,
    pub(crate) seq: u64,
    /// The client's place in the room's history: the position of the last kept event the app was given. None when there is
    /// nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
    pub(crate) h: Option<u64>,
}

/// Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see: a
/// snapshot, then that player's events in order, each exactly once.
///
/// It does no I/O and owns no timers: callers pass in the current time and act on the returned actions. That keeps it testable
/// against any network behaviour. It is a port of `clients/ts/src/ordering.ts`, with the rules for a queue of handler calls of
/// the .NET client; the traces in `docs/protocol-golden/ordering` hold all of them to the same rules. One room has one engine.
pub(crate) struct OrderingEngine {
    options: OrderingOptions,
    /// The stream the client follows.
    stream: Option<Stream>,
    position: u64,
    retired: VecDeque<Stream>,
    /// Events that are out of place, and their keys in the order they arrived.
    buffer: HashMap<(Stream, u64), EventMessage>,
    buffer_order: VecDeque<(Stream, u64)>,
    /// How many bytes those events have.
    buffered_bytes: u64,
    refused: Option<Arc<SnapshotMessage>>,

    waiting_since: Option<Duration>,
    last_sync_at: Option<Duration>,
    last_activity_at: Duration,

    /// The position of the newest kept event applied, or of the newest snapshot applied, whichever is later. It belongs to the
    /// incarnation the client follows.
    history: u64,
    /// The lowest position of a kept event that was applied here but never given to the app. See `history_not_given`.
    not_given_from: Option<u64>,
    /// A snapshot that was held back because applying it could have skipped kept events. See `receive_snapshot`.
    held: Option<Arc<SnapshotMessage>>,
}

impl OrderingEngine {
    pub(crate) fn new(options: OrderingOptions, now: Duration) -> Self {
        Self {
            options,
            stream: None,
            position: 0,
            retired: VecDeque::new(),
            buffer: HashMap::new(),
            buffer_order: VecDeque::new(),
            buffered_bytes: 0,
            refused: None,
            waiting_since: None,
            last_sync_at: None,
            last_activity_at: now,
            history: 0,
            not_given_from: None,
            held: None,
        }
    }

    /// The client's place in the room's history: the position of the last kept event the app was given.
    fn place(&self) -> u64 {
        self.not_given_from.map_or(self.history, |from| self.history.min(from - 1))
    }

    /// What the client has processed so far; sent with a sync request.
    pub(crate) fn current(&self) -> Position {
        // A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
        let place = self.place();
        let names_place = place > 0 || self.held.is_some() || self.not_given_from.is_some();
        Position { stream: self.stream.clone(), seq: self.position, h: names_place.then_some(place) }
    }

    /// The room's incarnation, once the client has a snapshot.
    pub(crate) fn incarnation(&self) -> Option<&str> {
        self.stream.as_ref().map(|stream| stream.ri.as_str())
    }

    /// Whether the client has a snapshot of the room.
    pub(crate) fn is_ready(&self) -> bool {
        self.stream.is_some()
    }

    /// The first moment at which `tick` asks for a sync if nothing arrives before.
    pub(crate) fn next_tick(&self) -> Option<Duration> {
        let retry_at = self.last_sync_at.map(|at| at + self.options.sync_retry);
        let behind = if self.held.is_some() {
            retry_at
        } else {
            self.waiting_since.map(|since| (since + self.options.gap_wait).max(retry_at.unwrap_or_default()))
        };
        let silent = self
            .is_ready()
            .then(|| self.last_activity_at.max(self.last_sync_at.unwrap_or_default()) + self.options.sync_interval);
        earliest([behind, silent])
    }

    /// Says that the app was not given the kept events from this history position on, although they were applied here: the
    /// caller dropped their updates. The place the client names to the server goes back to just before them, and stays there
    /// until a snapshot's catch-up has brought them again.
    pub(crate) fn history_not_given(&mut self, start: u64) {
        self.not_given_from = Some(self.not_given_from.map_or(start, |from| from.min(start)));
    }

    /// For when a snapshot should have arrived (after a successful join) but may have been lost.
    pub(crate) fn expect_baseline(&mut self, now: Duration) {
        if !self.is_ready() {
            self.wait(now);
        }
    }

    pub(crate) fn receive_snapshot(&mut self, snapshot: Arc<SnapshotMessage>, now: Duration) -> Vec<Action> {
        self.last_activity_at = now;
        self.refused = None;
        if let Some(stream) = &self.stream {
            if snapshot.stream == *stream {
                // An older baseline of the stream we are already following would move the app backwards.
                if snapshot.at < self.position {
                    return Vec::new();
                }
            } else if self.retired.contains(&snapshot.stream) {
                // A stream the client has left does not come back, so this snapshot was on its way for a long time. Following
                // it would show the app an old state, and events it already has a second time. It is kept for the one case in
                // which the server says otherwise (see `confirm_resynced`).
                self.refused = Some(snapshot);
                return Vec::new();
            }

            if self.could_hide_kept_events(&snapshot) {
                // Held back, and the room is asked with the place; its answer carries the catch-up (see `confirm_in_sync` for
                // the other answer).
                self.held = Some(snapshot);
                self.last_sync_at = Some(now);
                return vec![Action::Sync];
            }
        }
        self.accept(snapshot, now)
    }

    pub(crate) fn receive_event(&mut self, event: EventMessage, now: Duration) -> Vec<Action> {
        self.last_activity_at = now;

        // Out of place are: an event before any snapshot, or from another epoch or incarnation, which can only be placed once
        // a snapshot arrives; and one behind a gap, held to give the missing ones a moment to arrive.
        if self.stream.as_ref() == Some(&event.stream) {
            if event.seq <= self.position {
                return Vec::new();
            }
            if event.seq == self.position + 1 {
                self.advance(&event);
                let mut actions = vec![Action::Give(event)];
                if !self.buffer.is_empty() {
                    self.drain(&mut actions);
                }
                self.update_waiting(now);
                return actions;
            }
        }

        self.hold(event);
        self.wait(now);
        Vec::new()
    }

    /// For when the server answered a sync with "in-sync": this stream is the current one and nothing up to seq is missing.
    /// It returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be applied now.
    pub(crate) fn confirm_in_sync(&mut self, now: Duration) -> Vec<Action> {
        self.last_activity_at = now;

        // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
        // current. Keeping it would make the client ask for a sync again and again. Later events of this stream were sent
        // after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
        self.drop_stale();

        // A snapshot was held back because kept events might have been missed. The server says the client has every event sent
        // to it, so none was: the events in between arrived while the sync was on its way. The snapshot's history position is
        // then the client's place, and the snapshot is applied unless it is older than where the client is by now. Not so while
        // the app is owed kept events it was not given (`history_not_given`): "in sync" speaks of what arrived here, not of
        // what reached the app, and applying the snapshot would write the debt off. The held snapshot is dropped, and the
        // caller's next snapshot, asked for with the place, pays it.
        if let Some(held) = self.held.take() {
            if self.not_given_from.is_none() && self.stream.as_ref() == Some(&held.stream) {
                if held.at >= self.position {
                    return self.accept(held, now);
                }
                self.history = self.history.max(held.h);
            }
        }

        self.update_waiting(now);
        Vec::new()
    }

    /// For when the server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and
    /// the reply says which one (`at` is none where the reply names none).
    ///
    /// If that very snapshot was refused because it belongs to a stream the client had left, the client was wrong about which
    /// of the two streams is over (it had followed a late snapshot of an epoch it had never seen), and the snapshot is applied
    /// after all.
    pub(crate) fn confirm_resynced(&mut self, current: &Stream, at: Option<u64>, now: Duration) -> Vec<Action> {
        // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and a
        // late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply
        // names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
        let is_the_answer = |refused: &mut Arc<SnapshotMessage>| refused.stream == *current && Some(refused.at) == at;
        let Some(refused) = self.refused.take_if(is_the_answer) else {
            return Vec::new();
        };
        if self.could_hide_kept_events(&refused) {
            // The sync named no place, since the client has seen no kept event. The next one does, and `tick` sends it.
            self.held = Some(refused);
            return Vec::new();
        }
        self.accept(refused, now)
    }

    /// For when `next_tick` has come. It is true when the client should check itself against the server.
    pub(crate) fn tick(&mut self, now: Duration) -> bool {
        let is_due = self.next_tick().is_some_and(|next| now >= next);
        if is_due {
            self.last_sync_at = Some(now);
        }
        is_due
    }

    /// True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know that
    /// place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the very position
    /// the client has reached, and the app was given all of it: then every event sent to this player is here already.
    fn could_hide_kept_events(&self, snapshot: &SnapshotMessage) -> bool {
        let Some(stream) = &self.stream else { return false };
        if snapshot.stream.ri != stream.ri || snapshot.after.is_some() || snapshot.h <= self.place() {
            return false;
        }
        let has_everything = snapshot.stream == *stream && snapshot.at == self.position;
        !has_everything || self.not_given_from.is_some()
    }

    fn advance(&mut self, event: &EventMessage) {
        self.position = event.seq;
        self.history = self.history.max(event.h);
    }

    fn accept(&mut self, snapshot: Arc<SnapshotMessage>, now: Duration) -> Vec<Action> {
        // The place belongs to an incarnation: a room created again under the same id starts its history over.
        let is_known = self.incarnation() == Some(&snapshot.stream.ri);
        let place = if is_known { self.place() } else { 0 };

        // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the catch-up
        // when the room says so, or when the catch-up was computed from a later place than the client's.
        let (replayed, history_gap) = match snapshot.after {
            Some(after) => {
                let replayed = snapshot.missed.iter().filter(|kept| kept.h > place).cloned().collect();
                (replayed, snapshot.gap || after > place)
            }
            None => (Vec::new(), false),
        };

        // The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way for a
        // long time says nothing of it. Only another incarnation writes it off.
        if let Some(from) = self.not_given_from {
            self.not_given_from = (is_known && snapshot.h < self.history).then(|| from.max(snapshot.h + 1));
        }
        self.history = if is_known { self.history.max(snapshot.h) } else { snapshot.h };
        self.held = None;

        if let Some(left) = self.stream.replace(snapshot.stream.clone()) {
            if left != snapshot.stream {
                // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way for
                // as long as it takes a room to restart that often.
                self.retired.push_back(left);
                if self.retired.len() > MAX_RETIRED {
                    self.retired.pop_front();
                }
            }
        }
        self.retired.retain(|stream| *stream != snapshot.stream);
        self.refused = None;
        self.position = snapshot.at;
        self.drop_stale();

        let mut actions = vec![Action::Show(AppliedSnapshot { snapshot, replayed, history_gap, place })];
        self.drain(&mut actions);
        self.update_waiting(now);
        if self.not_given_from.is_some() {
            // Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
            self.last_sync_at = Some(now);
            actions.push(Action::Sync);
        }
        actions
    }

    /// Keeps only the held events that can still follow in the current stream.
    fn drop_stale(&mut self) {
        let (stream, position) = (&self.stream, self.position);
        self.buffer.retain(|(of, seq), _| stream.as_ref() == Some(of) && *seq > position);
        self.buffer_order.retain(|key| self.buffer.contains_key(key));
        self.buffered_bytes = self.buffer.values().map(|event| event.size as u64).sum();
    }

    /// Takes one event out of the buffer, and leaves its key.
    fn take(&mut self, key: &(Stream, u64)) -> Option<EventMessage> {
        let event = self.buffer.remove(key)?;
        self.buffered_bytes -= event.size as u64;
        Some(event)
    }

    fn hold(&mut self, event: EventMessage) {
        let key = (event.stream.clone(), event.seq);
        if self.buffer.contains_key(&key) {
            return;
        }
        self.buffered_bytes += event.size as u64;
        self.buffer.insert(key.clone(), event);
        self.buffer_order.push_back(key);
        while self.buffer.len() > self.options.max_buffered
            || (self.buffered_bytes > self.options.max_buffered_bytes && self.buffer.len() > 1)
        {
            let Some(oldest) = self.buffer_order.pop_front() else { return };
            self.take(&oldest);
        }
    }

    fn drain(&mut self, actions: &mut Vec<Action>) {
        let before = self.buffer.len();
        if let Some(stream) = self.stream.clone() {
            let mut key = (stream, self.position + 1);
            while let Some(event) = self.take(&key) {
                self.advance(&event);
                actions.push(Action::Give(event));
                key.1 += 1;
            }
        }
        if self.buffer.len() < before {
            self.buffer_order.retain(|key| self.buffer.contains_key(key));
        }
    }

    fn update_waiting(&mut self, now: Duration) {
        if self.buffer.is_empty() {
            self.waiting_since = None;
        } else {
            self.wait(now);
        }
    }

    fn wait(&mut self, now: Duration) {
        self.waiting_since.get_or_insert(now);
    }
}

/// The first of the moments there are.
pub(crate) fn earliest(moments: impl IntoIterator<Item = Option<Duration>>) -> Option<Duration> {
    moments.into_iter().flatten().min()
}
