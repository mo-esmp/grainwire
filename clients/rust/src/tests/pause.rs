//! A client that is paused, and a computer that slept, against a gateway the test scripts.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use super::scripted::{
    Acceptance, Gateway, IN_SYNC, JOINED, assert_fails, changed, ok, requesting, settle, snapshot, value_in, watch,
    watch_states,
};
use crate::clock::{Clock, Reading};
use crate::{ClientState, Error, JoinOptions, Options};

fn first() -> String {
    snapshot("e1", 0, 0, "")
}

#[tokio::test(start_paused = true)]
async fn pause_closes_the_connection_stops_every_timer_and_tells_the_app() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    let states = watch_states(client.state_changes()).await;
    client.pause();
    settle().await;
    assert!(g.connection().is_closed());
    assert_eq!(states.all(), ["Paused"]);
    let looks = g.looks();
    g.wait(3_600_000).await;
    assert_eq!(g.looks(), looks, "nothing wakes the client");
    assert_eq!(g.connections(), 1);
    client.pause();
    settle().await;
    assert_eq!(states.all().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_paused_client_fails_new_requests_and_keeps_the_ones_that_wait() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    client.pause();
    assert_fails!(requesting(&room, "add").await.failed(), Error::NotConnected);
    assert_fails!(g.joining(&client, "r2", JoinOptions::new()).await.failed(), Error::NotConnected);
    g.wait(2000).await;
    assert!(!adding.is_over());

    // It goes out again under its own id once the room is back.
    client.resume();
    settle().await;
    g.connection().accept(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    assert_eq!(g.sent("cmd/add").len(), 1);
    g.deliver(&first()).await;
    g.reply(&rejoin, JOINED).await;
    let commands = g.sent("cmd/add");
    assert_eq!(commands.len(), 2);
    assert_eq!(commands[1].cmd(), commands[0].cmd());
    g.reply(&commands[1], &ok("1")).await;
    assert_eq!(adding.succeeded().as_str(), "1");
}

#[tokio::test(start_paused = true)]
async fn pause_stops_an_attempt_to_reconnect() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.connection().end(None).await;
    client.pause();
    g.wait(60_000).await;
    assert_eq!(g.connections(), 1);
    client.resume();
    settle().await;
    assert_eq!(g.connections(), 2);
    g.wait(100).await;
    client.pause();
    assert!(g.connection().is_closed());
    g.wait(60_000).await;
    assert_eq!(g.connections(), 2);
    assert_eq!(client.state(), ClientState::Paused);
}

#[tokio::test(start_paused = true)]
async fn resume_connects_at_once_with_a_new_token_and_the_rooms_catch_up() {
    let g = Gateway::new();
    let count = Arc::new(AtomicU64::new(0));
    let options = Options::new().token_provider(move || {
        let number = count.fetch_add(1, Ordering::Relaxed) + 1;
        async move { Ok::<_, Error>(format!("t{number}")) }
    });
    let (client, _room, updates) = g.joined(options, &first()).await;
    let seen = watch(updates).await;
    client.pause();
    g.wait(20_000).await;
    client.resume();
    assert_eq!(client.state(), ClientState::Reconnecting);
    settle().await;
    g.connection().accept(Acceptance::default()).await;
    assert_eq!(g.connection().credentials().1.as_deref(), Some("t2"));
    let rejoin = g.until_sent("sys/join", 2).await;
    g.deliver(&snapshot("e1", 7, 7, "")).await;
    g.reply(&rejoin, JOINED).await;
    g.deliver(&changed("e1", 8, 8, "")).await;
    assert_eq!(seen.all(), ["S0", "S7", "E8#8"]);
}

#[tokio::test(start_paused = true)]
async fn c35_a_request_whose_time_ran_out_during_a_pause_is_never_sent_again() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    client.pause();
    g.wait(60_000).await;
    assert!(!adding.is_over());
    client.resume();
    settle().await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });

    // The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again, the
    // command could run twice.
    g.connection().accept(Acceptance::default()).await;
    g.deliver(&first()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;
    g.wait(20_000).await;
    assert_eq!(g.sent("cmd/add").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn c35_the_longest_wait_an_app_can_ask_for_ends_before_the_server_forgets_the_command() {
    let g = Gateway::new();
    let options = Options::new().request_timeout(Duration::from_secs(300));
    let (client, room, _updates) = g.joined(options, &first()).await;
    let adding = requesting(&room, "add").await;
    client.pause();
    g.wait(660_000).await;
    client.resume();
    settle().await;
    g.connection().accept(Acceptance::default()).await;
    g.deliver(&first()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;
    g.wait(20_000).await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    assert_eq!(g.sent("cmd/add").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn resume_does_not_wait_for_the_back_off() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.connection().end(None).await;
    client.resume();
    settle().await;
    assert_eq!(g.connections(), 2);

    // Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
    client.resume();
    settle().await;
    assert_eq!(g.connections(), 2);
    let hanging = g.connection();
    g.wait(3000).await;
    client.resume();
    settle().await;
    assert!(hanging.is_closed());
    assert_eq!(g.connections(), 3);
    g.connection().accept(Acceptance::default()).await;
    assert_eq!(client.state(), ClientState::Connected);
}

#[tokio::test(start_paused = true)]
async fn resume_goes_on_with_the_back_off_when_it_cannot_connect() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    client.pause();
    client.resume();
    settle().await;
    g.connection().refuse(None).await;
    g.wait(500).await;
    assert_eq!(g.connections(), 3);
    assert_eq!(client.state(), ClientState::Reconnecting);
}

#[tokio::test(start_paused = true)]
async fn resume_checks_a_connection_that_is_there_and_keeps_it_when_the_server_answers() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    client.resume();
    settle().await;
    assert_eq!(g.connection().probes(), 1);
    assert_eq!(g.sent("sys/sync").len(), 1);
    g.reply(&g.sent("sys/sync")[0], IN_SYNC).await;
    g.wait(10_000).await;
    assert_eq!(g.connections(), 1);
    assert_eq!(client.state(), ClientState::Connected);
}

#[tokio::test(start_paused = true)]
async fn resume_replaces_a_connection_on_which_no_answer_comes_within_3_seconds() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    let states = watch_states(client.state_changes()).await;
    g.answer_no_probes();
    let dead = g.connection();
    client.resume();
    client.resume();
    g.wait(2900).await;
    assert_eq!(dead.probes(), 1);
    assert_eq!(g.connections(), 1);
    g.wait(100).await;
    assert!(dead.is_closed());
    assert_eq!(g.connections(), 2);
    g.connection().accept(Acceptance::default()).await;
    g.until_sent("sys/join", 2).await;
    assert_eq!(states.all(), ["Reconnecting", "Connected"]);
}

#[tokio::test(start_paused = true)]
async fn a_check_ends_with_its_connection_and_leaves_the_next_one_alone() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.answer_no_probes();
    client.resume();
    g.reconnected(Acceptance::default()).await;
    g.wait(10_000).await;
    assert_eq!(g.connections(), 2);
    assert_eq!(client.state(), ClientState::Connected);
}

#[tokio::test(start_paused = true)]
async fn resume_starts_the_back_off_again() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.connection().end(None).await;
    for wait in [500, 1000, 2000] {
        g.wait(wait).await;
        g.connection().refuse(None).await;
    }
    client.resume();
    settle().await;
    g.connection().refuse(None).await;
    let made = g.connections();
    g.wait(500).await;
    assert_eq!(g.connections(), made + 1);
}

#[tokio::test(start_paused = true)]
async fn pause_and_resume_do_nothing_on_a_closed_client() {
    let g = Gateway::new();
    let (client, _room, _updates) = g.joined(Options::new(), &first()).await;
    client.close().await;
    client.resume();
    client.pause();
    g.wait(60_000).await;
    assert_eq!(client.state(), ClientState::Disconnected);
    assert_eq!(g.connections(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_timer_that_comes_late_makes_the_client_check_the_connection() {
    let g = Gateway::new();
    let (_client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.answer_no_probes();
    let slept_on = g.connection();
    g.wait(1000).await;
    g.sleep(Duration::from_secs(600));
    assert_eq!(slept_on.probes(), 0);
    g.wait(2500).await;
    assert_eq!(slept_on.probes(), 1);
    g.wait(3000).await;
    assert_eq!(g.connections(), 2);
}

#[tokio::test(start_paused = true)]
async fn the_connection_is_checked_as_soon_as_the_app_does_something_after_a_long_sleep() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    g.wait(1000).await;
    g.sleep(Duration::from_secs(600));
    requesting(&room, "add").await;
    g.wait(10).await;
    assert_eq!(g.connection().probes(), 1);
    assert_eq!(g.sent("sys/sync").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_short_sleep_makes_no_check() {
    let g = Gateway::new();
    let (_client, _room, _updates) = g.joined(Options::new(), &first()).await;
    g.wait(1000).await;
    g.sleep(Duration::from_secs(3));
    g.wait(20_000).await;
    assert_eq!(g.connection().probes(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_first_connection_that_the_computer_sleeps_through_is_given_up() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.sleep(Duration::from_secs(600));
    g.wait(10_000).await;
    assert_fails!(connecting.failed(), Error::Connect(_));
}

#[tokio::test(start_paused = true)]
async fn a_quiet_client_wakes_once_per_sync_interval_for_all_of_its_rooms() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let mut rooms = Vec::new();
    for i in 0..20 {
        let joining = g.joining(&client, &format!("q{i}"), JoinOptions::new()).await;
        g.deliver(&snapshot("e1", 0, 0, &format!(r#""room":"counter/q{i}""#))).await;
        let join = g.until_sent("sys/join", i + 1).await;
        g.reply(&join, JOINED).await;
        rooms.push(joining.succeeded());
        g.wait(3).await;
    }

    let mut wakes = std::collections::BTreeSet::new();
    let mut answered = 0;
    for _ in 0..600 {
        g.wait(100).await;
        for sync in &g.sent("sys/sync")[answered..] {
            answered += 1;
            wakes.insert(sync.at);
            assert_eq!(sync.body["seq"], 0, "it asks for no snapshot");
            g.reply(sync, IN_SYNC).await;
        }
    }
    assert!((60..=80).contains(&answered), "every room is checked every 15 s: {answered}");
    assert!(wakes.len() <= 8, "at nearly the same moments: {wakes:?}");
}

#[tokio::test(start_paused = true)]
async fn a_client_with_a_command_that_cannot_be_sent_does_not_wake_over_and_over() {
    let g = Gateway::new();
    let options = Options::new().reconnect_delay(Duration::from_secs(9)).sync_interval(Duration::from_secs(3600));
    let (_client, room, _updates) = g.joined(options, &first()).await;
    let adding = requesting(&room, "add").await;
    g.connection().end(None).await;
    g.wait(5000).await;
    let looks = g.looks();
    g.wait(3900).await;
    assert!(g.looks() - looks < 10, "not without a connection");

    // Nor with one, while its room is not joined again.
    g.wait(100).await;
    g.connection().accept(Acceptance::default()).await;
    g.wait(3500).await;
    let looks = g.looks();
    g.wait(2000).await;
    assert!(g.looks() - looks < 10, "not without its room");
    assert!(!adding.is_over());
    assert_eq!(value_in(&room.snapshot()), 0);
}

// The clock

#[test]
fn the_clock_goes_on_in_a_sleep_and_never_goes_back() {
    let start = Reading { monotonic: Duration::from_secs(5), wall: Duration::from_secs(1_000_000) };
    let reading = Arc::new(Mutex::new(start));
    let source = reading.clone();
    let mut clock = Clock::new(move || *source.lock().unwrap());
    let seconds = Duration::from_secs;
    for (what, monotonic, wall, want) in [
        ("a second", 1, 1, 1),
        ("a sleep of 10 minutes", 1, 601, 602),
        ("a moment", 0, 0, 602),
        ("setting the wall clock back", 1, -300, 603),
        ("a small correction of the wall clock", 1, 5, 604),
        ("a minute in which the wall clock was set back", 60, 0, 664),
    ] {
        let mut now = reading.lock().unwrap();
        now.monotonic += seconds(monotonic);
        now.wall = Duration::from_secs(now.wall.as_secs().checked_add_signed(wall).unwrap());
        drop(now);
        assert_eq!(clock.now(), seconds(want), "after {what}");
    }
}

#[tokio::test(start_paused = true)]
async fn the_clock_of_the_system_goes_on() {
    let mut clock = Clock::of_the_system();
    tokio::time::sleep(Duration::from_secs(3)).await;
    assert_eq!(clock.now(), Duration::from_secs(3));
}
