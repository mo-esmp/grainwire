//! A gateway the test scripts, in time that the test controls: tokio's clock is paused, and goes on only when nothing else is
//! left to do.

use std::fmt::Write;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

use bytes::Bytes;
use serde_json::{Value, json};
use tokio::sync::oneshot;
use tokio::task::{JoinHandle, yield_now};
use tokio::time::{Instant, sleep};

use crate::clock::{Clock, Reading};
use crate::error::ConnectError;
use crate::protocol::{PLAYER_PROPERTY, PROTOCOL_PROPERTY, USER_CHANNEL_PROPERTY};
use crate::transport::{Accepted, BoxFuture, Connection, Listener, Transport};
use crate::{Client, Data, Error, JoinOptions, Options, Room, Snapshot, StateChanges, Update, Updates};

pub(super) const JOINED: &str = r#""status":"ok","code":"joined""#;
pub(super) const IN_SYNC: &str = r#""status":"ok","code":"in-sync""#;
pub(super) const RESYNCED: &str = r#""status":"ok","code":"resynced""#;
pub(super) const UNAVAILABLE: &str = r#""status":"error","code":"unavailable""#;
pub(super) const NOT_JOINED: &str = r#""status":"error","code":"not-joined""#;
pub(super) const NO_ROOM: &str = r#""status":"error","code":"room-not-found""#;

pub(super) fn ok(data: &str) -> String {
    format!(r#""status":"ok","d":{data}"#)
}

/// A snapshot of the room of most tests, `counter/r1`. Fields that `more` names count more than those here.
pub(super) fn snapshot(se: &str, at: u64, value: i64, more: &str) -> String {
    let fields = json!({
        "t": "$snapshot", "room": "counter/r1", "ri": "i1", "se": se, "at": at, "d": { "value": value }, "members": [],
        "you": { "player": "alice", "status": "online" },
    });
    with(fields, more)
}

pub(super) fn changed(se: &str, seq: u64, value: i64, more: &str) -> String {
    let fields = json!({
        "t": "changed", "room": "counter/r1", "ri": "i1", "se": se, "seq": seq, "d": { "value": value },
    });
    with(fields, more)
}

/// A message that has so many bytes, with something in it that the client ignores.
pub(super) fn sized(message: &str, size: usize) -> String {
    let start = message.strip_suffix('}').unwrap();
    let pad = "x".repeat(size - start.len() - r#","pad":""}"#.len());
    format!(r#"{start},"pad":"{pad}"}}"#)
}

fn with(mut fields: Value, more: &str) -> String {
    let more: Value = serde_json::from_str(&format!("{{{more}}}")).unwrap();
    fields.as_object_mut().unwrap().extend(more.as_object().unwrap().clone());
    fields.to_string()
}

/// A snapshot's catch-up: the history position and the value of each event.
pub(super) fn missed(events: &[(u64, i64)]) -> String {
    let entries: Vec<_> =
        events.iter().map(|(h, value)| json!({ "t": "changed", "h": h, "d": { "value": value } })).collect();
    format!(r#""missed":{}"#, Value::from(entries))
}

/// What the client has published.
#[derive(Clone, Debug)]
pub(super) struct Published {
    pub(super) topic: String,
    pub(super) body: Value,
    pub(super) qos: u8,
    pub(super) at: Duration,
    /// How long it may wait for the network.
    pub(super) patience: Option<Duration>,
}

impl Published {
    pub(super) fn cmd(&self) -> &str {
        self.body["cmd"].as_str().unwrap()
    }

    fn room(&self) -> String {
        self.topic.split('/').skip(1).take(2).collect::<Vec<_>>().join("/")
    }

    /// Checks what the client wrote, beside the command id.
    #[track_caller]
    pub(super) fn assert_body(&self, want: &str) {
        let mut want: Value = serde_json::from_str(want).unwrap();
        want["cmd"] = self.cmd().into();
        assert_eq!(self.body, want, "{}", self.topic);
    }
}

/// What the server says when it accepts a connection.
#[derive(Clone, Copy, Default)]
pub(super) struct Acceptance<'a> {
    pub(super) user_channel: bool,
    /// The server names each of them as its protocol version, in a property of its own.
    pub(super) versions: &'a [&'a str],
    /// 2 without it.
    pub(super) maximum_qos: Option<u8>,
}

pub(super) const WITH_CHANNEL: Acceptance<'_> = Acceptance { user_channel: true, versions: &[], maximum_qos: None };

/// A connection the client asked for. The test decides what comes of it.
pub(super) struct ScriptedConnection {
    gateway: Gateway,
    listener: Box<dyn Listener>,
    /// When the client asked for it.
    pub(super) at: Duration,
    state: Mutex<ConnectionState>,
}

#[derive(Default)]
struct ConnectionState {
    opening: Option<oneshot::Sender<Result<Accepted, ConnectError>>>,
    /// What waits for an answer that never comes.
    hanging: Vec<oneshot::Sender<()>>,
    is_closed: bool,
    subscribed: Vec<String>,
    probes: usize,
    username: String,
    password: Option<String>,
}

impl ScriptedConnection {
    fn state(&self) -> MutexGuard<'_, ConnectionState> {
        self.state.lock().unwrap()
    }

    pub(super) async fn accept(&self, with: Acceptance<'_>) {
        let mut properties = vec![(PLAYER_PROPERTY, "alice")];
        properties.extend(with.versions.iter().map(|version| (PROTOCOL_PROPERTY, *version)));
        properties.extend(with.user_channel.then_some((USER_CHANNEL_PROPERTY, "1")));
        let properties = properties.into_iter().map(|(name, value)| (name.to_owned(), value.to_owned())).collect();
        self.answer(Ok(Accepted { properties, maximum_qos: with.maximum_qos.unwrap_or(2) })).await;
    }

    pub(super) async fn refuse(&self, reason_code: Option<u8>) {
        let mut error = ConnectError::new("refused");
        error.reason_code = reason_code;
        self.answer(Err(error)).await;
    }

    async fn answer(&self, answer: Result<Accepted, ConnectError>) {
        let opening = self.state().opening.take().expect("the client waits for the connection");
        assert!(opening.send(answer).is_ok(), "the client has given the connection up");
        settle().await;
    }

    /// Ends the connection, as the server's DISCONNECT says when it has a reason code.
    pub(super) async fn end(&self, reason_code: Option<u8>) {
        self.listener.ended(reason_code);
        settle().await;
    }

    pub(super) fn receive(&self, payload: &[u8]) {
        self.listener.received(Bytes::copy_from_slice(payload));
    }

    pub(super) fn is_closed(&self) -> bool {
        self.state().is_closed
    }

    pub(super) fn subscribed(&self) -> Vec<String> {
        self.state().subscribed.clone()
    }

    pub(super) fn probes(&self) -> usize {
        self.state().probes
    }

    pub(super) fn credentials(&self) -> (String, Option<String>) {
        let state = self.state();
        (state.username.clone(), state.password.clone())
    }
}

impl Connection for ScriptedConnection {
    fn open<'a>(
        &'a self,
        username: &'a str,
        password: Option<&'a str>,
    ) -> BoxFuture<'a, Result<Accepted, ConnectError>> {
        let (call, answer) = oneshot::channel();
        let mut state = self.state();
        state.opening = Some(call);
        state.username = username.to_owned();
        state.password = password.map(str::to_owned);
        Box::pin(async { answer.await.unwrap_or_else(|_| Err(ConnectError::new("closed"))) })
    }

    fn subscribe<'a>(&'a self, topic: &'a str, qos: u8) -> BoxFuture<'a, Result<(), ConnectError>> {
        self.state().subscribed.push(format!("{topic} at QoS {qos}"));
        Box::pin(async { Ok(()) })
    }

    fn publish(&self, topic: &str, payload: &Bytes, qos: u8, limit: usize, patience: Option<Duration>) -> bool {
        let at = self.gateway.now();
        let mut gateway = self.gateway.state();
        let has_room = gateway.unsent < limit;
        if has_room {
            let body = serde_json::from_slice(payload).unwrap();
            gateway.published.push(Published { topic: topic.to_owned(), body, qos, at, patience });
        }
        has_room
    }

    fn probe(&self) -> BoxFuture<'_, bool> {
        let answers = self.gateway.state().answers_probes;
        let (hanging, answer) = oneshot::channel();
        let mut state = self.state();
        state.probes += 1;
        state.hanging.push(hanging);
        Box::pin(async move { answers || answer.await.is_ok() })
    }

    fn close(&self) {
        let mut state = self.state();
        state.is_closed = true;
        state.opening = None;
        state.hanging.clear();
    }

    fn gone(&self) -> BoxFuture<'_, ()> {
        Box::pin(async {})
    }
}

/// Records what the client does, and the test decides what comes back.
#[derive(Clone)]
pub(super) struct Gateway(Arc<Inner>);

struct Inner {
    started: Instant,
    state: Mutex<GatewayState>,
    /// How often the client has looked at its clock.
    looks: AtomicU32,
}

struct GatewayState {
    connections: Vec<Arc<ScriptedConnection>>,
    published: Vec<Published>,
    answers_probes: bool,
    /// How many messages wait for the network.
    unsent: usize,
    /// How long the computer has slept: the wall clock goes on then, and the timers do not.
    asleep: Duration,
}

impl Transport for Gateway {
    fn connection(&self, listener: Box<dyn Listener>) -> Arc<dyn Connection> {
        let at = self.now();
        let connection = Arc::new(ScriptedConnection { gateway: self.clone(), listener, at, state: Mutex::default() });
        self.state().connections.push(connection.clone());
        connection
    }
}

/// Lets the client, and everything else, do all it can do at this moment.
pub(super) async fn settle() {
    for _ in 0..50 {
        yield_now().await;
    }
}

impl Gateway {
    pub(super) fn new() -> Self {
        let state = GatewayState {
            connections: Vec::new(),
            published: Vec::new(),
            answers_probes: true,
            unsent: 0,
            asleep: Duration::ZERO,
        };
        Self(Arc::new(Inner { started: Instant::now(), state: Mutex::new(state), looks: AtomicU32::new(0) }))
    }

    fn state(&self) -> MutexGuard<'_, GatewayState> {
        self.0.state.lock().unwrap()
    }

    pub(super) fn now(&self) -> Duration {
        self.0.started.elapsed()
    }

    pub(super) fn looks(&self) -> u32 {
        self.0.looks.load(Ordering::Relaxed)
    }

    pub(super) fn answer_no_probes(&self) {
        self.state().answers_probes = false;
    }

    pub(super) fn set_unsent(&self, messages: usize) {
        self.state().unsent = messages;
    }

    /// Has the computer sleep: the wall clock goes on, the timers do not.
    pub(super) fn sleep(&self, duration: Duration) {
        self.state().asleep += duration;
    }

    /// The last connection the client asked for.
    #[track_caller]
    pub(super) fn connection(&self) -> Arc<ScriptedConnection> {
        self.state().connections.last().expect("the client asked for a connection").clone()
    }

    pub(super) fn connections(&self) -> usize {
        self.state().connections.len()
    }

    // Clients

    /// A client that is not connected yet. The random spread of the back-off is in its middle: every wait is exactly the delay.
    pub(super) fn client(&self, options: Options) -> Client {
        let gateway = self.clone();
        let clock = Clock::new(move || {
            gateway.0.looks.fetch_add(1, Ordering::Relaxed);
            let monotonic = gateway.now();
            Reading { monotonic, wall: monotonic + gateway.state().asleep }
        });
        let options = options.client_id("c1").checked().unwrap();
        let client = Client::new(options, Box::new(self.clone()), clock);
        client.handle.with(|core| core.jitter = Box::new(|| 0.5));
        client
    }

    /// Starts to connect.
    pub(super) async fn connecting(&self, options: Options) -> Call<Client> {
        let client = self.client(options);
        start(async move {
            client.handle.start().await?;
            Ok(client)
        })
        .await
    }

    pub(super) async fn connected(&self, options: Options, with: Acceptance<'_>) -> Client {
        let connecting = self.connecting(options).await;
        self.connection().accept(with).await;
        connecting.succeeded()
    }

    /// A client that has joined the room and has its first snapshot.
    pub(super) async fn joined(&self, options: Options, first: &str) -> (Client, Room, Updates) {
        let client = self.connected(options, Acceptance::default()).await;
        let (room, updates) = self.join(&client, first).await;
        (client, room, updates)
    }

    pub(super) async fn join(&self, client: &Client, first: &str) -> (Room, Updates) {
        let joins = self.sent("sys/join").len();
        let joining = self.joining(client, "r1", JoinOptions::new()).await;
        self.deliver(first).await;
        let join = self.until_sent("sys/join", joins + 1).await;
        self.reply(&join, JOINED).await;
        joining.succeeded()
    }

    pub(super) async fn joining(&self, client: &Client, id: &str, options: JoinOptions) -> Call<(Room, Updates)> {
        let (client, id) = (client.clone(), id.to_owned());
        start(async move { client.join("counter", &id, options).await }).await
    }

    /// Drops the connection and accepts the next one. The client then joins its rooms again.
    pub(super) async fn reconnected(&self, with: Acceptance<'_>) {
        let before = self.connections();
        self.connection().end(None).await;
        self.wait(1000).await;
        assert_eq!(self.connections(), before + 1, "connections within a second");
        self.connection().accept(with).await;
    }

    // Messages

    pub(super) fn published(&self) -> Vec<Published> {
        self.state().published.clone()
    }

    /// What the client has published to topics ending in the path, oldest first.
    pub(super) fn sent(&self, path: &str) -> Vec<Published> {
        let ending = format!("/{path}");
        self.state().published.iter().filter(|p| p.topic.ends_with(&ending)).cloned().collect()
    }

    /// Lets time pass until the client has published so many messages to the path, and returns the last of them.
    pub(super) async fn until_sent(&self, path: &str, count: usize) -> Published {
        let started = self.now();
        while self.sent(path).len() < count {
            assert!(self.now() < started + Duration::from_secs(20), "no {path} number {count} within 20 s");
            self.wait(10).await;
        }
        self.sent(path).swap_remove(count - 1)
    }

    pub(super) async fn deliver(&self, message: &str) {
        assert!(serde_json::from_str::<Value>(message).is_ok(), "not JSON: {message}");
        self.connection().receive(message.as_bytes());
        settle().await;
    }

    pub(super) async fn deliver_all(&self, messages: impl IntoIterator<Item = String>) {
        for message in messages {
            self.deliver(&message).await;
        }
    }

    pub(super) async fn reply(&self, to: &Published, answer: &str) {
        self.deliver(&with(json!({ "t": "$reply", "room": to.room(), "cmd": to.cmd() }), answer)).await;
    }

    pub(super) async fn wait(&self, milliseconds: u64) {
        sleep(Duration::from_millis(milliseconds)).await;
        settle().await;
    }
}

/// A call of the app that runs beside the test.
pub(super) struct Call<T> {
    result: Arc<Mutex<Option<Result<T, Error>>>>,
    task: JoinHandle<()>,
}

/// Lets the app make a call, and the client do what it does at once.
pub(super) async fn start<T: Send + 'static>(call: impl Future<Output = Result<T, Error>> + Send + 'static) -> Call<T> {
    let result = Arc::new(Mutex::new(None));
    let slot = result.clone();
    let task = tokio::spawn(async move {
        let result = call.await;
        *slot.lock().unwrap() = Some(result);
    });
    settle().await;
    Call { result, task }
}

pub(super) async fn requesting(room: &Room, name: &'static str) -> Call<Data> {
    let room = room.clone();
    start(async move { room.request(name, &()).await }).await
}

pub(super) async fn syncing(room: &Room) -> Call<()> {
    let room = room.clone();
    start(async move { room.sync().await }).await
}

pub(super) async fn leaving(room: &Room) -> Call<()> {
    let room = room.clone();
    start(async move {
        room.leave().await;
        Ok(())
    })
    .await
}

impl<T> Call<T> {
    pub(super) fn is_over(&self) -> bool {
        self.result.lock().unwrap().is_some()
    }

    #[track_caller]
    pub(super) fn succeeded(self) -> T {
        self.result().unwrap_or_else(|error| panic!("the call failed: {error}"))
    }

    #[track_caller]
    pub(super) fn failed(self) -> Error {
        self.result().err().expect("the call fails")
    }

    #[track_caller]
    fn result(&self) -> Result<T, Error> {
        self.result.lock().unwrap().take().expect("the call is over")
    }

    /// Stops waiting: the call's future is dropped.
    pub(super) async fn give_up(self) {
        self.task.abort();
        settle().await;
    }
}

/// What the app has seen, in a few words each.
#[derive(Clone, Default)]
pub(super) struct Seen(Arc<Mutex<Vec<String>>>);

impl Seen {
    pub(super) fn add(&self, what: String) {
        self.0.lock().unwrap().push(what);
    }

    pub(super) fn all(&self) -> Vec<String> {
        self.0.lock().unwrap().clone()
    }

    pub(super) fn since(&self, count: usize) -> Vec<String> {
        self.0.lock().unwrap().split_off(count)
    }
}

/// Reads everything a room tells the app: "S5" is a snapshot with value 5, "S5!" one that tells of a gap, "E6#2" an event with
/// value 6 and sequence number 2, and "E6h9r" a replayed one at history position 9.
pub(super) async fn watch(updates: Updates) -> Seen {
    let seen = Seen::default();
    tokio::spawn(watch_into(updates, seen.clone()));
    settle().await;
    seen
}

async fn watch_into(mut updates: Updates, seen: Seen) {
    while let Some(update) = updates.next().await {
        seen.add(line(&update));
    }
    seen.add("end".to_owned());
}

pub(super) fn line(update: &Update) -> String {
    match update {
        Update::Snapshot(snapshot) => {
            format!("S{}{}", value_of(&snapshot.view), if snapshot.history_gap { "!" } else { "" })
        }
        Update::Event(event) => {
            let mut line = format!("E{}", value_of(&event.data));
            if let Some(seq) = event.seq {
                write!(line, "#{seq}").unwrap();
            }
            if let Some(h) = event.history_position {
                write!(line, "h{h}").unwrap();
            }
            line + if event.replayed { "r" } else { "" }
        }
        Update::Presence(member) => format!("{} {:?}", member.player, member.status),
        Update::Closed(closed) => match &closed.message {
            Some(message) => format!("{}: {message}", closed.reason),
            None => closed.reason.to_string(),
        },
    }
}

pub(super) async fn watch_states(mut changes: StateChanges) -> Seen {
    let seen = Seen::default();
    let all = seen.clone();
    tokio::spawn(async move {
        while let Some(state) = changes.next().await {
            all.add(format!("{state:?}"));
        }
        all.add("end".to_owned());
    });
    settle().await;
    seen
}

pub(super) fn value_of(data: &Data) -> i64 {
    data.decode::<Value>().unwrap()["value"].as_i64().unwrap_or_default()
}

pub(super) fn value_in(snapshot: &Snapshot) -> i64 {
    value_of(&snapshot.view)
}

/// Checks that the error is of a kind.
macro_rules! assert_fails {
    ($error:expr, $kind:pat) => {{
        let error = $error;
        assert!(matches!(error, $kind), "the error is {error:?}");
    }};
}
pub(super) use assert_fails;
