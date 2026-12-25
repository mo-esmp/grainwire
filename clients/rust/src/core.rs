use std::collections::{BTreeMap, HashMap, VecDeque};
use std::sync::{Arc, Mutex, PoisonError, Weak};
use std::task::Waker;
use std::time::Duration;

use bytes::Bytes;
use tokio::runtime;
use tokio::sync::{Notify, oneshot};
use tokio::task::AbortHandle;

use crate::clock::{Clock, SUSPENDED};
use crate::error::ConnectError;
use crate::mqtt::max_payload;
use crate::options::{Token, new_id, random_fraction};
use crate::ordering::earliest;
use crate::protocol::{
    Message, PLAYER_PROPERTY, PROTOCOL_PROPERTY, PROTOCOL_VERSION, ReplyMessage, RequestBody, Status, USER_CHANNEL_KEY,
    USER_CHANNEL_PROPERTY, inbox_topic, read_message,
};
use crate::queue::Queue;
use crate::requests::{MAX_PENDING, Outcome, PendingRequest, Purpose};
use crate::room_core::RoomCore;
use crate::transport::{Accepted, Connection, Listener, Transport};
use crate::{ClientState, Error, Options};

/// How many of the app's messages a connection takes while the ones before them wait for the network or the server.
const MAX_UNSENT: usize = 1000;
/// MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires.
const TOKEN_EXPIRED: u8 = 0xA0;
/// How long the server may take to answer when the connection is checked, and how long an attempt to connect may last before
/// `resume` gives it up for a new one.
const CHECK_TIMEOUT: Duration = Duration::from_secs(3);
/// Moments the client waits for are rounded up to this, so that things that wait for nearly the same one wake the computer
/// once.
const WAKE_PRECISION: Duration = Duration::from_millis(100);
/// How many changes of the state may wait for a reader of the app. A longer list is of no use to anyone.
const MAX_STATES: usize = 1000;

/// Names a room of this client. Each join of a room gets a new one.
pub(crate) type RoomId = u64;

/// The client as its tasks and the app's handles share it.
///
/// One lock guards all of its state, the rooms included, and nothing waits while it is held. What could run code of others (a
/// reader to wake, a caller to answer) happens once the lock is let go.
pub(crate) struct Shared {
    core: Mutex<Core>,
    /// Tells the task that waits for the alarm that it has moved.
    moved: Notify,
    runtime: runtime::Handle,
}

/// What is done once the lock is let go.
type Effect = Box<dyn FnOnce() + Send>;

impl Shared {
    /// It is called within a runtime, on which the client then runs.
    pub(crate) fn new(options: Options, transport: Box<dyn Transport>, clock: Clock) -> Arc<Self> {
        Arc::new_cyclic(|shared| Self {
            core: Mutex::new(Core::new(shared.clone(), options, transport, clock)),
            moved: Notify::new(),
            runtime: runtime::Handle::current(),
        })
    }

    /// Does something with the client's state.
    pub(crate) fn with<T>(&self, work: impl FnOnce(&mut Core) -> T) -> T {
        let mut core = self.core.lock().unwrap_or_else(PoisonError::into_inner);
        let result = work(&mut core);
        core.work_off();
        let wakers = std::mem::take(&mut core.wakers);
        let effects = std::mem::take(&mut core.effects);
        let has_moved = std::mem::take(&mut core.alarm_has_moved);
        drop(core);

        if has_moved {
            self.moved.notify_one();
        }
        wakers.into_iter().for_each(Waker::wake);
        for effect in effects {
            effect();
        }
        result
    }

    /// Makes the first connection.
    pub(crate) async fn start(self: &Arc<Self>) -> Result<(), Error> {
        let (answer, started) = oneshot::channel();
        self.with(|core| core.start(answer));
        self.runtime.spawn(keep_time(self.clone()));
        started.await.unwrap_or(Err(Error::NotConnected))
    }

    /// Gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the inbox.
    ///
    /// The attempt may be given up while it waits: the task is ended then.
    async fn establish(self: &Arc<Self>, number: u64) -> Result<Accepted, ConnectError> {
        let (token, username, client_id, qos) = self.with(|core| {
            let options = &core.options;
            (options.token.clone(), options.username.clone(), options.chosen_id().to_owned(), options.inbox_qos)
        });
        let password = match token {
            Token::None => None,
            Token::Fixed(token) => Some(token),
            Token::Provider(provider) => {
                Some(provider().await.map_err(|error| ConnectError::new("there is no token").caused_by(error))?)
            }
        };

        let connection = self.with(|core| core.new_connection(number)).ok_or_else(|| ConnectError::new("given up"))?;
        let answer = connection.open(&username, password.as_deref()).await?;
        check_protocol(&answer)?;
        connection.subscribe(&inbox_topic(&client_id), qos).await?;
        Ok(answer)
    }
}

/// Calls the client whenever something it waits for is due, until it is closed.
async fn keep_time(shared: Arc<Shared>) {
    while let Some(wait) = shared.with(Core::until_alarm) {
        tokio::select! {
            () = shared.moved.notified() => {}
            () = tokio::time::sleep(wait) => shared.with(Core::on_alarm),
        }
    }
}

/// Sees to it that nothing is sent or read in a protocol this client does not know. After a first connection the client keeps
/// trying, with its back-off: while servers are being updated, the next one may speak this version. A property can come more
/// than once: every value counts, whatever their order.
fn check_protocol(answer: &Accepted) -> Result<(), ConnectError> {
    let is_other = |(name, value): &&(String, String)| name == PROTOCOL_PROPERTY && value != PROTOCOL_VERSION;
    match answer.properties.iter().find(is_other) {
        Some((_, version)) => Err(ConnectError::new(format!(
            "the server speaks version {version} of the GrainWire protocol, and this client speaks version {PROTOCOL_VERSION}"
        ))),
        None => Ok(()),
    }
}

/// What a connection tells the client. What arrives on another than the current one is left out.
struct ConnectionListener {
    shared: Arc<Shared>,
    connection_id: u64,
}

impl Listener for ConnectionListener {
    fn received(&self, payload: Bytes) {
        if let Some((key, message)) = read_message(&payload) {
            self.shared.with(|core| core.receive(self.connection_id, &key, message));
        }
    }

    fn ended(&self, reason_code: Option<u8>) {
        self.shared.with(|core| core.connection_ended(self.connection_id, reason_code));
    }
}

/// The state of a client, and everything that changes it. `Client` is what the app sees of it. What it does for one room is in
/// `room_core.rs`.
pub(crate) struct Core {
    shared: Weak<Shared>,
    pub(crate) options: Options,
    transport: Box<dyn Transport>,
    clock: Clock,
    /// A number from 0 up to 1, for the spread of the reconnects.
    pub(crate) jitter: Box<dyn Fn() -> f64 + Send>,

    pub(crate) state: ClientState,
    state_queues: HashMap<u64, Queue<ClientState>>,
    pub(crate) player_id: Option<String>,

    /// Every room the app has a handle of, also those that have ended.
    pub(crate) rooms: BTreeMap<RoomId, RoomCore>,
    /// The rooms the client follows, by their keys.
    pub(crate) by_key: HashMap<Arc<str>, RoomId>,
    /// The user channel. It exists from the start, so that the app misses nothing; it is in `by_key` from the first connection
    /// whose server offers it.
    pub(crate) user_room: RoomId,
    pub(crate) user_channel_offered: bool,

    /// The requests that wait for a reply, oldest first, and their numbers by command id.
    pub(crate) pending: BTreeMap<u64, PendingRequest>,
    by_command: HashMap<String, u64>,
    pending_commands: usize,
    /// Numbers rooms, readers and requests.
    last_number: u64,

    /// The connection there is, or that is being made, and the number of the attempt that makes it.
    pub(crate) connection: Option<Arc<dyn Connection>>,
    connection_id: u64,
    /// The first connection, until it is made or has failed.
    starting: Option<Starting>,
    attempt: Option<Attempt>,
    /// The number of the last attempt.
    attempts: u64,
    /// When the next attempt begins, if one is planned.
    reconnect_at: Option<Duration>,
    /// The wait before the attempt after that.
    reconnect_delay: Duration,
    /// When the current connection was made.
    connected_at: Duration,
    /// The highest `QoS` the server of the current connection takes.
    server_max_qos: u8,
    /// Until when the server has to answer a check of the connection, if one is under way.
    check_until: Option<Duration>,
    /// How many rooms are being joined again after a (re)connect before the round is over; none when there is no round.
    rejoining: Option<usize>,

    /// The one moment the client waits for: that of the first thing that is due.
    alarm: Option<Duration>,
    alarm_has_moved: bool,
    /// Rooms whose next page of history is to be asked for before the lock is let go, and not on top of the caller's stack.
    pub(crate) next_pages: VecDeque<RoomId>,
    pub(crate) wakers: Vec<Waker>,
    effects: Vec<Effect>,
}

struct Starting {
    until: Duration,
    answer: oneshot::Sender<Result<(), Error>>,
}

/// An attempt to connect. What it comes to counts only while the client still holds it.
struct Attempt {
    number: u64,
    started_at: Duration,
    until: Duration,
    task: AbortHandle,
}

impl Core {
    fn new(shared: Weak<Shared>, options: Options, transport: Box<dyn Transport>, mut clock: Clock) -> Self {
        let user_room = 0;
        let user_channel = RoomCore::user_channel(Arc::from(USER_CHANNEL_KEY), &options, clock.now());
        Self {
            shared,
            transport,
            clock,
            jitter: Box::new(random_fraction),
            state: ClientState::Disconnected,
            state_queues: HashMap::new(),
            player_id: None,
            rooms: BTreeMap::from([(user_room, user_channel)]),
            by_key: HashMap::new(),
            user_room,
            user_channel_offered: false,
            pending: BTreeMap::new(),
            by_command: HashMap::new(),
            pending_commands: 0,
            last_number: 0,
            connection: None,
            connection_id: 0,
            starting: None,
            attempt: None,
            attempts: 0,
            reconnect_at: None,
            reconnect_delay: options.reconnect_delay,
            connected_at: Duration::ZERO,
            server_max_qos: 2,
            check_until: None,
            rejoining: None,
            alarm: None,
            alarm_has_moved: false,
            next_pages: VecDeque::new(),
            wakers: Vec::new(),
            effects: Vec::new(),
            options,
        }
    }

    /// What is left to do before the lock is let go.
    fn work_off(&mut self) {
        while let Some(id) = self.next_pages.pop_front() {
            self.start_page(id);
        }
    }

    /// Answers a call of the app once the lock is let go.
    pub(crate) fn answer<T: Send + 'static>(&mut self, call: oneshot::Sender<T>, answer: T) {
        self.effects.push(Box::new(move || drop(call.send(answer))));
    }

    pub(crate) fn new_number(&mut self) -> u64 {
        self.last_number += 1;
        self.last_number
    }

    pub(crate) fn now(&mut self) -> Duration {
        self.clock.now()
    }

    pub(crate) fn is_connected(&self) -> bool {
        self.state == ClientState::Connected
    }

    fn is_closed(&self) -> bool {
        self.state == ClientState::Disconnected && self.starting.is_none()
    }

    // Requests

    /// Sends a request. What happens when it is over depends on its purpose, and can happen before this returns. A command is
    /// held back until its room is joined.
    pub(crate) fn request(
        &mut self,
        purpose: Purpose,
        key: &Arc<str>,
        path: &str,
        timeout: Duration,
        body: RequestBody<'_>,
    ) {
        let now = self.now();
        let cmd = new_id();
        let payload = RequestBody { cmd: &cmd, ..body }.write();
        let topic = format!("rooms/{key}/{path}");
        let is_command = purpose.is_command();
        let refusal = if !self.is_connected() && !purpose.is_join() {
            Some(Error::NotConnected)
        } else if is_command && self.pending_commands >= MAX_PENDING {
            Some(Error::NotSent { message: format!("{MAX_PENDING} requests are waiting for a reply already") })
        } else {
            too_long(&topic, &payload).err()
        };
        if let Some(error) = refusal {
            self.settle(cmd, purpose, Err(error));
            return;
        }

        let number = self.new_number();
        let deadline = now + timeout;
        let request = PendingRequest {
            cmd: cmd.clone(),
            purpose,
            key: key.clone(),
            topic,
            payload,
            deadline,
            last_sent_at: now,
            may_have_arrived: false,
            sent_on: None,
        };
        let waits_for_room = self.waits_for_room(&request);
        self.pending_commands += usize::from(is_command);
        self.pending.insert(number, request);
        self.by_command.insert(cmd, number);
        self.wake(deadline);
        // A command this connection will never take is not kept waiting: publishing it says so.
        if !waits_for_room || self.never_sent().is_err() {
            self.publish(number);
        }
    }

    /// Stops waiting for a request, which may have reached the server.
    fn abandon(&mut self, number: u64) {
        if let Some(request) = self.pending.get(&number) {
            let command_id = request.cmd.clone();
            self.finish(number, Err(Error::OutcomeUnknown { command_id }));
        }
    }

    /// Abandons the requests that the app has stopped waiting for, and forgets its other calls that nobody waits for.
    pub(crate) fn abandon_given_up(&mut self) {
        self.forget_given_up();
        for number in self.numbers_of(|request| request.purpose.is_given_up()) {
            self.abandon(number);
        }
    }

    pub(crate) fn finish(&mut self, number: u64, outcome: Outcome) {
        if let Some(request) = self.pending.remove(&number) {
            self.by_command.remove(&request.cmd);
            self.pending_commands -= usize::from(request.purpose.is_command());
            self.settle(request.cmd, request.purpose, outcome);
        }
    }

    fn settle(&mut self, cmd: String, purpose: Purpose, outcome: Outcome) {
        match purpose {
            Purpose::Join(id) => self.join_answered(id, cmd, outcome),
            Purpose::Rejoin(id) => self.rejoin_answered(id, outcome),
            Purpose::Sync(id) => self.sync_answered(id, outcome),
            Purpose::Leave(None) => {}
            // Whatever the outcome: the connection may be gone, and the seat goes with the grace period then.
            Purpose::Leave(Some(call)) => self.answer(call, ()),
            Purpose::Command(id, call) => {
                let result = self.command_result(id, outcome).map(|reply| reply.data);
                self.answer(call, result);
            }
            Purpose::Page(id, call) => self.page_answered(id, call, outcome),
        }
    }

    /// The numbers of the requests for which `is_asked` is true, oldest first.
    pub(crate) fn numbers_of(&self, is_asked: impl Fn(&PendingRequest) -> bool) -> Vec<u64> {
        self.pending.iter().filter(|(_, request)| is_asked(request)).map(|(number, _)| *number).collect()
    }

    /// Sends a command without waiting for a reply.
    pub(crate) fn send(&mut self, id: RoomId, path: &str, body: RequestBody<'_>) -> Result<(), Error> {
        self.never_sent()?;

        // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
        let Some(room) = self.rooms.get(&id).filter(|room| room.takes_commands()) else {
            return Err(Error::NotConnected);
        };
        let payload = RequestBody { cmd: &new_id(), noreply: Some(true), ..body }.write();
        let topic = format!("rooms/{}/{path}", room.key);
        too_long(&topic, &payload)?;
        if self.hand_over(&topic, &payload, MAX_UNSENT, None) { Ok(()) } else { Err(queue_is_full()) }
    }

    /// Hands a message to the connection. It is false when too many wait there already. The connection leaves the message out
    /// when its turn comes only after the patience.
    fn hand_over(&self, topic: &str, payload: &Bytes, limit: usize, patience: Option<Duration>) -> bool {
        let publish = |connection: &Arc<dyn Connection>| {
            connection.publish(topic, payload, self.options.command_qos, limit, patience)
        };
        self.connection.as_ref().is_none_or(publish)
    }

    /// Sends the commands that wait for a reply and were not sent on this connection yet, under their original command ids:
    /// those of one room, or all of them. Commands of a room that is not joined at the moment stay back (see
    /// `waits_for_room`).
    pub(crate) fn send_waiting_commands(&mut self, key: Option<&str>) {
        let is_asked = |request: &PendingRequest| {
            request.purpose.is_command()
                && key.is_none_or(|key| *request.key == *key)
                && request.sent_on != Some(self.connection_id)
                && !self.waits_for_room(request)
        };
        for number in self.numbers_of(is_asked) {
            self.publish(number);
        }
    }

    /// True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would only
    /// bring back "not-joined"; it is sent once the room is back (see `joined`). A command of a room that has closed has no
    /// room to wait for and is sent, so that its own reply can still arrive.
    fn waits_for_room(&self, request: &PendingRequest) -> bool {
        request.purpose.is_command() && self.room_of(&request.key).is_some_and(|(_, room)| !room.takes_commands())
    }

    /// The room the client follows under a key.
    pub(crate) fn room_of(&self, key: &str) -> Option<(RoomId, &RoomCore)> {
        let id = *self.by_key.get(key)?;
        self.rooms.get(&id).map(|room| (id, room))
    }

    fn publish(&mut self, number: u64) {
        if !self.is_connected() {
            return; // it stays pending and is sent after the reconnect
        }
        let now = self.now();
        let refusal = self.never_sent().err();
        let Some(request) = self.pending.get_mut(&number) else { return };

        // The alarm can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a command
        // that is sent again long after its time was up could run twice.
        if now >= request.deadline {
            self.abandon(number);
            return;
        }
        request.last_sent_at = now;
        let patience = Some(request.deadline - now);
        let is_command = request.purpose.is_command();
        let may_have_arrived = request.may_have_arrived;
        let mut error = refusal;
        if error.is_none() {
            self.wake(now + self.options.retry_interval);
            // The client's own messages, a join say, have as many places again, so that the app cannot take all of them.
            let limit = if is_command { MAX_UNSENT } else { 2 * MAX_UNSENT };
            if self.pending.get(&number).is_some_and(|r| self.hand_over(&r.topic, &r.payload, limit, patience)) {
                if let Some(request) = self.pending.get_mut(&number) {
                    request.may_have_arrived = true;
                    request.sent_on = Some(self.connection_id);
                }
                return;
            }
            // There may be room when it is tried again. The app's own request does not wait for that.
            error = is_command.then(queue_is_full);
        }

        // Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller now,
        // instead of sending in vain until the request times out. A request that may have arrived earlier still waits for its
        // reply or its deadline.
        if let Some(error) = error.filter(|_| !may_have_arrived) {
            self.finish(number, Err(error));
        }
    }

    /// The error for a message this connection will never take: the server said in its CONNACK that it takes no message at the
    /// `QoS` of `command_qos`. Publishing it all the same would only make the server close the connection.
    fn never_sent(&self) -> Result<(), Error> {
        let qos = self.options.command_qos;
        if qos <= self.server_max_qos {
            return Ok(());
        }
        Err(Error::NotSent {
            message: format!("the server does not take messages at MQTT QoS {qos}, which command_qos asks for"),
        })
    }

    // Messages

    fn receive(&mut self, connection_id: u64, key: &str, message: Message) {
        if self.connection.is_none() || connection_id != self.connection_id {
            return;
        }
        match message {
            Message::Reply(reply) => self.receive_reply(reply),
            message => {
                if let Some((id, _)) = self.room_of(key) {
                    self.receive_in_room(id, message);
                }
            }
        }
    }

    fn receive_reply(&mut self, reply: ReplyMessage) {
        let Some(&number) = self.by_command.get(&reply.cmd) else { return };
        let Some(request) = self.pending.get_mut(&number) else { return };
        if reply.status == Status::Error && request.purpose.is_command() {
            // The room could not be reached: the outcome is unknown, so keep the request and let it be sent again.
            if reply.code() == "unavailable" {
                return;
            }

            // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send it
            // again. If the join fails for now, the room tries again later and sends its commands once it is back.
            if let (true, Some(&id)) = (reply.code() == "not-joined", self.by_key.get(&request.key)) {
                request.sent_on = None;
                self.not_joined(id);
                return;
            }
        }
        self.finish(number, Ok(reply));
    }

    // Time

    /// Makes sure the client looks at what waits at that moment at the latest.
    pub(crate) fn wake(&mut self, moment: Duration) {
        let rest = moment.as_nanos() % WAKE_PRECISION.as_nanos();
        if rest > 0 {
            self.set_alarm(moment + WAKE_PRECISION - Duration::from_nanos(u64::try_from(rest).unwrap_or_default()));
        } else {
            self.set_alarm(moment);
        }
    }

    fn set_alarm(&mut self, moment: Duration) {
        if self.state == ClientState::Paused || self.is_closed() {
            return;
        }
        // Timers can stand still while the computer sleeps: an alarm that is overdue is not moved, so that it says so. This
        // notices it as soon as the app does something.
        let now = self.now();
        let is_overdue = self.alarm.is_some_and(|alarm| now > alarm + SUSPENDED);
        if is_overdue || self.alarm.is_none_or(|alarm| moment < alarm) {
            if !is_overdue {
                self.alarm = Some(moment);
            }
            self.alarm_has_moved = true;
        }
    }

    fn stop_alarm(&mut self) {
        self.alarm = None;
        self.alarm_has_moved = true;
    }

    /// The wait until the alarm; none when the client is closed.
    fn until_alarm(&mut self) -> Option<Duration> {
        if self.is_closed() {
            return None;
        }
        let now = self.now();
        Some(self.alarm.map_or(Duration::MAX, |alarm| alarm.saturating_sub(now)))
    }

    fn on_alarm(&mut self) {
        let now = self.now();
        // It may have moved at the last moment.
        let Some(alarm) = self.alarm.take_if(|alarm| *alarm <= now + Duration::from_millis(1)) else { return };
        let now = now.max(alarm);
        if now > alarm + SUSPENDED {
            self.resume();
        }

        if self.starting.as_ref().is_some_and(|starting| now >= starting.until) {
            self.close(Some(timed_out()));
        }
        if let Some(number) = self.attempt.as_ref().filter(|attempt| now >= attempt.until).map(|attempt| attempt.number)
        {
            self.attempt_failed(number, timed_out());
        }
        if self.check_until.is_some_and(|until| now >= until) {
            self.lost_connection(true);
            self.connect();
        }
        if self.reconnect_at.take_if(|at| now >= *at).is_some() {
            self.connect();
        }
        self.tick(now);

        let timers = [
            self.starting.as_ref().map(|starting| starting.until),
            self.attempt.as_ref().map(|attempt| attempt.until),
            self.check_until,
            self.reconnect_at,
        ];
        if let Some(moment) = earliest(timers) {
            self.set_alarm(moment);
        }
        if let Some(moment) = self.next_deadline() {
            self.wake(moment.max(now + Duration::from_nanos(1)));
        }
    }

    /// Ends the requests whose time is up.
    fn expire(&mut self, now: Duration) {
        for number in self.numbers_of(|request| now >= request.deadline) {
            self.abandon(number);
        }
    }

    fn tick(&mut self, now: Duration) {
        self.expire(now);
        if self.is_connected() {
            let retry_interval = self.options.retry_interval;
            let is_due = |request: &PendingRequest| {
                now >= request.last_sent_at + retry_interval && !self.waits_for_room(request)
            };
            for number in self.numbers_of(is_due) {
                self.publish(number);
            }
        }
        for id in self.all_rooms() {
            self.tick_room(id, now);
        }
    }

    fn next_deadline(&self) -> Option<Duration> {
        let requests = self.pending.values().flat_map(|request| {
            let is_sent_again = self.is_connected() && !self.waits_for_room(request);
            [Some(request.deadline), is_sent_again.then(|| request.last_sent_at + self.options.retry_interval)]
        });
        let is_connected = self.is_connected();
        let rooms =
            self.by_key.values().filter_map(|id| self.rooms.get(id)).map(|room| room.next_deadline(is_connected));
        earliest(requests.chain(rooms))
    }

    /// The rooms the client follows now.
    pub(crate) fn all_rooms(&self) -> Vec<RoomId> {
        self.by_key.values().copied().collect()
    }

    /// A delay with up to 25% more or less, so that many clients do not all return at once.
    pub(crate) fn spread(&self, delay: Duration) -> Duration {
        delay.mul_f64(0.75 + (self.jitter)() * 0.5)
    }

    // What the app asks of the connection

    fn start(&mut self, answer: oneshot::Sender<Result<(), Error>>) {
        let until = self.now() + self.options.connect_timeout;
        self.starting = Some(Starting { until, answer });
        self.set_alarm(until);
        self.connect();
    }

    pub(crate) fn pause(&mut self) {
        if matches!(self.state, ClientState::Connected | ClientState::Reconnecting) {
            self.drop_connection();
            self.stop_alarm();
            self.change_to(ClientState::Paused);
        }
    }

    pub(crate) fn resume(&mut self) {
        let now = self.now();
        // Before anything is sent again: the time of a request may have run out while no timer ran.
        self.expire(now);
        match self.state {
            ClientState::Connected => self.check_connection(),
            ClientState::Reconnecting | ClientState::Paused => {
                // An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
                if self.attempt.as_ref().is_some_and(|attempt| now < attempt.started_at + CHECK_TIMEOUT) {
                    return;
                }
                self.drop_connection();
                self.change_to(ClientState::Reconnecting);
                self.connect();
                self.wake(now);
            }
            ClientState::Disconnected => {}
        }
    }

    /// Closes the connection for good. The call that waits for the first connection fails with the error.
    pub(crate) fn close(&mut self, error: Option<ConnectError>) {
        if self.is_closed() {
            return;
        }
        let starting = self.starting.take();
        self.drop_connection();
        self.stop_alarm();
        // First, so that nothing that ends here starts a new wait.
        self.change_to(ClientState::Disconnected);
        for number in self.numbers_of(|_| true) {
            // The server may have the command: "not sent" would invite the app to send it again under another id.
            if self.pending.get(&number).is_some_and(|r| r.purpose.is_command() && r.may_have_arrived) {
                self.abandon(number);
            } else {
                self.finish(number, Err(Error::NotConnected));
            }
        }
        for id in self.rooms.keys().copied().collect::<Vec<_>>() {
            self.end_room_with_client(id);
        }
        for queue in self.state_queues.values_mut() {
            self.wakers.extend(queue.end());
        }
        if let Some(starting) = starting {
            self.answer(starting.answer, Err(error.map_or(Error::NotConnected, Error::Connect)));
        }
    }

    // Making a connection

    /// Starts an attempt. Every attempt is a new connection, so nothing of the one before is sent on it.
    fn connect(&mut self) {
        let Some(shared) = self.shared.upgrade() else { return };
        self.end_attempt();
        self.attempts += 1;
        let number = self.attempts;
        let now = self.now();
        let until = now + self.options.connect_timeout;
        let runtime = shared.runtime.clone();
        let task = runtime.spawn(async move {
            let result = shared.establish(number).await;
            shared.with(|core| {
                if core.is_trying(number) {
                    match result {
                        Ok(answer) => core.connected(&answer),
                        Err(error) => core.attempt_failed(number, error),
                    }
                }
            });
        });
        self.attempt = Some(Attempt { number, started_at: now, until, task: task.abort_handle() });
        self.set_alarm(until);
    }

    fn is_trying(&self, number: u64) -> bool {
        self.attempt.as_ref().is_some_and(|attempt| attempt.number == number)
    }

    /// The connection of an attempt; none when the attempt was given up.
    fn new_connection(&mut self, number: u64) -> Option<Arc<dyn Connection>> {
        if !self.is_trying(number) {
            return None;
        }
        let shared = self.shared.upgrade()?;
        let connection = self.transport.connection(Box::new(ConnectionListener { shared, connection_id: number }));
        self.connection = Some(connection.clone());
        self.connection_id = number;
        Some(connection)
    }

    fn connected(&mut self, answer: &Accepted) {
        self.attempt = None;
        self.player_id = answer.property(PLAYER_PROPERTY).map(str::to_owned);
        self.user_channel_offered = answer.property(USER_CHANNEL_PROPERTY).is_some();
        self.server_max_qos = answer.maximum_qos;

        // The back-off is not started again here: this connection has not shown yet that it lasts.
        self.connected_at = self.now();
        // From the first connection that offers it, the channel is one of the rooms the client follows.
        if self.user_channel_offered {
            self.by_key.insert(Arc::from(USER_CHANNEL_KEY), self.user_room);
        }
        self.change_to(ClientState::Connected);
        self.resume_rooms();
    }

    /// Joins every room again after a (re)connect. Each sends what has no reply yet once it is back, with the original command
    /// ids. When all have tried, `rooms_resumed` follows.
    fn resume_rooms(&mut self) {
        // Joins that were on their way when the last connection ended; the others are made anew here. That of the user channel
        // is given up when this server does not offer one.
        for number in self.numbers_of(|request| request.purpose.is_join()) {
            let is_users = self.pending.get(&number).is_some_and(|request| *request.key == *USER_CHANNEL_KEY);
            if is_users && !self.user_channel_offered {
                self.abandon(number);
            } else {
                self.publish(number);
            }
        }

        let rooms: Vec<_> = self.all_rooms().into_iter().filter(|id| self.needs_rejoin(*id)).collect();
        for (id, room) in &mut self.rooms {
            room.is_in_round = rooms.contains(id);
        }
        self.rejoining = Some(rooms.len() + 1);
        for id in rooms {
            self.rejoin(id);
        }
        self.one_has_rejoined();
    }

    pub(crate) fn one_has_rejoined(&mut self) {
        if let Some(left) = &mut self.rejoining {
            *left -= 1;
            if *left == 0 {
                self.rejoining = None;
                self.rooms_resumed();
            }
        }
    }

    /// The commands of rooms that are closed go out too now.
    ///
    /// The first connection is ready once the user channel's join is answered, so that a notice sent from then on reaches it. A
    /// join the server refuses ends the wait too: the channel tries again with its back-off.
    fn rooms_resumed(&mut self) {
        if self.is_connected() {
            self.send_waiting_commands(None);
            if let Some(starting) = self.starting.take() {
                self.answer(starting.answer, Ok(()));
            }
        }
    }

    fn end_attempt(&mut self) {
        if let Some(attempt) = self.attempt.take() {
            attempt.task.abort();
        }
    }

    fn attempt_failed(&mut self, number: u64, error: ConnectError) {
        if !self.is_trying(number) {
            return;
        }
        if self.starting.is_some() {
            self.close(Some(error));
            return;
        }

        // Whatever went wrong, an error of the token provider included: another try, a little later.
        let delay = self.reconnect_delay;
        self.drop_connection();
        self.reconnect_delay = delay;
        self.schedule_reconnect();
    }

    // The end of a connection

    /// For a connection that ended without the client asking for it.
    fn connection_ended(&mut self, number: u64, reason_code: Option<u8>) {
        if self.connection.is_none() || number != self.connection_id {
            return;
        }
        let mut error = ConnectError::new("the connection ended while connecting");
        error.reason_code = reason_code;
        if self.starting.is_some() {
            self.close(Some(error));
        } else if self.attempt.is_some() {
            self.attempt_failed(number, error);
        } else {
            self.lost_connection(reason_code == Some(TOKEN_EXPIRED));
            self.schedule_reconnect();
        }
    }

    /// Starts the back-off again only when the connection that just ended lasted at least `max_reconnect_delay`, or when
    /// `start_over` says so: the server closed it because its token expired, a planned end, after which the client reconnects
    /// at once with a new token. A connection can be made and still be of no use: the server may end it as soon as a room is
    /// joined again. Were the back-off started again on every connect, such a client would reconnect at the shortest delay for
    /// ever.
    fn lost_connection(&mut self, start_over: bool) {
        let has_lasted = self.now() >= self.connected_at + self.options.max_reconnect_delay;
        let delay = if start_over || has_lasted { self.options.reconnect_delay } else { self.reconnect_delay };
        self.drop_connection();
        self.reconnect_delay = delay;
        self.change_to(ClientState::Reconnecting);
    }

    /// Ends the connection and whatever was going to make a new one, and starts the back-off again.
    fn drop_connection(&mut self) {
        self.end_attempt();
        self.check_until = None;
        self.reconnect_at = None;
        self.reconnect_delay = self.options.reconnect_delay;
        if let Some(connection) = self.connection.take() {
            connection.close();
        }
    }

    fn schedule_reconnect(&mut self) {
        if self.state == ClientState::Reconnecting && self.reconnect_at.is_none() {
            let at = self.now() + self.spread(self.reconnect_delay);
            self.reconnect_delay = (self.reconnect_delay * 2).min(self.options.max_reconnect_delay);
            self.reconnect_at = Some(at);
            self.set_alarm(at);
        }
    }

    fn change_to(&mut self, state: ClientState) {
        if state == self.state {
            return;
        }
        self.state = state;
        if state == ClientState::Connected {
            let now = self.now();
            self.wake(now);
        } else {
            self.rejoining = None;
            for room in self.rooms.values_mut() {
                room.disconnected();
            }
            // A sync says nothing about the next connection, and must not end one that is made there.
            for number in self.numbers_of(|request| matches!(request.purpose, Purpose::Sync(_))) {
                self.finish(number, Err(Error::NotConnected));
            }
        }
        for queue in self.state_queues.values_mut() {
            if queue.len() >= MAX_STATES {
                queue.drop_oldest();
            }
            self.wakers.extend(queue.push(state, 0));
        }
    }

    /// Compares the rooms with the server, and connects anew when the server does not answer. It is for a connection that may
    /// have died unnoticed.
    fn check_connection(&mut self) {
        let (None, Some(connection), Some(shared)) = (self.check_until, self.connection.clone(), self.shared.upgrade())
        else {
            return;
        };
        for id in self.all_rooms() {
            self.sync(id, false, None);
        }

        let until = self.now() + CHECK_TIMEOUT;
        self.check_until = Some(until);
        self.set_alarm(until);
        let number = self.connection_id;
        shared.runtime.clone().spawn(async move {
            // When it fails, the connection has ended, and says so itself.
            if connection.probe().await {
                shared.with(|core| {
                    if core.connection_id == number {
                        core.check_until = None;
                    }
                });
            }
        });
    }

    // The state's readers

    pub(crate) fn add_state_queue(&mut self) -> u64 {
        let number = self.new_number();
        let mut queue = Queue::default();
        if self.is_closed() {
            self.wakers.extend(queue.end());
        }
        self.state_queues.insert(number, queue);
        number
    }

    pub(crate) fn remove_state_queue(&mut self, number: u64) {
        self.state_queues.remove(&number);
    }

    pub(crate) fn state_queue(&mut self, number: u64) -> Option<&mut Queue<ClientState>> {
        self.state_queues.get_mut(&number)
    }
}

fn queue_is_full() -> Error {
    Error::NotSent { message: format!("{MAX_UNSENT} messages are waiting for the connection already") }
}

fn too_long(topic: &str, payload: &Bytes) -> Result<(), Error> {
    if payload.len() <= max_payload(topic) {
        return Ok(());
    }
    Err(Error::InvalidArgument { message: "the message is too long for MQTT, which takes 256 MB".to_owned() })
}

fn timed_out() -> ConnectError {
    ConnectError::new("timed out while connecting")
}
