//! The real client against a real `GrainWire` server (`tests/GrainWire.TestHost`), which also loses messages and cuts
//! connections on purpose.

use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::{Instant, sleep, timeout};

use super::host::{TestHost, host, until};
use super::scripted::{assert_fails, start, value_of};
use crate::options::new_id;
use crate::{
    Client, ClientState, ClosedReason, ConnectError, Data, Error, Event, HistoryOptions, JoinOptions, Member, Options,
    PresenceStatus, Room, StateChanges, Update, Updates, UserChannel,
};

/// A list of what the app was told.
#[derive(Debug)]
struct Log<T>(Arc<Mutex<Vec<T>>>);

impl<T> Clone for Log<T> {
    fn clone(&self) -> Self {
        Self(self.0.clone())
    }
}

impl<T: Clone> Log<T> {
    fn new() -> Self {
        Self(Arc::default())
    }

    fn add(&self, entry: T) {
        self.0.lock().unwrap().push(entry);
    }

    fn all(&self) -> Vec<T> {
        self.0.lock().unwrap().clone()
    }

    fn len(&self) -> usize {
        self.0.lock().unwrap().len()
    }

    fn last(&self) -> Option<T> {
        self.0.lock().unwrap().last().cloned()
    }
}

/// What a room of the test server shows the app.
#[derive(Clone)]
struct Sights {
    /// Of snapshots and events.
    values: Log<i64>,
    snapshots: Log<i64>,
    seqs: Log<u64>,
    said: Log<String>,
    positions: Log<u64>,
    /// Everything that was said, and the snapshots.
    texts: Log<String>,
    presence: Log<Member>,
    closed: Log<(ClosedReason, Option<String>)>,
}

/// Reads everything a room tells the app.
fn watch(mut updates: Updates) -> Sights {
    let sights = Sights {
        values: Log::new(),
        snapshots: Log::new(),
        seqs: Log::new(),
        said: Log::new(),
        positions: Log::new(),
        texts: Log::new(),
        presence: Log::new(),
        closed: Log::new(),
    };
    let seen = sights.clone();
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            seen.see(update);
        }
    });
    sights
}

impl Sights {
    fn see(&self, update: Update) {
        match update {
            Update::Snapshot(snapshot) => {
                self.values.add(value_of(&snapshot.view));
                self.snapshots.add(value_of(&snapshot.view));
                self.texts.add(if snapshot.history_gap { "a gap" } else { "snapshot" }.to_owned());
            }
            Update::Event(event) if event.name == "changed" => {
                self.seqs.add(event.seq.unwrap());
                self.values.add(value_of(&event.data));
            }
            Update::Event(event) if event.name == "said" => {
                self.positions.add(event.history_position.unwrap());
                self.said.add(text_of(&event, "text"));
                self.texts.add(text_of(&event, "text"));
            }
            Update::Event(_) => {}
            Update::Presence(member) => self.presence.add(member),
            Update::Closed(closed) => self.closed.add((closed.reason, closed.message)),
        }
    }

    fn presence_of(&self, player: &str, status: PresenceStatus) -> usize {
        self.presence.all().iter().filter(|member| member.player == player && member.status == status).count()
    }
}

fn text_of(event: &Event, field: &str) -> String {
    let data: Value = event.data.decode().unwrap();
    let text = data[field].as_str().unwrap();
    if event.replayed { format!("{text} (replayed)") } else { text.to_owned() }
}

fn watch_states(mut changes: StateChanges) -> Log<ClientState> {
    let states = Log::new();
    let seen = states.clone();
    tokio::spawn(async move {
        while let Some(state) = changes.next().await {
            seen.add(state);
        }
    });
    states
}

fn member(player: &str, role: &str) -> Member {
    Member { player: player.to_owned(), role: Some(role.to_owned()), status: PresenceStatus::Online }
}

fn milliseconds(count: u64) -> Duration {
    Duration::from_millis(count)
}

/// The options most tests connect with.
fn options() -> Options {
    Options::new().reconnect_delay(milliseconds(100)).max_reconnect_delay(milliseconds(500))
}

/// Of a client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half a second
/// of grace after the room hears of the lost connection, which it does at once or, when that call is lost, when the gateway's
/// lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
fn away_for_long() -> Options {
    Options::new().reconnect_delay(Duration::from_secs(3)).max_reconnect_delay(Duration::from_secs(4))
}

fn create() -> JoinOptions {
    JoinOptions::new().create(true)
}

impl TestHost {
    async fn open(&self, player: &str, options: Options) -> Client {
        Client::connect(&self.url(), options.username(player)).await.unwrap()
    }
}

async fn join(client: &Client, room_type: &str, id: &str, options: JoinOptions) -> (Room, Sights) {
    let (room, updates) = client.join(room_type, id, options).await.unwrap();
    (room, watch(updates))
}

async fn add(room: &Room, amount: i64) -> i64 {
    request(room, "add", json!({ "amount": amount })).await.decode().unwrap()
}

async fn say(room: &Room, text: &str) {
    request(room, "say", json!({ "text": text })).await;
}

async fn request(room: &Room, name: &str, data: Value) -> Data {
    room.request(name, &data).await.unwrap_or_else(|error| panic!("{name}: {error}"))
}

/// Of the tests that run twice: with the client's defaults (commands at `QoS` 1, the inbox at `QoS` 0), and with both at `QoS`
/// 2, which the gateway honours in both directions.
fn both_qos() -> [Options; 2] {
    [options(), options().command_qos(2).inbox_qos(2)]
}

#[tokio::test]
async fn c01_joins_sends_commands_and_receives_events_in_order() {
    let host = host().await;
    for options in both_qos() {
        let id = new_id();
        let (alice, bob) = (host.open("alice", options.clone()).await, host.open("bob", options).await);
        assert_eq!(alice.player_id(), "alice");

        let (alice_room, _updates) =
            alice.join("counter", &id, create().settings(&json!({ "start": 10 }))).await.unwrap();
        let view: Value = alice_room.snapshot().view.decode().unwrap();
        assert_eq!((&view["value"], &view["viewer"]), (&json!(10), &json!("alice")));
        assert_eq!(alice_room.you(), member("alice", "owner"));
        let as_spectator = JoinOptions::new().data(&json!({ "role": "spectator" }));
        let (bob_room, seen) = join(&bob, "counter", &id, as_spectator).await;
        assert_eq!(bob_room.you(), member("bob", "spectator"));
        assert_eq!(bob_room.members().len(), 2);
        until("alice sees bob join", || alice_room.members().len() == 2).await;

        for count in 1..=20 {
            assert_eq!(add(&alice_room, 1).await, 10 + count);
        }
        until("bob receives 20 events", || seen.values.len() == 21).await;
        assert_eq!(seen.seqs.all(), Vec::from_iter(1..=20));
        assert_eq!(seen.values.all(), Vec::from_iter(10..=30));

        // Joining again gives the same room: what one says of it, so does the other.
        let (again, _updates) = bob.join("counter", &id, JoinOptions::new()).await.unwrap();
        again.leave().await;
        assert_eq!(bob_room.closed_reason(), Some(ClosedReason::Left));
    }
}

#[tokio::test]
async fn c02_completes_a_join_only_once_the_room_has_its_first_snapshot_even_when_that_is_lost() {
    let host = host().await;
    let alice = host.open("alice", options()).await;
    host.drop(&alice, "$snapshot", 1).await;

    // Two callers at once share the join and get the same, ready room.
    let id = new_id();
    let join = || alice.join("counter", &id, create().settings(&json!({ "start": 4 })));
    let (one, other) = tokio::join!(join(), join());
    let ((one, _updates), (other, _others)) = (one.unwrap(), other.unwrap());
    for room in [&one, &other] {
        assert_eq!(value_of(&room.snapshot().view), 4);
        assert_eq!(room.you(), member("alice", "owner"));
    }
    assert_eq!(add(&one, 1).await, 5);
}

#[tokio::test]
async fn c03_reports_refusals_and_failures_as_different_errors() {
    let host = host().await;
    let alice = host.open("alice", options()).await;
    let refused = async |room_type, options| alice.join(room_type, &new_id(), options).await.unwrap_err();
    let error = refused("counter", JoinOptions::new()).await;
    assert!(matches!(&error, Error::Room { code, .. } if code == "room-not-found"), "{error:?}");
    assert_fails!(refused("no-such-type", create()).await, Error::Room { .. });
    let error = refused("counter", create().settings(&json!({ "deny": true }))).await;
    assert!(matches!(&error, Error::Rejected { code, .. } if code == "create-denied"), "{error:?}");

    let (room, _seen) = join(&alice, "counter", &new_id(), create()).await;
    let amount = json!({ "amount": 5 });
    let error = room.request("add-then-reject", &amount).await.unwrap_err();
    let is_nope = |reason: &Option<String>| reason.as_deref() == Some("nope");
    assert!(
        matches!(&error, Error::Rejected { code, reason } if code == "custom-code" && is_nope(reason)),
        "{error:?}"
    );
    let error = room.request("add-then-throw", &amount).await.unwrap_err();
    assert!(matches!(&error, Error::Room { code, .. } if code == "handler-error"), "{error:?}");
    assert!(room.request("no-such-command", &()).await.is_err());
    assert_eq!(add(&room, 1).await, 1, "nothing was changed");

    let error = Client::connect(&host.url(), options().username("x").client_id("short")).await.unwrap_err();
    assert_fails!(error, Error::Connect(ConnectError { reason_code: Some(0x85), .. }));
}

#[tokio::test]
async fn c04_follows_presence() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (room, seen) = join(&alice, "short-grace", &id, create()).await;
    let _bob_room = join(&bob, "short-grace", &id, JoinOptions::new()).await;
    until("bob online", || seen.presence_of("bob", PresenceStatus::Online) > 0).await;

    bob.close().await;
    until("bob reconnecting", || seen.presence_of("bob", PresenceStatus::Reconnecting) > 0).await;
    until("bob left", || seen.presence_of("bob", PresenceStatus::Left) > 0).await;
    assert_eq!(*room.members(), [member("alice", "owner")]);
}

#[tokio::test]
async fn c05_reconnects_by_itself_gets_the_state_back_and_goes_on_without_duplicates() {
    let host = host().await;
    for options in both_qos() {
        let id = new_id();
        let (alice, bob) = (host.open("alice", options.clone()).await, host.open("bob", options).await);
        let (alice_room, alice_sees) = join(&alice, "counter", &id, create()).await;
        let (_bob_room, bob_sees) = join(&bob, "counter", &id, JoinOptions::new()).await;
        let states = watch_states(bob.state_changes());

        add(&alice_room, 1).await;
        host.disconnect(&bob).await;
        until("bob notices the drop", || states.len() > 0).await;
        add(&alice_room, 1).await; // bob misses this one, or gets it right after he is back
        until("bob reconnects", || states.last() == Some(ClientState::Connected)).await;
        until("bob gets a new snapshot", || bob_sees.snapshots.len() >= 2).await;
        until("bob has the missed change", || bob_sees.values.last() == Some(2)).await;
        until("alice sees bob back", || alice_sees.presence_of("bob", PresenceStatus::Online) > 0).await;
        add(&alice_room, 1).await;
        until("bob receives the next event", || bob_sees.values.last() == Some(3)).await;

        // What the app saw never went backwards and never repeated an event.
        assert!(bob_sees.values.all().is_sorted());
        assert!(bob_sees.seqs.all().is_sorted_by(|one, next| one < next));
        assert_eq!(alice_sees.presence_of("bob", PresenceStatus::Left), 0);
    }
}

#[tokio::test]
async fn c06_converges_when_the_last_event_is_lost_and_the_room_goes_quiet() {
    let host = host().await;
    let id = new_id();
    let alice = host.open("alice", options()).await;
    let bob = host.open("bob", options().sync_interval(milliseconds(800))).await;
    let (alice_room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;
    host.drop(&bob, "changed", 1).await;
    add(&alice_room, 7).await;
    until("bob catches up through a sync", || seen.snapshots.last() == Some(7)).await;
    // The event itself was never delivered; its effect arrived with the snapshot.
    assert_eq!(seen.seqs.len(), 0);
    add(&alice_room, 1).await;
    until("events continue after the snapshot", || seen.values.last() == Some(8)).await;
}

#[tokio::test]
async fn c07_repairs_a_gap_in_the_middle_of_the_stream() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (alice_room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;
    add(&alice_room, 1).await;
    host.drop(&bob, "changed", 1).await;
    add(&alice_room, 1).await; // lost
    add(&alice_room, 1).await; // arrives, but cannot be placed yet
    until("bob ends on the right value", || seen.values.last() == Some(3)).await;
    assert!(seen.values.all().is_sorted());
    assert!(seen.snapshots.len() >= 2, "a snapshot closed the gap");
    add(&alice_room, 1).await;
    until("and keeps following", || seen.values.last() == Some(4)).await;
}

#[tokio::test]
async fn c08_sends_a_request_again_whose_reply_was_lost_and_the_command_still_runs_once() {
    let host = host().await;
    for options in both_qos() {
        let alice = host.open("alice", options.retry_interval(milliseconds(300))).await;
        let (room, _seen) = join(&alice, "pcounter", &new_id(), create()).await;
        host.drop(&alice, "$reply", 1).await;
        assert_eq!(add(&room, 5).await, 5);
        assert_eq!(add(&room, 0).await, 5);
    }
}

#[tokio::test]
async fn c09_reports_an_unknown_outcome_not_a_rejection_when_no_reply_ever_arrives() {
    let host = host().await;
    let impatient = options().retry_interval(milliseconds(200)).request_timeout(milliseconds(1000));
    let alice = host.open("alice", impatient).await;
    let (room, _seen) = join(&alice, "counter", &new_id(), create()).await;
    host.drop(&alice, "$reply", 1000).await;
    assert_fails!(room.request("add", &json!({ "amount": 5 })).await, Err(Error::OutcomeUnknown { .. }));
    host.drop(&alice, "$reply", 0).await;
    assert_eq!(add(&room, 0).await, 5, "it was applied, exactly once");
}

#[tokio::test]
async fn c10_finishes_a_request_that_was_in_flight_when_the_connection_dropped() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, bob_sees) = join(&bob, "counter", &id, JoinOptions::new()).await;

    // The command is applied, but its reply is lost and then the connection goes too.
    host.drop(&alice, "$reply", 1).await;
    let same_room = room.clone();
    let in_flight = start(async move { same_room.request("add-async", &json!({ "amount": 3 })).await }).await;
    until("the command to be applied", || bob_sees.values.last() == Some(3)).await;
    host.disconnect(&alice).await;

    // After the reconnect it is sent again under the same command id, and the room answers from its memory.
    until("the request is over", || in_flight.is_over()).await;
    assert_eq!(in_flight.succeeded().as_str(), "3");
    assert_eq!(add(&room, 0).await, 3);
}

#[tokio::test]
async fn c11_fails_fast_instead_of_queueing_while_there_is_no_connection() {
    let host = host().await;
    let two_seconds = milliseconds(2000);
    let alice = host.open("alice", Options::new().reconnect_delay(two_seconds).max_reconnect_delay(two_seconds)).await;
    let (room, _seen) = join(&alice, "counter", &new_id(), create()).await;
    host.disconnect(&alice).await;
    until("alice notices the drop", || alice.state() == ClientState::Reconnecting).await;
    let amount = json!({ "amount": 1 });
    assert_fails!(room.request("add", &amount).await, Err(Error::NotConnected));
    assert_fails!(room.send("add", &amount), Err(Error::NotConnected));
    until("alice reconnects", || alice.state() == ClientState::Connected).await;
    assert_eq!(add(&room, 1).await, 1);
}

#[tokio::test]
async fn c12_keeps_a_player_with_two_clients_online_while_both_reconnect() {
    let host = host().await;
    let id = new_id();
    let watcher = host.open("watcher", options()).await;
    let (watcher_room, watcher_sees) = join(&watcher, "seconds-grace", &id, create()).await;
    let clients = [host.open("alice", options()).await, host.open("alice", options()).await];
    let (_one, one_sees) = join(&clients[0], "seconds-grace", &id, JoinOptions::new()).await;
    let (_other, other_sees) = join(&clients[1], "seconds-grace", &id, JoinOptions::new()).await;
    let states = clients.each_ref().map(|client| watch_states(client.state_changes()));
    for client in &clients {
        host.disconnect(client).await;
    }
    until("both reconnect", || states.iter().all(|states| states.len() == 2)).await;
    sleep(milliseconds(3500)).await; // longer than this room type's grace period

    add(&watcher_room, 4).await;
    until("both receive it", || [&one_sees, &other_sees].iter().all(|seen| seen.values.last() == Some(4))).await;
    assert_eq!(one_sees.seqs.last(), other_sees.seqs.last());
    assert_eq!(watcher_sees.presence_of("alice", PresenceStatus::Left), 0);
    let is_alice_online = |member: &Member| member.player == "alice" && member.status == PresenceStatus::Online;
    assert!(watcher_room.members().iter().any(is_alice_online));
}

#[tokio::test]
async fn c13_reconnects_with_a_new_token_when_the_server_closes_for_an_expired_one() {
    let host = host().await;
    let id = new_id();
    let tokens = Arc::new(AtomicU32::new(0));
    let given = tokens.clone();
    let bob = host.open("bob", options()).await;
    // The longest delay is more than a connection lasts here, so that lasting does not start the back-off again.
    let with_tokens = Options::new()
        .reconnect_delay(milliseconds(100))
        .max_reconnect_delay(milliseconds(10_000))
        .token_provider(move || {
            let lasting = if given.fetch_add(1, Ordering::SeqCst) < 2 { 1500 } else { 60_000 };
            async move { Ok::<_, Error>(format!("expires-in-ms:{lasting}")) }
        });
    let alice = host.open("alice", with_tokens).await;
    let (alice_room, alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, bob_sees) = join(&bob, "counter", &id, JoinOptions::new()).await;
    let changes = Log::new();
    let (seen, mut states) = (changes.clone(), alice.state_changes());
    tokio::spawn(async move {
        while let Some(state) = states.next().await {
            seen.add((state, Instant::now()));
        }
    });

    until("alice's token expires twice", || changes.len() == 4).await;
    let (states, times): (Vec<_>, Vec<_>) = changes.all().into_iter().unzip();
    let (reconnecting, connected) = (ClientState::Reconnecting, ClientState::Connected);
    assert_eq!(states, [reconnecting, connected, reconnecting, connected]);
    assert_eq!(tokens.load(Ordering::SeqCst), 3);
    // The first delay each time, 0.1 s with its spread, and not twice as much the second time.
    assert!(times[1] - times[0] < milliseconds(1000) && times[3] - times[2] < milliseconds(1000), "{times:?}");
    until("alice joins her room again", || alice_sees.snapshots.len() >= 2).await;
    assert_eq!(add(&alice_room, 1).await, 1);
    until("bob receives alice's change", || bob_sees.values.last() == Some(1)).await;
    assert_eq!(alice_room.you(), member("alice", "owner"));
    assert_eq!(bob_sees.presence_of("alice", PresenceStatus::Left), 0);
}

#[tokio::test]
async fn c14_closes_a_room_whose_rejoin_cannot_be_read_and_does_not_try_again() {
    let host = host().await;
    let alice = host.open("alice", options()).await;
    let (_room, seen) = join(&alice, "strict-return", &new_id(), create().data("nonsense")).await;
    host.disconnect(&alice).await;
    until("the room closes because its rejoin cannot be read", || seen.closed.len() > 0).await;
    let (reason, message) = seen.closed.last().unwrap();
    assert_eq!(reason, ClosedReason::Removed);
    assert!(
        message.as_ref().is_some_and(|message| message.starts_with("The payload could not be read")),
        "{message:?}"
    );
    until("alice is connected again", || alice.state() == ClientState::Connected).await;
    sleep(milliseconds(300)).await; // a rejoin tried again would come within a few reconnect delays
    assert_eq!(seen.closed.len(), 1);
    assert_eq!(alice.state(), ClientState::Connected);
}

#[tokio::test]
async fn c15_tells_the_app_when_it_is_kicked_when_the_room_closes_and_when_the_room_is_lost() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (alice_room, alice_sees) = join(&alice, "counter", &id, create()).await;
    let (bob_room, bob_sees) = join(&bob, "counter", &id, JoinOptions::new()).await;
    request(&alice_room, "kick", json!({ "player": "bob" })).await;
    until("bob is told", || bob_sees.closed.len() == 1).await;
    assert_fails!(bob_room.request("add", &json!({ "amount": 1 })).await, Err(Error::RoomClosed { .. }));
    assert_eq!(alice_sees.closed.len(), 0);
    request(&alice_room, "close", Value::Null).await;
    until("alice is told", || alice_sees.closed.len() == 1).await;
    assert_eq!(bob_sees.closed.all(), [(ClosedReason::Kicked, Some("bye".to_owned()))]);
    assert_eq!(alice_sees.closed.all(), [(ClosedReason::Closed, Some("done".to_owned()))]);

    // An in-memory room whose server-side state disappears.
    let (lost, _seen) = join(&alice, "counter", &new_id(), create()).await;
    request(&lost, "deactivate", Value::Null).await;
    until("alice learns the room is lost", || lost.closed_reason() == Some(ClosedReason::Lost)).await;
}

#[tokio::test]
async fn c16_follows_a_room_with_storage_that_restarted_without_the_app_doing_anything() {
    let host = host().await;
    let alice = host.open("alice", options()).await;
    let (room, seen) = join(&alice, "pcounter", &new_id(), create()).await;
    add(&room, 9).await;
    request(&room, "deactivate", Value::Null).await;
    until("a snapshot from the restarted room", || seen.snapshots.last() == Some(9)).await;
    assert_eq!(add(&room, 1).await, 10);
    until("events flow in the new epoch", || seen.values.last() == Some(10)).await;
    assert_eq!(room.closed_reason(), None);
}

#[tokio::test]
async fn c17_stops_following_a_room_after_leaving_it() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (alice_room, alice_sees) = join(&alice, "counter", &id, create()).await;
    let (bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;
    bob_room.leave().await;
    // He keeps his seat for the room's grace period.
    until("alice sees him go", || alice_sees.presence_of("bob", PresenceStatus::Reconnecting) == 1).await;
    add(&alice_room, 1).await;
    sleep(milliseconds(300)).await;
    assert_eq!(seen.seqs.len(), 0);
    assert_eq!(bob_room.closed_reason(), Some(ClosedReason::Left));
    assert_fails!(bob_room.request("add", &json!({ "amount": 1 })).await, Err(Error::RoomClosed { .. }));
}

#[tokio::test]
async fn c18_gets_every_kept_event_once_and_in_order_across_a_reconnect_and_pages_back_to_older_ones() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (alice_room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    say(&alice_room, "before bob").await;
    let (bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;
    say(&alice_room, "one").await;
    until("bob receives the first kept event", || seen.said.len() == 1).await;
    let states = watch_states(bob.state_changes());
    host.disconnect(&bob).await;
    until("bob notices the drop", || states.len() > 0).await;
    say(&alice_room, "two").await; // bob misses these, or gets them right after joining again
    request(&alice_room, "typing", Value::Null).await;
    say(&alice_room, "three").await;
    until("bob has the kept events he missed", || seen.said.len() == 3).await;
    say(&alice_room, "four").await;
    until("bob has every kept event", || seen.said.len() == 4).await;

    // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
    let said = seen.said.all().join(", ").replace(" (replayed)", "");
    assert_eq!(said, "one, two, three, four");
    assert_eq!(seen.positions.all(), [2, 3, 4, 5]);

    // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
    let page = bob_room.history(HistoryOptions::new()).await.unwrap();
    let [event] = &page.events[..] else { panic!("{page:?}") };
    assert_eq!((&*event.name, event.history_position, &*text_of(event, "text")), ("said", Some(1), "before bob"));
    assert!(!page.more);
    assert!(bob_room.history(HistoryOptions::new()).await.unwrap().events.is_empty());

    // A named position reads from there, however often.
    let page = bob_room.history(HistoryOptions::new().limit(2).before(5)).await.unwrap();
    assert_eq!(Vec::from_iter(page.events.iter().map(|event| event.history_position.unwrap())), [3, 4]);
    assert!(page.more);
}

#[tokio::test]
async fn c19_replays_kept_events_that_were_lost_on_the_way_before_the_snapshot_that_repairs_the_gap() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", options()).await);
    let (alice_room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;

    // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's answer to
    // bob's place brings the two that were lost, and the third again, which is not given twice.
    host.drop(&bob, "said", 2).await;
    for text in ["one", "two", "three"] {
        say(&alice_room, text).await;
    }
    until("bob has the kept events that were lost", || seen.texts.len() == 5).await;
    say(&alice_room, "four").await;
    until("bob receives the next kept event", || seen.texts.len() == 6).await;
    let want = ["snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"];
    assert_eq!(seen.texts.all(), want);
}

#[tokio::test]
async fn c20_gets_what_was_kept_while_it_was_out_after_it_was_removed_before_anything_was_kept() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", away_for_long()).await);

    // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
    let (alice_room, alice_sees) = join(&alice, "quiet", &id, create()).await;
    let (_bob_room, seen) = join(&bob, "quiet", &id, JoinOptions::new()).await;
    add(&alice_room, 1).await;
    until("bob receives an event", || seen.values.last() == Some(1)).await;
    host.disconnect(&bob).await;
    until("bob is removed", || alice_sees.presence_of("bob", PresenceStatus::Left) > 0).await;
    say(&alice_room, "one").await;
    say(&alice_room, "two").await;
    until("bob has what was kept while he was out", || seen.said.len() == 2).await;
    say(&alice_room, "three").await;
    until("bob receives the next kept event", || seen.said.len() == 3).await;
    assert_eq!(seen.said.all(), ["one (replayed)", "two (replayed)", "three"]);
}

#[tokio::test]
async fn c21_follows_the_room_again_after_it_was_removed_while_away() {
    let host = host().await;
    let id = new_id();
    let (alice, bob) = (host.open("alice", options()).await, host.open("bob", away_for_long()).await);
    let (alice_room, alice_sees) = join(&alice, "quick", &id, create()).await;
    let (bob_room, seen) = join(&bob, "quick", &id, JoinOptions::new()).await;
    for _ in 0..3 {
        add(&alice_room, 1).await;
    }
    until("bob receives three events", || seen.values.last() == Some(3)).await;
    host.disconnect(&bob).await;
    until("bob is removed", || alice_sees.presence_of("bob", PresenceStatus::Left) > 0).await;
    add(&alice_room, 10).await;
    say(&alice_room, "while bob was out").await;

    // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
    until("bob is back", || alice_sees.presence_of("bob", PresenceStatus::Online) == 2).await;
    until("bob has the state as it is now", || seen.snapshots.last() == Some(13)).await;
    assert_eq!(seen.said.all(), ["while bob was out (replayed)"]);

    // and the events after it, none of them dropped as one he already has.
    add(&alice_room, 1).await;
    until("bob receives the next event", || seen.values.last() == Some(14)).await;
    assert_eq!(bob_room.closed_reason(), None);
}

/// Reads the invites in the user's channel.
fn watch_invites(user: &UserChannel) -> Log<String> {
    let games = Log::new();
    let (seen, mut updates) = (games.clone(), user.updates());
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            if let Update::Event(event) = update {
                seen.add(text_of(&event, "game"));
            }
        }
    });
    games
}

#[tokio::test]
async fn c22_gets_notices_from_server_code_on_every_client_of_its_user_from_the_moment_it_is_connected() {
    let host = host().await;
    let player = format!("user-{}", new_id());
    let first = host.open(&player, options()).await;

    // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent. It is not lost
    // either when the app asks for the updates only later.
    assert_eq!(host.notify(&player, "g1", false, 0).await, "Sent");
    let first_sees = watch_invites(&first.user().unwrap());
    let second = host.open(&player, options()).await;
    assert_eq!(host.notify(&player, "g2", true, 0).await, "Sent");
    let second_sees = watch_invites(&second.user().unwrap());
    until("both get the notices", || first_sees.len() == 2 && second_sees.len() == 1).await;
    assert_eq!(first_sees.all(), ["g1", "g2"]);
    assert_eq!(second_sees.all(), ["g2"]);
}

#[tokio::test]
async fn c23_gives_a_new_client_the_notices_kept_while_the_user_had_nothing_open_before_live_ones() {
    let host = host().await;
    let player = format!("user-{}", new_id());
    assert_eq!(host.notify(&player, "g1", true, 0).await, "Kept");
    assert_eq!(host.notify(&player, "lost", false, 0).await, "Dropped");
    let client = host.open(&player, options()).await;
    let seen = watch_invites(&client.user().unwrap());
    until("the kept notice", || seen.len() == 1).await;
    assert_eq!(host.notify(&player, "g2", false, 0).await, "Sent");
    until("the live notice", || seen.len() == 2).await;
    assert_eq!(seen.all(), ["g1 (replayed)", "g2"]);
}

#[tokio::test]
async fn c42_reconnects_and_goes_on_after_a_message_larger_than_it_accepts() {
    let host = host().await;
    let player = format!("user-{}", new_id());
    let options = options().max_incoming_message_bytes(4096).reconnect_delay(Duration::from_millis(100));
    let client = host.open(&player, options).await;
    let (room, _sights) = join(&client, "counter", &new_id(), JoinOptions::new().create(true)).await;
    let mut states = client.state_changes();
    // The server does not keep it. One that it keeps would come again with every snapshot.
    assert_eq!(host.notify(&player, "g1", false, 5000).await, "Sent");
    for want in [ClientState::Reconnecting, ClientState::Connected] {
        assert_eq!(timeout(Duration::from_secs(10), states.next()).await.unwrap(), Some(want));
    }
    let answer: i64 = room.request("add", &json!({ "amount": 1 })).await.unwrap().decode().unwrap();
    assert_eq!(answer, 1);
}

#[tokio::test]
async fn c24_pages_the_history_of_a_new_client_on_from_its_catch_up_however_early_the_app_asks() {
    let host = host().await;
    let player = format!("user-{}", new_id());

    // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
    for game in ["g1", "g2", "g3"] {
        assert_eq!(host.notify(&player, game, true, 20_000).await, "Kept");
    }
    let client = host.open(&player, options()).await;
    let user = client.user().unwrap();
    let mut read = Vec::new();
    for _ in 0..2 {
        for event in user.history(HistoryOptions::new().limit(1)).await.unwrap().events {
            read.push((event.history_position.unwrap(), text_of(&event, "game").replace(" (replayed)", "")));
        }
    }
    assert_eq!(read, [(2, "g2".to_owned()), (1, "g1".to_owned())]);
}

#[tokio::test]
async fn comes_back_with_its_rooms_after_pause_and_resume_and_keeps_its_seat() {
    let host = host().await;
    let id = new_id();
    let alice = host.open("alice", options()).await;
    let five_seconds = milliseconds(5000);
    let bob = host.open("bob", Options::new().reconnect_delay(five_seconds).max_reconnect_delay(five_seconds)).await;
    let (alice_room, alice_sees) = join(&alice, "counter", &id, create()).await;
    let (bob_room, seen) = join(&bob, "counter", &id, JoinOptions::new()).await;
    bob.pause();
    assert_eq!(bob.state(), ClientState::Paused);
    until("alice sees bob away", || alice_sees.presence_of("bob", PresenceStatus::Reconnecting) > 0).await;
    add(&alice_room, 1).await;
    say(&alice_room, "hello").await;
    assert_fails!(bob_room.request("add", &json!({ "amount": 1 })).await, Err(Error::NotConnected));

    let started = Instant::now();
    bob.resume();
    until("bob has caught up", || seen.said.len() > 0 && seen.snapshots.last() == Some(1)).await;
    assert!(started.elapsed() < milliseconds(3000), "not after the back-off of 5 s");
    assert_eq!(seen.said.all(), ["hello (replayed)"]);
    assert_eq!(add(&bob_room, 1).await, 2);
    assert_eq!(alice_sees.presence_of("bob", PresenceStatus::Left), 0);

    // On a connection that is there, resume only looks.
    let states = watch_states(bob.state_changes());
    bob.resume();
    sleep(milliseconds(500)).await;
    assert_eq!(states.len(), 0);
    assert_eq!(add(&bob_room, 1).await, 3);
}

#[tokio::test]
async fn sends_and_reads_text_and_numbers_as_they_are() {
    let host = host().await;
    let alice = host.open("alice", options()).await;
    let (room, seen) = join(&alice, "counter", &new_id(), create()).await;
    let text = "Zürich 🎲 \0 \"quoted\" <&>\u{2028}";
    say(&room, text).await;
    until("the text comes back", || seen.said.len() > 0).await;
    assert_eq!(seen.said.last().unwrap(), text);
    let large = (1_i64 << 53) + 1;
    assert_eq!(request(&room, "stamp", json!({ "at": large })).await.decode::<i64>().unwrap(), large);
}

#[tokio::test]
async fn follows_a_room_that_sends_faster_than_the_app_reads() {
    let host = host().await;
    let id = new_id();
    let alice = host.open("alice", options()).await;
    let bob = host.open("bob", options().max_pending_updates(20)).await;
    let (alice_room, _alice_sees) = join(&alice, "counter", &id, create()).await;
    let (_bob_room, mut updates) = bob.join("counter", &id, JoinOptions::new()).await.unwrap();
    let values = Log::new();
    let seen = values.clone();
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            match update {
                Update::Snapshot(snapshot) => seen.add(value_of(&snapshot.view)),
                Update::Event(event) => {
                    seen.add(value_of(&event.data));
                    sleep(milliseconds(2)).await;
                }
                _ => {}
            }
        }
    });
    for _ in 0..10 {
        let adding = Vec::from_iter((0..30).map(|_| {
            let room = alice_room.clone();
            tokio::spawn(async move { add(&room, 1).await })
        }));
        for call in adding {
            call.await.unwrap();
        }
    }
    until("bob ends where the room is", || values.last() == Some(300)).await;
    assert!(values.all().is_sorted());
}
