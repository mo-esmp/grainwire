use std::collections::{BTreeMap, VecDeque};
use std::sync::Arc;
use std::time::Duration;

use serde_json::value::RawValue;
use tokio::sync::oneshot;

use crate::core::{Core, RoomId};
use crate::ordering::{Action, AppliedSnapshot, OrderingEngine, OrderingOptions, Position, earliest};
use crate::protocol::{EventMessage, Message, PRESENCE_EVENT, ReplyMessage, RequestBody, Status, read_member};
use crate::queue::Queue;
use crate::requests::{LEAVE_TIMEOUT, MAX_PENDING, Outcome, PageCall, Purpose, SYNC_TIMEOUT};
use crate::{
    ClosedInfo, ClosedReason, Data, Error, Event, HistoryOptions, HistoryPage, JoinOptions, Member, Options,
    PresenceStatus, Snapshot, Update,
};

/// The least time between two syncs while the room is behind.
const SYNC_RETRY: Duration = Duration::from_secs(2);
/// How long a room that skipped events waits for its snapshot before it asks again.
const SNAPSHOT_RETRY: Duration = Duration::from_secs(2);
/// The most events that wait for a missing one.
const MAX_BUFFERED: usize = 2000;

/// Waits for the end of a join.
pub(crate) type JoinCall = oneshot::Sender<Result<(), Error>>;

/// A room this client has joined, or is joining. `Room`, `UserChannel` and `Updates` are what the app sees of it. The client's
/// lock guards it, and what happens to it is in the methods of `Core` here.
#[expect(clippy::struct_excessive_bools, reason = "they change independently of each other")]
pub(crate) struct RoomCore {
    pub(crate) key: Arc<str>,
    /// How many `Room`s and `Updates` of the app stand for this room. It is left when there are none any more.
    handles: usize,
    join_data: Option<Arc<RawValue>>,
    /// True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the client
    /// joins it again, and the server creates it anew if it has to.
    is_permanent: bool,
    engine: OrderingEngine,

    /// What the app sees of the room. A gap that the last snapshot told of is told to a new reader too.
    pub(crate) snapshot: Snapshot,
    /// The least the members take in a message, and the most.
    members_size: usize,
    max_members_size: usize,
    /// Why the room ended for this client.
    pub(crate) closed_reason: Option<ClosedReason>,
    /// The app's readers, in the order they came.
    queues: BTreeMap<u64, Queue<Update>>,
    max_pending_updates: usize,
    /// How many bytes the messages may have that those updates came in.
    max_pending_bytes: u64,
    /// The user channel's first reader. It is there before the app asks for it, so that it misses nothing.
    first_queue: Option<u64>,

    /// The join of the app that is not over yet. Everyone who asks for the room meanwhile waits for the same outcome.
    joining: Option<Vec<JoinCall>>,
    /// True while this connection is joined to the room on the server, as far as the client knows.
    is_attached: bool,
    /// A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next.
    is_accepted: bool,
    joined_once: bool,
    /// The user channel was taken away on the server: its place is no use in the channel that replaces it.
    place_lost: bool,
    ready_waiters: Vec<ReadyWaiter>,

    is_rejoining: bool,
    /// True while the client waits for this room to be joined again, among the others (see `Core::resume_rooms`).
    pub(crate) is_in_round: bool,
    rejoin_delay: Duration,
    /// When a join that failed is tried again, if it is.
    rejoin_at: Option<Duration>,

    is_syncing: bool,
    sync_waiters: Vec<oneshot::Sender<Result<(), Error>>>,
    /// The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a join). The
    /// sync goes out as soon as the join is over.
    sync_once_joined: bool,

    /// True while the app is too far behind for this room's updates to be queued. The room asks for a snapshot once it has
    /// caught up.
    is_skipping: bool,
    /// When the room last asked for that snapshot, until one was given to the app.
    snapshot_asked_at: Option<Duration>,

    pages: Pages,
}

/// The pages of history that follow one another.
#[derive(Default)]
struct Pages {
    /// The next page ends before this history position. It is the oldest kept event the app has been given in the incarnation
    /// named beside it.
    before: u64,
    incarnation: Option<String>,
    /// Counts the times a snapshot set `before` anew. A page asked for before such a reset does not move it afterwards.
    resets: u64,
    /// The calls wait for their turn, so that each reads `before` after the one before it has moved it: two at once would ask
    /// for the same page.
    waiting: VecDeque<PageCall>,
    is_reading: bool,
}

/// Waits for the first snapshot.
struct ReadyWaiter {
    deadline: Duration,
    command_id: String,
    call: ReadyCall,
}

enum ReadyCall {
    /// The join that is under way.
    Join,
    App(oneshot::Sender<Result<(), Error>>),
}

/// The least the members take in a message: 20 bytes each and the texts, in any format.
fn least_size(members: &[Member]) -> usize {
    members.iter().map(|member| 20 + member.player.len() + member.role.as_ref().map_or(0, String::len)).sum()
}

impl RoomCore {
    fn new(key: Arc<str>, join_data: Option<Arc<RawValue>>, options: &Options, now: Duration) -> Self {
        let ordering = OrderingOptions {
            gap_wait: options.gap_wait,
            sync_interval: options.sync_interval,
            sync_retry: SYNC_RETRY,
            max_buffered: MAX_BUFFERED,
            max_buffered_bytes: options.max_waiting_bytes(),
        };
        let nobody = Member { player: String::new(), role: None, status: PresenceStatus::Online };
        Self {
            key,
            handles: 0,
            join_data,
            is_permanent: false,
            engine: OrderingEngine::new(ordering, now),
            snapshot: Snapshot { view: Data::default(), members: Arc::default(), you: nobody, history_gap: false },
            members_size: 0,
            max_members_size: options.max_incoming_message_bytes as usize,
            closed_reason: None,
            queues: BTreeMap::new(),
            max_pending_updates: options.max_pending_updates,
            max_pending_bytes: options.max_waiting_bytes(),
            first_queue: None,
            joining: None,
            is_attached: false,
            is_accepted: false,
            joined_once: false,
            place_lost: false,
            ready_waiters: Vec::new(),
            is_rejoining: false,
            is_in_round: false,
            rejoin_delay: options.reconnect_delay,
            rejoin_at: None,
            is_syncing: false,
            sync_waiters: Vec::new(),
            sync_once_joined: false,
            is_skipping: false,
            snapshot_asked_at: None,
            pages: Pages::default(),
        }
    }

    pub(crate) fn user_channel(key: Arc<str>, options: &Options, now: Duration) -> Self {
        let first = 0;
        Self {
            is_permanent: true,
            queues: BTreeMap::from([(first, Queue::default())]),
            first_queue: Some(first),
            ..Self::new(key, None, options, now)
        }
    }

    fn is_closed(&self) -> bool {
        self.closed_reason.is_some()
    }

    /// True when the server takes a command from this connection now, as far as the client knows. An app that is given the
    /// snapshot of a join can send at once: the snapshot comes before the reply.
    pub(crate) fn takes_commands(&self) -> bool {
        self.is_attached || self.is_accepted
    }

    pub(crate) fn disconnected(&mut self) {
        self.detach();
        self.rejoin_at = None; // the reconnect joins again
        self.sync_once_joined = false; // and that join names the place
    }

    fn detach(&mut self) {
        self.is_attached = false;
        self.is_accepted = false;
    }

    /// Whether so many updates more may be queued, of one message of `size` bytes: they fit under the limits with every reader,
    /// or nothing waits there (so that a snapshot with more replayed events than the limit is not held back for good).
    fn has_room(&self, updates: usize, size: usize) -> bool {
        self.queues.values().all(|queue| {
            let fits = queue.len() + updates <= self.max_pending_updates
                && queue.bytes() + size as u64 <= self.max_pending_bytes;
            queue.len() == 0 || fits
        })
    }

    /// True once every reader has worked off at least half of what may wait.
    fn has_caught_up(&self) -> bool {
        self.queues
            .values()
            .all(|queue| queue.len() <= self.max_pending_updates / 2 && queue.bytes() <= self.max_pending_bytes / 2)
    }

    /// Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the largest
    /// message the client accepts is none that a room can have: the member is left out of it then, until a snapshot has them.
    fn keep(&mut self, changed: &Member) {
        let (same, mut members): (Vec<_>, Vec<_>) =
            self.snapshot.members.iter().cloned().partition(|other| other.player == changed.player);
        self.members_size -= least_size(&same);
        let size = least_size(std::slice::from_ref(changed));
        if changed.status != PresenceStatus::Left && self.members_size + size <= self.max_members_size {
            members.push(changed.clone());
            self.members_size += size;
        }
        self.snapshot.members = members.into();
        if self.snapshot.you.player == changed.player {
            self.snapshot.you = changed.clone();
        }
    }

    /// The first moment at which `tick_room` has something to do, if nothing arrives before.
    pub(crate) fn next_deadline(&self, is_connected: bool) -> Option<Duration> {
        let waiter = self.ready_waiters.iter().map(|waiter| waiter.deadline).min();
        if self.is_closed() || !is_connected {
            return waiter;
        }
        if !self.is_attached {
            return earliest([waiter, self.rejoin_at]);
        }
        // Before the first try, the app's readers say when they have caught up.
        let is_waiting = self.is_skipping && !self.is_syncing;
        let asks_again = self.snapshot_asked_at.filter(|_| is_waiting).map(|at| at + SNAPSHOT_RETRY);
        earliest([waiter, self.engine.next_tick(), asks_again])
    }
}

/// What the app calls.
impl Core {
    /// Joins a room, and answers once it has its first snapshot. It returns the room, the number of its new reader, and whom to
    /// wait for: nobody when the room is joined already. The room and its reader each count as a handle.
    ///
    /// Calls for the same room share one join, made with what the first of them gave.
    #[expect(clippy::type_complexity, reason = "it has one caller, which takes it apart")]
    pub(crate) fn join(
        &mut self,
        key: String,
        options: JoinOptions,
    ) -> Result<(RoomId, u64, Option<oneshot::Receiver<Result<(), Error>>>), Error> {
        if let Some((id, _)) = self.room_of(&key) {
            let reader = self.add_reader(id);
            let room = self.rooms.get_mut(&id).ok_or(Error::NotConnected)?;
            room.handles += 1;
            let waiting = room.joining.as_mut().map(|calls| {
                let (call, answer) = oneshot::channel();
                calls.push(call);
                answer
            });
            return Ok((id, reader, waiting));
        }
        if !self.is_connected() {
            return Err(Error::NotConnected);
        }

        let key: Arc<str> = key.into();
        let id = self.new_number();
        let now = self.now();
        let (call, answer) = oneshot::channel();
        let data = options.data.map(Arc::from);
        let mut room = RoomCore::new(key.clone(), data.clone(), &self.options, now);
        room.handles = 1;
        room.joining = Some(vec![call]);
        self.rooms.insert(id, room);
        self.by_key.insert(key.clone(), id);
        let reader = self.add_reader(id);

        // A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an
        // earlier join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join
        // would end this membership, while the room here believes it is joined. The copy already sent is ahead of this join and
        // does no harm.
        for number in self.numbers_of(|request| matches!(request.purpose, Purpose::Leave(_)) && request.key == key) {
            self.finish(number, Err(Error::NotConnected));
        }
        let body = RequestBody {
            create: Some(options.create),
            options: options.settings.as_deref(),
            data: data.as_deref(),
            ..RequestBody::default()
        };
        self.request(Purpose::Join(id), &key, "sys/join", self.options.request_timeout, body);
        Ok((id, reader, Some(answer)))
    }

    pub(crate) fn add_handle(&mut self, id: RoomId) {
        if let Some(room) = self.rooms.get_mut(&id) {
            room.handles += 1;
        }
    }

    /// For when the app lets go of a `Room` or an `Updates`. After the last one the room is left: nobody could tell the client
    /// to do so any more.
    pub(crate) fn release(&mut self, id: RoomId) {
        let Some(room) = self.rooms.get_mut(&id).filter(|room| !room.is_permanent) else { return };
        room.handles -= 1;
        if room.handles > 0 {
            return;
        }
        if room.joining.is_some() {
            self.finish_join(id, &Err(Error::OutcomeUnknown { command_id: String::new() }));
        } else {
            self.leave(id, None);
        }
        self.rooms.remove(&id);
    }

    pub(crate) fn command(
        &mut self,
        id: RoomId,
        name: &str,
        data: Option<&RawValue>,
        call: oneshot::Sender<Result<Data, Error>>,
    ) {
        match self.open_room(id) {
            Err(error) => self.answer(call, Err(error)),
            Ok((key, ri)) => {
                let body = RequestBody { ri, d: data, ..RequestBody::default() };
                let timeout = self.options.request_timeout;
                self.request(Purpose::Command(id, call), &key, &format!("cmd/{name}"), timeout, body);
            }
        }
    }

    pub(crate) fn command_without_reply(
        &mut self,
        id: RoomId,
        name: &str,
        data: Option<&RawValue>,
    ) -> Result<(), Error> {
        let (_, ri) = self.open_room(id)?;
        self.send(id, &format!("cmd/{name}"), RequestBody { ri, d: data, ..RequestBody::default() })
    }

    pub(crate) fn sync_now(&mut self, id: RoomId, call: oneshot::Sender<Result<(), Error>>) -> Result<(), Error> {
        self.open_room(id)?;
        self.sync(id, false, Some(call));
        Ok(())
    }

    pub(crate) fn leave(&mut self, id: RoomId, call: Option<oneshot::Sender<()>>) {
        let Some(room) = self.rooms.get(&id) else { return };
        let was_open = !room.is_closed();
        let key = room.key.clone();
        self.close_room(id, ClosedInfo { reason: ClosedReason::Left, message: None }, false);
        if was_open && self.is_connected() {
            self.request(Purpose::Leave(call), &key, "sys/leave", LEAVE_TIMEOUT, RequestBody::default());
        } else if let Some(call) = call {
            self.answer(call, ());
        }
    }

    /// Waits for the user channel's first snapshot: pages without a position continue from where it starts. Where the server
    /// offers no channel, none would come.
    pub(crate) fn wait_for_user_channel(&mut self, call: oneshot::Sender<Result<(), Error>>) {
        if self.is_connected() && self.user_channel_offered {
            self.when_ready(self.user_room, String::new(), ReadyCall::App(call));
        } else {
            self.answer(call, Err(Error::NotConnected));
        }
    }

    /// What a command to an open room needs: its key and its incarnation.
    fn open_room(&self, id: RoomId) -> Result<(Arc<str>, Option<String>), Error> {
        let Some(room) = self.rooms.get(&id) else { return Err(Error::NotConnected) };
        if let Some(reason) = room.closed_reason {
            return Err(Error::RoomClosed { reason });
        }
        if !self.is_connected() {
            return Err(Error::NotConnected);
        }
        Ok((room.key.clone(), room.engine.incarnation().map(str::to_owned)))
    }

    /// The reply of a command, or the error it ended with. Some errors also mean that the room is gone.
    pub(crate) fn command_result(&mut self, id: RoomId, outcome: Outcome) -> Outcome {
        let reply = outcome?;
        if reply.status == Status::Error {
            let reason = match reply.code() {
                "room-not-found" | "stale-room" => Some(ClosedReason::Lost),
                "not-member" => Some(ClosedReason::Removed),
                _ => None,
            };
            if let Some(reason) = reason {
                self.close_room(id, ClosedInfo { reason, message: None }, true);
            }
        }
        reply.error().map_or(Ok(reply), Err)
    }
}

/// Pages of history.
impl Core {
    pub(crate) fn history(
        &mut self,
        id: RoomId,
        options: HistoryOptions,
        answer: oneshot::Sender<Result<HistoryPage, Error>>,
    ) {
        if let Err(error) = self.open_room(id) {
            self.answer(answer, Err(error));
            return;
        }
        let call = PageCall { options, answer, continues: None };
        // A page from a position the app names depends on no other page.
        if options.before.is_some() {
            self.read_page(id, call);
            return;
        }
        let Some(room) = self.rooms.get_mut(&id) else { return };
        if room.pages.waiting.len() >= MAX_PENDING {
            let message = format!("{MAX_PENDING} pages are waiting already");
            self.answer(call.answer, Err(Error::NotSent { message }));
            return;
        }
        // Pages without a position follow one another, so the calls take turns: each starts when the one before it is over,
        // whatever its outcome.
        room.pages.waiting.push_back(call);
        if !room.pages.is_reading {
            self.start_page(id);
        }
    }

    /// Starts the page whose turn it is.
    pub(crate) fn start_page(&mut self, id: RoomId) {
        let Some(room) = self.rooms.get_mut(&id) else { return };
        let next = room.pages.waiting.pop_front();
        room.pages.is_reading = next.is_some();
        let Some(mut call) = next else { return };
        if call.answer.is_closed() {
            self.next_pages.push_back(id);
        } else if let Err(error) = self.open_room(id) {
            self.answer(call.answer, Err(error));
            self.next_pages.push_back(id);
        } else {
            call.continues = self.rooms.get(&id).map(|room| room.pages.resets);
            self.read_page(id, call);
        }
    }

    fn read_page(&mut self, id: RoomId, call: PageCall) {
        // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
        let Some(room) = self.rooms.get(&id) else { return };
        let ri = room.engine.incarnation().map(str::to_owned);
        let goes_on = call.continues.is_some() && ri.is_some() && room.pages.incarnation == ri;
        let before = if goes_on { Some(room.pages.before) } else { call.options.before };
        let body = RequestBody { ri, before, limit: call.options.limit, ..RequestBody::default() };
        let key = room.key.clone();
        self.request(Purpose::Page(id, call), &key, "sys/history", self.options.request_timeout, body);
    }

    pub(crate) fn page_answered(&mut self, id: RoomId, call: PageCall, outcome: Outcome) {
        let result = self.command_result(id, outcome);
        if let Some(room) = self.rooms.get_mut(&id).filter(|_| call.continues.is_some()) {
            // A snapshot that set the starting point anew while this page was on its way wins: the page is returned, and does
            // not move where the next ones continue.
            if let (Ok(reply), true) = (&result, call.continues == Some(room.pages.resets)) {
                if reply.next > 0 {
                    room.pages.before = reply.next;
                } else if let Some(oldest) = reply.events.first() {
                    room.pages.before = oldest.h;
                }
            }
            self.next_pages.push_back(id);
        }
        let page = result.map(|reply| HistoryPage {
            more: reply.next > 0,
            events: reply.events.into_iter().map(|kept| kept.into_event(false)).collect(),
        });
        self.answer(call.answer, page);
    }
}

/// The app's readers.
impl Core {
    /// A new reader of a room. It gets the snapshot there is first.
    pub(crate) fn add_reader(&mut self, id: RoomId) -> u64 {
        let number = self.new_number();
        if let Some(room) = self.rooms.get_mut(&id) {
            room.handles += 1;
            let mut queue = Queue::default();
            if room.is_closed() {
                self.wakers.extend(queue.end());
            } else if room.engine.is_ready() {
                self.wakers.extend(queue.push(Update::Snapshot(room.snapshot.clone()), 0));
            }
            room.queues.insert(number, queue);
        }
        number
    }

    /// A reader of the user channel: the first gets what has come since the first connection.
    pub(crate) fn add_user_reader(&mut self) -> u64 {
        let first = self.rooms.get_mut(&self.user_room).and_then(|room| room.first_queue.take());
        first.unwrap_or_else(|| self.add_reader(self.user_room))
    }

    pub(crate) fn remove_reader(&mut self, id: RoomId, number: u64) {
        if let Some(room) = self.rooms.get_mut(&id) {
            room.queues.remove(&number);
            self.has_read(id);
            self.release(id);
        }
    }

    pub(crate) fn queue(&mut self, id: RoomId, number: u64) -> Option<&mut Queue<Update>> {
        self.rooms.get_mut(&id)?.queues.get_mut(&number)
    }

    /// For when a reader has taken an update: a room that skips ahead may go on.
    pub(crate) fn has_read(&mut self, id: RoomId) {
        let may_go_on = |room: &RoomCore| room.is_skipping && room.snapshot_asked_at.is_none() && room.has_caught_up();
        if self.rooms.get(&id).is_some_and(may_go_on) {
            let now = self.now();
            self.tick_room(id, now);
        }
    }

    /// Gives every reader an update. `size` is its share of the bytes of the message it came in.
    fn tell(&mut self, id: RoomId, update: &Update, size: usize) {
        if let Some(room) = self.rooms.get_mut(&id) {
            for queue in room.queues.values_mut() {
                self.wakers.extend(queue.push(update.clone(), size));
            }
        }
    }

    /// For when nothing more comes: the readers get what waits, and then the end.
    fn end_readers(&mut self, id: RoomId) {
        if let Some(room) = self.rooms.get_mut(&id) {
            for queue in room.queues.values_mut() {
                self.wakers.extend(queue.end());
            }
        }
    }
}

/// Joining.
impl Core {
    pub(crate) fn join_answered(&mut self, id: RoomId, command_id: String, outcome: Outcome) {
        if self.rooms.get(&id).is_none_or(|room| room.joining.is_none()) {
            return;
        }
        let accepted = outcome.and_then(|reply| reply.error().map_or(Ok(()), Err));
        if accepted.is_err() {
            self.finish_join(id, &accepted);
            return;
        }
        self.joined(id);
        // The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks for one
        // with a sync (see `OrderingEngine::expect_baseline`); this waits for whichever arrives.
        self.when_ready(id, command_id, ReadyCall::Join);
    }

    fn finish_join(&mut self, id: RoomId, result: &Result<(), Error>) {
        let Some(room) = self.rooms.get_mut(&id) else { return };
        let Some(calls) = room.joining.take() else { return };
        if let Err(error) = result {
            let is_unknown = matches!(error, Error::OutcomeUnknown { .. }) && !room.is_closed();
            let key = room.key.clone();
            self.close_room(id, ClosedInfo { reason: ClosedReason::Removed, message: None }, false);

            // The server may have this connection in the room all the same: the reply was lost, or no snapshot followed it. Stop
            // the room's events from coming here. A gateway that never saw the join answers "left" as well.
            if is_unknown && self.is_connected() {
                self.request(Purpose::Leave(None), &key, "sys/leave", LEAVE_TIMEOUT, RequestBody::default());
            }
        }
        for call in calls {
            self.answer(call, result.clone());
        }
    }

    /// For when the server has accepted a join.
    fn joined(&mut self, id: RoomId) {
        let now = self.now();
        let Some(room) = self.rooms.get_mut(&id) else { return };
        room.is_attached = true;
        room.place_lost = false;
        room.joined_once = true;
        room.rejoin_delay = self.options.reconnect_delay;
        room.rejoin_at = None;
        room.engine.expect_baseline(now);
        let syncs = std::mem::take(&mut room.sync_once_joined);
        let key = room.key.clone();
        self.watch_engine(id);
        // What waited for the room goes out now, under its original command ids.
        self.send_waiting_commands(Some(&key));
        if syncs {
            self.sync(id, false, None);
        }
    }

    /// Answers once the first snapshot has been processed, or once there will be none: the room has closed, or no snapshot
    /// arrives within the request timeout.
    fn when_ready(&mut self, id: RoomId, command_id: String, call: ReadyCall) {
        let deadline = self.now() + self.options.request_timeout;
        let Some(room) = self.rooms.get_mut(&id) else { return };
        if room.engine.is_ready() {
            self.is_ready(id, call, Ok(()));
        } else if let Some(reason) = room.closed_reason {
            self.is_ready(id, call, Err(Error::RoomClosed { reason }));
        } else {
            room.ready_waiters.push(ReadyWaiter { deadline, command_id, call });
            self.wake(deadline);
        }
    }

    fn is_ready(&mut self, id: RoomId, call: ReadyCall, result: Result<(), Error>) {
        match call {
            ReadyCall::Join => self.finish_join(id, &result),
            ReadyCall::App(call) => self.answer(call, result),
        }
    }

    /// Forgets the calls that the app has stopped waiting for. Without this, they would pile up until the sync is over or the
    /// snapshot arrives.
    pub(crate) fn forget_given_up(&mut self) {
        for room in self.rooms.values_mut() {
            room.sync_waiters.retain(|call| !call.is_closed());
            room.ready_waiters.retain(|waiter| !matches!(&waiter.call, ReadyCall::App(call) if call.is_closed()));
        }
    }

    /// How many calls wait for a sync or for the first snapshot of a room.
    #[cfg(test)]
    pub(crate) fn waiting_calls(&self) -> usize {
        self.rooms.values().map(|room| room.sync_waiters.len() + room.ready_waiters.len()).sum()
    }

    fn finish_ready_waiters(&mut self, id: RoomId, result: &Result<(), Error>) {
        let waiters = self.rooms.get_mut(&id).map(|room| std::mem::take(&mut room.ready_waiters));
        for waiter in waiters.into_iter().flatten() {
            self.is_ready(id, waiter.call, result.clone());
        }
    }
}

/// Joining again.
impl Core {
    /// True once the server has accepted a join, also while the first snapshot is still on its way. The user channel is joined
    /// on every connection to a server that offers it: another would refuse the join.
    pub(crate) fn needs_rejoin(&self, id: RoomId) -> bool {
        self.rooms.get(&id).is_some_and(|room| {
            let is_wanted = if room.is_permanent { self.user_channel_offered } else { room.joined_once };
            is_wanted && !room.is_closed() && !room.is_attached
        })
    }

    /// Joins again after a reconnect. The server keeps the seat and sends a fresh snapshot.
    pub(crate) fn rejoin(&mut self, id: RoomId) {
        if !self.needs_rejoin(id) {
            return;
        }
        let Some(room) = self.rooms.get_mut(&id).filter(|room| !room.is_rejoining) else { return };
        room.is_rejoining = true;

        // The room is told where this client is in its history, so that the snapshot of the join carries the kept events it
        // missed. A client that has seen no kept event names no place.
        //
        // The user channel always names a place, so that it gets every notice kept while it was away. Without one (a new
        // client, or a channel that was taken away) it is 0: everything the channel still keeps.
        let mut position = room.engine.current();
        if room.is_permanent {
            if room.place_lost {
                position = Position::default();
            }
            position.h.get_or_insert(0);
        }
        let data = room.join_data.clone();
        let key = room.key.clone();
        let body = RequestBody {
            create: Some(false),
            data: data.as_deref(),
            ri: position.h.and(position.stream).map(|stream| stream.ri),
            h: position.h,
            ..RequestBody::default()
        };
        self.request(Purpose::Rejoin(id), &key, "sys/join", self.options.request_timeout, body);
    }

    #[expect(clippy::match_same_arms, reason = "each has a reason of its own")]
    pub(crate) fn rejoin_answered(&mut self, id: RoomId, outcome: Outcome) {
        match outcome {
            // This connection will never take the join: its QoS is more than the server accepts. Another try on it could not
            // succeed, and each one would make a new request only to fail it. The room stays as it is, and the next connection,
            // whose server may accept more, joins again.
            Err(Error::NotSent { .. }) => {}
            // No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again later.
            Err(_) => self.rejoin_later(id),
            Ok(reply) if reply.status == Status::Ok => self.joined(id),
            Ok(reply) if reply.code() == "room-not-found" => {
                self.close_room(id, ClosedInfo { reason: ClosedReason::Lost, message: None }, true);
            }
            Ok(reply) if reply.status == Status::Rejected || reply.code() == "not-member" => {
                self.close_room(id, ClosedInfo { reason: ClosedReason::Removed, message: reply.reason }, true);
            }
            // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
            Ok(_) => self.rejoin_later(id),
        }
        if let Some(room) = self.rooms.get_mut(&id) {
            room.is_rejoining = false;
            if std::mem::take(&mut room.is_in_round) {
                self.one_has_rejoined();
            }
        }
    }

    /// Schedules another join, a little later each time.
    fn rejoin_later(&mut self, id: RoomId) {
        let now = self.now();
        let is_connected = self.is_connected();
        let is_asked = |room: &&mut RoomCore| is_connected && !room.is_closed() && !room.is_attached;
        let Some(delay) = self.rooms.get_mut(&id).filter(is_asked).map(|room| room.rejoin_delay) else { return };
        let at = now + self.spread(delay);
        if let Some(room) = self.rooms.get_mut(&id) {
            room.rejoin_at = Some(at);
            room.rejoin_delay = (delay * 2).min(self.options.max_reconnect_delay);
        }
        self.wake(at);
    }

    /// For when the gateway answered a command with "not-joined": it does not know this connection is in the room. The room
    /// joins again, unless a join is already waiting for its next try. Its commands are sent again once it is back.
    pub(crate) fn not_joined(&mut self, id: RoomId) {
        // Detached, so that a join which fails for a passing reason is tried again (see `rejoin_later`).
        if let Some(room) = self.rooms.get_mut(&id) {
            room.detach();
            if room.rejoin_at.is_none() {
                self.rejoin(id);
            }
        }
    }
}

/// The end of a room.
impl Core {
    pub(crate) fn close_room(&mut self, id: RoomId, info: ClosedInfo, tells: bool) {
        let Some(room) = self.rooms.get_mut(&id).filter(|room| !room.is_closed()) else { return };
        room.detach();
        if room.is_permanent {
            // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it anew.
            // Its readers stay. Its place belonged to the channel that is gone: the next join asks for the new one's kept
            // notices from the start.
            room.place_lost = true;
            self.rejoin_later(id);
            return;
        }

        let reason = info.reason;
        room.closed_reason = Some(reason);
        let key = room.key.clone();
        self.forget(id, &key, reason);
        self.finish_ready_waiters(id, &Err(Error::RoomClosed { reason }));
        if tells {
            self.tell(id, &Update::Closed(info), 0);
        }
        self.end_readers(id);
    }

    /// Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to the very
    /// command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were still waiting to
    /// be sent.
    fn forget(&mut self, id: RoomId, key: &Arc<str>, reason: ClosedReason) {
        if self.by_key.get(key) == Some(&id) {
            self.by_key.remove(key);
        }
        let is_abandoned = |request: &crate::requests::PendingRequest| {
            let stays = if request.purpose.is_command() {
                request.may_have_arrived
            } else {
                matches!(request.purpose, Purpose::Leave(_))
            };
            request.key == *key && !stays
        };
        for number in self.numbers_of(is_abandoned) {
            self.finish(number, Err(Error::RoomClosed { reason }));
        }
    }

    /// For when the client is closed for good.
    pub(crate) fn end_room_with_client(&mut self, id: RoomId) {
        self.finish_ready_waiters(id, &Err(Error::NotConnected));
        self.finish_join(id, &Err(Error::NotConnected));
        self.end_readers(id);
    }
}

/// What arrives.
impl Core {
    pub(crate) fn receive_in_room(&mut self, id: RoomId, message: Message) {
        let now = self.now();
        let is_connected = self.is_connected();
        let Some(room) = self.rooms.get_mut(&id) else { return };
        let actions = match message {
            Message::Event(event) => room.engine.receive_event(event, now),
            Message::Snapshot(snapshot) => {
                room.is_accepted |= is_connected;
                room.engine.receive_snapshot(Arc::new(snapshot), now)
            }
            Message::Closed(info) => return self.close_room(id, info, true),
            Message::Reply(_) => return,
        };
        self.apply(id, actions);
    }

    fn apply(&mut self, id: RoomId, actions: Vec<Action>) {
        for action in actions {
            match action {
                Action::Give(event) => self.give(id, event),
                Action::Show(applied) => self.show(id, applied),
                // The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick. In the
                // middle of a join the gateway would refuse a sync, so it waits for the join to end.
                Action::Sync => match self.rooms.get_mut(&id) {
                    Some(room) if !room.is_attached => room.sync_once_joined = true,
                    _ => self.sync(id, false, None),
                },
            }
        }
        self.watch_engine(id);
    }

    /// For when the engine may want to be asked sooner than before.
    fn watch_engine(&mut self, id: RoomId) {
        let moment = self.rooms.get(&id).filter(|room| room.is_attached).and_then(|room| room.engine.next_tick());
        if let Some(moment) = moment {
            self.wake(moment);
        }
    }

    fn show(&mut self, id: RoomId, applied: AppliedSnapshot) {
        let AppliedSnapshot { snapshot: message, replayed, history_gap, place } = applied;
        let snapshot = Snapshot {
            view: message.view.clone(),
            members: message.members.clone(),
            you: message.you.clone(),
            history_gap,
        };
        let Some(room) = self.rooms.get_mut(&id) else { return };
        room.snapshot = snapshot.clone();
        room.members_size = least_size(&message.members);

        // Pages of history asked for without a position end before what the app has been given: after a first snapshot, a new
        // incarnation or a gap, that is where this snapshot's events begin.
        if history_gap || room.pages.incarnation.as_ref() != Some(&message.stream.ri) {
            room.pages.resets += 1;
            room.pages.incarnation = Some(message.stream.ri.clone());
            room.pages.before = replayed.first().map_or(message.h + 1, |oldest| oldest.h);
        }

        // The kept events the app missed come first, then the state as it is now. They are queued together or not at all.
        let updates = replayed.len() + 1;
        room.is_skipping = !room.has_room(updates, message.size);
        if room.is_skipping {
            // Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and told of no
            // gap leaves no debt: naming an older place for it would replay events the client never missed.
            if !replayed.is_empty() || history_gap {
                room.engine.history_not_given(place + 1);
            }
            self.start_skipping(id);
        } else {
            room.snapshot_asked_at = None;
            let share = message.size.div_ceil(updates);
            for kept in replayed {
                self.tell(id, &Update::Event(kept.into_event(true)), share);
            }
            self.tell(id, &Update::Snapshot(snapshot), share);
        }
        self.finish_ready_waiters(id, &Ok(()));
    }

    fn give(&mut self, id: RoomId, event: EventMessage) {
        let Some(room) = self.rooms.get_mut(&id) else { return };
        let update = if event.name == PRESENCE_EVENT {
            let Some(member) = read_member(event.data.as_str()) else { return };
            room.keep(&member);
            Update::Presence(member)
        } else if event.name.starts_with('$') {
            return;
        } else {
            Update::Event(Event {
                name: event.name,
                data: event.data,
                seq: Some(event.seq),
                history_position: Some(event.h).filter(|h| *h > 0),
                replayed: false,
            })
        };

        // When the app is so far behind that the update may not be queued, the room starts skipping: it keeps following its
        // stream, so its members stay current, but tells the app nothing until a snapshot can be handed to it. What the app
        // sees is what it sees after a reconnect: events, then a snapshot that carries the effects of the events it missed, then
        // the events after it.
        if !room.is_skipping && room.has_room(1, event.size) {
            self.tell(id, &update, event.size);
            return;
        }
        // The app is owed an event that the room keeps: the engine then names a place before it, and the snapshot the room
        // carries on from replays it.
        if event.h > 0 {
            room.engine.history_not_given(event.h);
        }
        if !std::mem::replace(&mut room.is_skipping, true) {
            self.start_skipping(id);
        }
    }

    /// Makes sure that `tick_room` is called once the app has caught up: by its readers (see `has_read`), or here.
    fn start_skipping(&mut self, id: RoomId) {
        let Some(room) = self.rooms.get(&id) else { return };
        if let Some(asked_at) = room.snapshot_asked_at {
            self.wake(asked_at + SNAPSHOT_RETRY);
        } else if room.has_caught_up() {
            let now = self.now();
            self.wake(now);
        }
    }
}

/// Time, and syncs with the server.
impl Core {
    pub(crate) fn tick_room(&mut self, id: RoomId, now: Duration) {
        let Some(room) = self.rooms.get_mut(&id) else { return };
        let (late, waiting) = std::mem::take(&mut room.ready_waiters).into_iter().partition(|w| now >= w.deadline);
        room.ready_waiters = waiting;
        let late: Vec<ReadyWaiter> = late;
        for waiter in late {
            self.is_ready(id, waiter.call, Err(Error::OutcomeUnknown { command_id: waiter.command_id }));
        }

        let is_connected = self.is_connected();
        let Some(room) = self.rooms.get_mut(&id).filter(|room| is_connected && !room.is_closed()) else { return };
        if room.is_attached {
            let may_ask = !room.is_syncing && room.snapshot_asked_at.is_none_or(|at| now >= at + SNAPSHOT_RETRY);
            if room.is_skipping && may_ask {
                // Once the app has caught up with what was queued: get the state as it is now, and carry on from there. Until
                // then, its readers say when that is.
                room.snapshot_asked_at = room.has_caught_up().then_some(now);
                if room.snapshot_asked_at.is_some() {
                    self.wake(now + SNAPSHOT_RETRY);
                    self.sync(id, true, None);
                }
            }
            if self.rooms.get_mut(&id).is_some_and(|room| room.engine.tick(now)) {
                self.apply(id, vec![Action::Sync]);
            } else {
                self.watch_engine(id);
            }
        } else if room.rejoin_at.take_if(|at| now >= *at).is_some() {
            // A join that failed for a passing reason is tried again while the connection stays up. Without this the room would
            // stay detached, and silently stale, until the connection happened to drop.
            self.rejoin(id);
        }
    }

    /// Asks the server whether the client is where the room is; for a snapshot even when the client has every event, when
    /// `fresh` says so. The call is answered when the sync is over, whatever its outcome.
    pub(crate) fn sync(&mut self, id: RoomId, fresh: bool, call: Option<oneshot::Sender<Result<(), Error>>>) {
        let Some(room) = self.rooms.get_mut(&id).filter(|room| !room.is_closed() && room.is_attached) else {
            if let Some(call) = call {
                self.answer(call, Ok(()));
            }
            return;
        };
        room.sync_waiters.extend(call);
        if room.is_syncing {
            return;
        }
        room.is_syncing = true;

        let position = room.engine.current();
        let has_nothing = fresh || position.stream.is_none();
        let seq = if has_nothing { -1 } else { i64::try_from(position.seq).unwrap_or(i64::MAX) };
        let (ri, se) = position.stream.map(|stream| (stream.ri, stream.se)).unzip();
        let body = RequestBody { ri, se, seq: Some(seq), h: position.h, ..RequestBody::default() };
        let key = room.key.clone();
        self.request(Purpose::Sync(id), &key, "sys/sync", SYNC_TIMEOUT, body);
    }

    pub(crate) fn sync_answered(&mut self, id: RoomId, outcome: Outcome) {
        // Without a reply, the engine asks again.
        if let Ok(reply) = outcome {
            self.sync_replied(id, &reply);
        }
        if let Some(room) = self.rooms.get_mut(&id) {
            room.is_syncing = false;
            for call in std::mem::take(&mut room.sync_waiters) {
                self.answer(call, Ok(()));
            }
        }
        // It may have to ask again (see `next_deadline`).
        if self.rooms.get(&id).is_some_and(|room| room.is_skipping) {
            self.start_skipping(id);
        }
    }

    fn sync_replied(&mut self, id: RoomId, reply: &ReplyMessage) {
        let now = self.now();
        let Some(room) = self.rooms.get_mut(&id) else { return };
        match (reply.status, reply.code()) {
            (Status::Ok, "in-sync") => {
                let actions = room.engine.confirm_in_sync(now);
                self.apply(id, actions);
            }
            (Status::Ok, "resynced") => {
                let actions = room.engine.confirm_resynced(&reply.stream, reply.at, now);
                self.apply(id, actions);
            }
            (_, "room-not-found") => {
                self.close_room(id, ClosedInfo { reason: ClosedReason::Lost, message: None }, true);
            }
            (_, "not-member") => {
                self.close_room(id, ClosedInfo { reason: ClosedReason::Removed, message: None }, true);
            }
            (_, "not-joined") => {
                room.detach();
                self.rejoin(id);
            }
            _ => {}
        }
    }
}
