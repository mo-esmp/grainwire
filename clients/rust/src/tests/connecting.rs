//! Making a connection and keeping one, against a gateway the test scripts.

use std::error::Error as _;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Weak};
use std::time::Duration;

use super::scripted::{
    Acceptance, Gateway, assert_fails, changed, leaving, requesting, settle, snapshot, start, syncing, watch,
    watch_states,
};
use crate::options::random_fraction;
use crate::{Client, ClientState, ConnectError, Error, HistoryOptions, JoinOptions, Options};

fn connect_error(error: Error) -> ConnectError {
    match error {
        Error::Connect(error) => error,
        other => panic!("the error is {other:?}"),
    }
}

fn first() -> String {
    snapshot("e1", 0, 0, "")
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_that_is_refused_fails_with_the_reason_of_the_server() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().refuse(Some(0x87)).await;
    assert_eq!(connect_error(connecting.failed()).reason_code(), Some(0x87));
    g.wait(60_000).await;
    assert_eq!(g.connections(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_that_takes_too_long_fails_and_is_not_tried_again() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new().connect_timeout(Duration::from_secs(2))).await;
    g.wait(1900).await;
    assert!(!connecting.is_over());
    g.wait(100).await;
    assert_eq!(connect_error(connecting.failed()).to_string(), "timed out while connecting");
    assert!(g.connection().is_closed());
    g.wait(60_000).await;
    assert_eq!(g.connections(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_waits_for_its_token_no_longer_than_for_the_rest() {
    let g = Gateway::new();
    let held = Arc::new(());
    let used = Arc::downgrade(&held);
    let options = Options::new().connect_timeout(Duration::from_secs(2)).token_provider(move || {
        let held = held.clone();
        async move {
            std::future::pending::<()>().await;
            drop(held);
            Ok::<_, Error>(String::new())
        }
    });
    let connecting = g.connecting(options).await;
    assert_eq!(used.strong_count(), 2);
    g.wait(2000).await;
    connect_error(connecting.failed());
    assert_eq!(used.strong_count(), 0, "neither the provider nor its future is kept");
    assert_eq!(g.connections(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_fails_with_the_error_of_the_token_provider() {
    let g = Gateway::new();
    let options = Options::new().token_provider(|| async { Err::<String, _>("signed out") });
    let error = connect_error(g.connecting(options).await.failed());
    assert_eq!(error.to_string(), "there is no token: signed out");
    assert_eq!(std::error::Error::source(&error).unwrap().to_string(), "signed out");
    assert_eq!(g.connections(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_that_ends_the_moment_it_is_made_fails() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().end(Some(0x8B)).await;
    assert_eq!(connect_error(connecting.failed()).reason_code(), Some(0x8B));
    assert!(g.connection().is_closed());
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_is_given_up_when_nobody_waits_for_it() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    connecting.give_up().await;
    assert!(g.connection().is_closed());
    g.wait(60_000).await;
    assert_eq!(g.connections(), 1);
}

// The protocol version

#[tokio::test(start_paused = true)]
async fn c25_the_client_goes_on_with_a_server_that_names_its_version_or_none() {
    for versions in [&[][..], &["1"], &["1", "1"]] {
        let g = Gateway::new();
        let client = g.connected(Options::new(), Acceptance { versions, ..Acceptance::default() }).await;
        assert_eq!(client.state(), ClientState::Connected);
        assert_eq!((client.player_id().as_str(), client.id().as_str()), ("alice", "c1"));
        assert_eq!(g.connection().subscribed(), ["clients/c1/inbox at QoS 0"]);
    }
}

#[tokio::test(start_paused = true)]
async fn c26_a_first_connection_to_a_server_of_another_version_fails_and_names_both_versions() {
    for versions in [&["2"][..], &["1", "2"], &["2", "1"]] {
        let g = Gateway::new();
        let connecting = g.connecting(Options::new()).await;
        g.connection().accept(Acceptance { versions, ..Acceptance::default() }).await;
        let error = connect_error(connecting.failed());
        assert_eq!(error.reason_code(), None);
        assert_eq!(
            error.to_string(),
            "the server speaks version 2 of the GrainWire protocol, and this client speaks version 1"
        );
        assert!(g.connection().subscribed().is_empty());
        assert!(g.connection().is_closed());
        g.wait(60_000).await;
        assert_eq!(g.connections(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn c27_the_client_keeps_trying_after_a_reconnect_until_a_server_speaks_its_version() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.connection().end(None).await;

    // Servers are being updated: the next few connections reach one that speaks version 2 only.
    for wait in [500, 1000, 2000] {
        let ended_at = g.now();
        g.wait(wait).await;
        assert_eq!(g.connection().at - ended_at, Duration::from_millis(wait));
        g.connection().accept(Acceptance { versions: &["2"], ..Acceptance::default() }).await;
        assert!(g.connection().is_closed());
        assert!(g.connection().subscribed().is_empty());
        assert_eq!(client.state(), ClientState::Reconnecting);
    }

    assert_eq!(g.sent("sys/join").len(), 1);
    g.wait(4000).await;
    g.connection().accept(Acceptance { versions: &["1"], ..Acceptance::default() }).await;
    assert_eq!(client.state(), ClientState::Connected);
    g.until_sent("sys/join", 2).await;
}

// The reconnect back-off

fn fast_back_off() -> Options {
    Options::new().reconnect_delay(Duration::from_millis(100)).max_reconnect_delay(Duration::from_secs(2))
}

/// Ends the connection, and returns how long the client waits before it tries again.
async fn wait_after_end(g: &Gateway, reason_code: Option<u8>) -> u128 {
    let (attempts, ended_at) = (g.connections(), g.now());
    g.connection().end(reason_code).await;
    while g.connections() == attempts {
        assert!(g.now() < ended_at + Duration::from_secs(60), "the client does not try to reconnect");
        g.wait(25).await;
    }
    (g.connection().at - ended_at).as_millis()
}

#[tokio::test(start_paused = true)]
async fn c28_the_back_off_is_kept_when_every_connection_ends_soon_after_it_was_made() {
    let g = Gateway::new();
    let _client = g.connected(fast_back_off(), Acceptance::default()).await;
    let mut waits = Vec::new();
    for _ in 0..6 {
        waits.push(wait_after_end(&g, None).await);
        g.connection().accept(Acceptance::default()).await;
    }
    assert_eq!(waits, [100, 200, 400, 800, 1600, 2000]);
}

#[tokio::test(start_paused = true)]
async fn c28_the_back_off_starts_again_once_a_connection_has_lasted_as_long_as_the_longest_wait() {
    let g = Gateway::new();
    let _client = g.connected(fast_back_off(), Acceptance::default()).await;
    for (lasts, wait) in [(0, 100), (0, 200), (2000, 100)] {
        g.wait(lasts).await;
        assert_eq!(wait_after_end(&g, None).await, wait);
        g.connection().accept(Acceptance::default()).await;
    }
}

/// A provider of the tokens "t1", "t2" and so on. There is none in place of the one `missing` names.
fn numbered_tokens(options: Options, missing: usize) -> Options {
    let count = Arc::new(AtomicUsize::new(0));
    options.token_provider(move || {
        let number = count.fetch_add(1, Ordering::Relaxed) + 1;
        async move { if number == missing { Err("no token") } else { Ok(format!("t{number}")) } }
    })
}

#[tokio::test(start_paused = true)]
async fn the_back_off_starts_again_with_a_new_token_when_the_token_expired() {
    let g = Gateway::new();
    let _client = g.connected(numbered_tokens(fast_back_off(), 0), Acceptance::default()).await;
    // Closed for another reason, it goes on where it was.
    for (reason_code, wait) in [(None, 100), (None, 200), (Some(0xA0), 100), (Some(0x8B), 200)] {
        assert_eq!(wait_after_end(&g, reason_code).await, wait);
        if reason_code == Some(0xA0) {
            assert_eq!(g.connection().credentials(), ("token".to_owned(), Some("t4".to_owned())));
        }
        g.connection().accept(Acceptance::default()).await;
    }
}

#[tokio::test(start_paused = true)]
async fn the_back_off_goes_on_while_the_server_cannot_be_reached_or_there_is_no_token() {
    let g = Gateway::new();
    let _client = g.connected(numbered_tokens(fast_back_off(), 4), Acceptance::default()).await;
    g.wait(5000).await;

    // The first wait is short, because the connection had lasted. No attempt after it connects.
    assert_eq!(wait_after_end(&g, None).await, 100);
    // The attempt after 400 ms has no token, so it opens no connection: 400 and 800 make one wait of 1,200.
    for wait in [200, 1200, 1600, 2000] {
        let failed_at = g.now();
        g.connection().refuse(None).await;
        g.wait(wait).await;
        assert_eq!(g.connection().at - failed_at, Duration::from_millis(wait));
    }
}

#[tokio::test(start_paused = true)]
async fn an_attempt_that_takes_too_long_is_given_up() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    g.connection().end(None).await;
    g.wait(500).await;
    let hanging = g.connection();
    g.wait(9900).await;
    assert!(!hanging.is_closed());
    g.wait(100).await;
    assert!(hanging.is_closed());
    g.wait(1000).await;
    g.connection().accept(Acceptance::default()).await;
    assert_eq!(g.connections(), 3);
    assert_eq!(client.state(), ClientState::Connected);
}

#[tokio::test(start_paused = true)]
async fn what_arrives_on_a_connection_the_client_has_left_is_not_read() {
    let g = Gateway::new();
    let (client, _room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let left = g.connection();
    g.reconnected(Acceptance::default()).await;
    left.receive(changed("e1", 1, 1, "").as_bytes());
    left.end(None).await;
    assert_eq!(seen.all(), ["S0"]);
    assert_eq!(client.state(), ClientState::Connected);
}

#[tokio::test(start_paused = true)]
async fn the_app_is_told_of_every_change_of_the_state() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let states = watch_states(client.state_changes()).await;
    g.reconnected(Acceptance::default()).await;
    client.close().await;
    settle().await;
    assert_eq!(states.all(), ["Reconnecting", "Connected", "Disconnected", "end"]);
    assert_eq!(watch_states(client.state_changes()).await.all(), ["end"]);
}

#[tokio::test(start_paused = true)]
async fn of_a_thousand_changes_of_the_state_that_wait_the_oldest_go() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let mut changes = client.state_changes();
    client.pause();
    for _ in 0..500 {
        client.resume();
        client.pause();
    }
    assert_eq!(changes.next().await, Some(ClientState::Reconnecting));
    drop(client);
    let mut left = 0;
    while changes.next().await.is_some() {
        left += 1;
    }
    assert_eq!(left, 1000, "the rest, and the last");
}

// The MQTT quality of service

#[tokio::test(start_paused = true)]
async fn requests_and_the_inbox_have_the_qos_the_app_asks_for() {
    for (options, requests, inbox) in [(Options::new(), 1, 0), (Options::new().command_qos(2).inbox_qos(2), 2, 2)] {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(options, &first()).await;
        assert_eq!(g.connection().subscribed(), [format!("clients/c1/inbox at QoS {inbox}")]);
        requesting(&room, "add").await;
        room.send("add", &()).unwrap();
        let levels: Vec<_> = g.published().iter().map(|published| published.qos).collect();
        assert_eq!(levels, [requests; 3]);
    }
}

#[tokio::test(start_paused = true)]
async fn a_request_fails_at_once_when_the_server_takes_no_message_at_its_qos() {
    let g = Gateway::new();
    let with = Acceptance { maximum_qos: Some(1), ..Acceptance::default() };
    let client = g.connected(Options::new().command_qos(2), with).await;
    let error = g.joining(&client, "r1", JoinOptions::new()).await.failed();
    assert!(matches!(&error, Error::NotSent { message } if message.contains("QoS 2")), "{error:?}");
    assert!(g.published().is_empty());
}

#[tokio::test(start_paused = true)]
async fn a_request_that_an_earlier_connection_may_have_delivered_keeps_waiting() {
    let g = Gateway::new();
    let options = Options::new().command_qos(2).request_timeout(Duration::from_secs(5));
    let (_client, room, _updates) = g.joined(options, &first()).await;
    let adding = requesting(&room, "add").await;
    g.reconnected(Acceptance { maximum_qos: Some(1), ..Acceptance::default() }).await;
    g.wait(3000).await;
    assert!(!adding.is_over());
    g.wait(3000).await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    assert_eq!(g.sent("cmd/add").len(), 1);
    assert_fails!(room.send("add", &()).unwrap_err(), Error::NotSent { .. });
    // Nor does a new one wait for its room: no connection to this server would take it.
    assert_fails!(requesting(&room, "add").await.failed(), Error::NotSent { .. });

    // The room is not joined again and again on this connection; the next one takes the join.
    g.wait(30_000).await;
    assert_eq!(g.sent("sys/join").len(), 1);
    g.reconnected(Acceptance::default()).await;
    g.until_sent("sys/join", 2).await;
}

#[tokio::test]
async fn options_are_checked_before_anything_is_sent() {
    const ADDRESS: &str = "ws://127.0.0.1:1/mqtt";
    let short = Duration::from_micros(1);
    let options = Options::new;
    for (name, address, options) in [
        ("command_qos", ADDRESS, options().command_qos(3)),
        ("command_qos", ADDRESS, options().command_qos(0)),
        ("inbox_qos", ADDRESS, options().inbox_qos(3)),
        ("sync_interval", ADDRESS, options().sync_interval(short)),
        ("gap_wait", ADDRESS, options().gap_wait(short)),
        ("request_timeout", ADDRESS, options().request_timeout(short)),
        ("request_timeout", ADDRESS, options().request_timeout(Duration::from_millis(300_001))),
        ("retry_interval", ADDRESS, options().retry_interval(short)),
        ("reconnect_delay", ADDRESS, options().reconnect_delay(short)),
        ("max_reconnect_delay", ADDRESS, options().max_reconnect_delay(short)),
        ("connect_timeout", ADDRESS, options().connect_timeout(Duration::ZERO)),
        ("max_pending_updates", ADDRESS, options().max_pending_updates(0)),
        ("max_incoming_message_bytes", ADDRESS, options().max_incoming_message_bytes(4095)),
        ("max_incoming_message_bytes", ADDRESS, options().max_incoming_message_bytes(268_435_461)),
        ("client_id", ADDRESS, options().client_id("")),
        ("client_id", ADDRESS, options().client_id("x".repeat(70_000))),
        ("username 65535", ADDRESS, options().username("x".repeat(70_000))),
        ("root_certificates", "wss://127.0.0.1:1", options().root_certificates("-----BEGIN CERTIFICATE-----\n")),
        ("address", "https://example.com", options()),
        ("address", "ws://", options()),
        ("address", "example.com", options()),
        ("address", "ws://example.com:port", options()),
    ] {
        match Client::connect(address, options).await {
            Err(Error::InvalidArgument { message }) => {
                assert!(message.contains(name) && message.contains(" be "), "{name}: {message}");
            }
            other => panic!("{name}: {other:?}"),
        }
    }
}

#[test]
fn the_debug_text_of_the_options_does_not_hold_the_token() {
    let options = Options::new().token("secret").client_id("c1");
    let text = format!("{options:?}");
    assert!(text.contains("c1") && !text.contains("secret"), "{text}");
}

#[tokio::test(start_paused = true)]
async fn a_token_that_does_not_expire_is_sent_on_every_connection() {
    let g = Gateway::new();
    let _client = g.connected(Options::new().username("alice").token("t1"), Acceptance::default()).await;
    assert_eq!(g.connection().credentials(), ("alice".to_owned(), Some("t1".to_owned())));
    g.reconnected(Acceptance::default()).await;
    assert_eq!(g.connection().credentials(), ("alice".to_owned(), Some("t1".to_owned())));
}

#[tokio::test(start_paused = true)]
async fn an_error_leads_to_what_the_token_provider_said() {
    let g = Gateway::new();
    let options = Options::new().token_provider(|| async { Err::<String, _>("no luck") });
    let error = g.connecting(options).await.failed();
    assert_eq!(error.source().unwrap().to_string(), "no luck");
    assert!(Error::NotConnected.source().is_none());
}

/// Were all clients to wait equally long, they would all come back at once after a server restarted.
#[test]
fn the_waits_of_clients_are_spread() {
    let waits: Vec<_> = (0..100).map(|_| random_fraction()).collect();
    assert!(waits.iter().all(|wait| (0.0..=1.0).contains(wait)));
    assert!(waits.iter().any(|wait| *wait < 0.25) && waits.iter().any(|wait| *wait > 0.75), "{waits:?}");
}

// The end of a client

#[tokio::test(start_paused = true)]
async fn c41_a_request_that_was_sent_has_an_unknown_outcome_when_the_client_is_closed() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let sent = requesting(&room, "add").await;
    g.reconnected(Acceptance::default()).await;
    let held_back = requesting(&room, "add").await;
    client.close().await;
    settle().await;
    // The server may have done the first one, and only its reply is missing.
    let Error::OutcomeUnknown { command_id } = sent.failed() else { panic!("its outcome is unknown") };
    assert_eq!(command_id, g.sent("cmd/add")[0].cmd());
    assert_fails!(held_back.failed(), Error::NotConnected);
    assert_eq!(g.sent("cmd/add").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_closed_client_ends_what_waits_and_tells_the_app() {
    let g = Gateway::new();
    let (client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let adding = requesting(&room, "add").await;
    let mut pages = Vec::new();
    for _ in 0..2 {
        let room = room.clone();
        pages.push(start(async move { room.history(HistoryOptions::new()).await }).await);
    }
    let joining = g.joining(&client, "r2", JoinOptions::new()).await;
    let checking = syncing(&room).await;
    client.close().await;
    settle().await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    let mut pages = pages.into_iter();
    assert_fails!(pages.next().unwrap().failed(), Error::OutcomeUnknown { .. });
    // The second page waits for the first one, and was not sent.
    assert_fails!(pages.next().unwrap().failed(), Error::NotConnected);
    assert_fails!(joining.failed(), Error::NotConnected);
    checking.succeeded();
    assert_eq!(seen.all(), ["S0", "end"]);
    assert_eq!(client.state(), ClientState::Disconnected);
    assert!(g.connection().is_closed());

    assert_fails!(requesting(&room, "add").await.failed(), Error::NotConnected);
    assert_fails!(syncing(&room).await.failed(), Error::NotConnected);
    assert_fails!(g.joining(&client, "r3", JoinOptions::new()).await.failed(), Error::NotConnected);
    leaving(&room).await.succeeded();
    client.close().await;
}

#[tokio::test(start_paused = true)]
async fn a_client_is_closed_when_the_app_has_dropped_everything_of_it() {
    let g = Gateway::new();
    let (client, room, updates) = g.joined(Options::new(), &first()).await;
    let shared: Weak<_> = Arc::downgrade(&client.handle);
    let (other, user, mut changes) = (client.clone(), client.user(), client.state_changes());
    assert!(user.is_none());
    drop(client);
    drop(other);
    drop(room);
    settle().await;
    assert!(!g.connection().is_closed(), "the updates are left");

    drop(updates);
    settle().await;
    assert!(g.connection().is_closed());
    assert_eq!(changes.next().await, Some(ClientState::Disconnected));
    assert_eq!(changes.next().await, None);
    drop(changes);
    g.wait(1).await;
    // The connections of the scripted gateway hold it still, as their listener.
    assert_eq!(shared.strong_count(), g.connections());
}
