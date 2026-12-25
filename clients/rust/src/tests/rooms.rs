//! Joining rooms, following them and sending commands, against a gateway the test scripts. What needs a real server is in
//! `tests/live.rs`.

use std::time::Duration;

use serde_json::json;

use super::scripted::{
    Acceptance, Call, Gateway, IN_SYNC, JOINED, NO_ROOM, NOT_JOINED, RESYNCED, UNAVAILABLE, assert_fails, changed,
    leaving, ok, requesting, settle, sized, snapshot, start, syncing, value_in, watch, watch_states,
};
use crate::{
    ClientState, ClosedReason, Data, Error, HistoryOptions, JoinOptions, Options, PresenceStatus, Room, Update,
};

fn first() -> String {
    snapshot("e1", 0, 0, "")
}

// A room whose server restarted

#[tokio::test(start_paused = true)]
async fn a_late_snapshot_of_an_epoch_the_room_has_left_is_not_shown() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    g.deliver_all([
        changed("e1", 1, 1, ""),
        // The room restarted on the server, and the client follows the new epoch.
        snapshot("e2", 0, 10, ""),
        changed("e2", 1, 11, ""),
        // What was still on its way from the old epoch: its snapshot, and an event the app already has.
        snapshot("e1", 0, 0, ""),
        changed("e1", 1, 1, ""),
        changed("e2", 2, 12, ""),
    ])
    .await;
    assert_eq!(seen.all(), ["S0", "E1#1", "S10", "E11#1", "E12#2"]);
    assert_eq!(value_in(&room.snapshot()), 10);
}

#[tokio::test(start_paused = true)]
async fn a_room_returns_from_a_late_snapshot_when_the_server_answers_its_sync() {
    let g = Gateway::new();
    // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
    let (_client, room, updates) = g.joined(Options::new(), &snapshot("e2", 4, 4, "")).await;
    let seen = watch(updates).await;
    g.deliver(&snapshot("e1", 7, 70, "")).await;

    // The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which snapshot that
    // was. The room follows e2 again.
    let sync = syncing(&room).await;
    g.deliver(&snapshot("e2", 5, 5, "")).await;
    g.reply(&g.sent("sys/sync")[0], &format!(r#"{RESYNCED},"ri":"i1","se":"e2","at":5"#)).await;
    sync.succeeded();
    g.deliver(&changed("e2", 6, 6, "")).await;
    assert_eq!(seen.all(), ["S4", "S70", "S5", "E6#6"]);
}

#[tokio::test(start_paused = true)]
async fn c32_a_room_stays_on_its_epoch_when_the_snapshot_of_a_sync_is_lost_and_a_late_one_comes() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    g.deliver_all([changed("e1", 1, 1, ""), snapshot("e2", 0, 10, ""), changed("e2", 1, 11, "")]).await;

    // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the reply is
    // a snapshot of e1 that was still on its way.
    let sync = syncing(&room).await;
    g.deliver(&first()).await;
    g.reply(&g.sent("sys/sync")[0], &format!(r#"{RESYNCED},"ri":"i1","se":"e2","at":3"#)).await;
    sync.succeeded();

    // The room is still on e2: nothing of e1 is shown a second time.
    g.deliver(&changed("e1", 1, 1, "")).await;
    assert_eq!(seen.all(), ["S0", "E1#1", "S10", "E11#1"]);
}

#[tokio::test(start_paused = true)]
async fn c39_a_sync_of_an_earlier_connection_is_not_sent_on_the_next_one_and_does_not_end_the_sync_made_there() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let early = syncing(&room).await;
    assert_eq!(g.sent("sys/sync").len(), 1);
    g.connection().end(None).await;
    early.succeeded();
    g.wait(500).await;
    g.connection().accept(Acceptance::default()).await;
    g.deliver(&snapshot("e2", 0, 0, "")).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;

    let late = syncing(&room).await;
    let sync = g.until_sent("sys/sync", 2).await;
    // Past the first one's time, and not past the second one's.
    g.wait(4500).await;
    assert!(!late.is_over());
    assert!(g.sent("sys/sync")[1..].iter().all(|sent| sent.cmd() == sync.cmd()));
    g.reply(&sync, IN_SYNC).await;
    late.succeeded();
}

#[tokio::test(start_paused = true)]
async fn calls_of_sync_at_the_same_time_share_one_request() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let (one, other) = (syncing(&room).await, syncing(&room).await);
    assert_eq!(g.sent("sys/sync").len(), 1);
    assert!(!one.is_over() && !other.is_over());
    g.reply(&g.sent("sys/sync")[0], IN_SYNC).await;
    one.succeeded();
    other.succeeded();
}

#[tokio::test(start_paused = true)]
async fn a_sync_that_one_caller_gives_up_goes_on_for_the_others() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let (given_up, waiting) = (syncing(&room).await, syncing(&room).await);
    given_up.give_up().await;
    assert_eq!(client.handle.with(|core| core.waiting_calls()), 1);
    g.reply(&g.sent("sys/sync")[0], IN_SYNC).await;
    waiting.succeeded();
    assert_eq!(g.sent("sys/sync").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_room_asks_for_a_snapshot_once_a_missing_event_has_had_its_time() {
    let g = Gateway::new();
    let (_client, _room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    g.deliver(&changed("e1", 2, 2, "")).await;
    g.wait(200).await;
    assert!(g.sent("sys/sync").is_empty());
    g.wait(200).await;
    assert_eq!(g.sent("sys/sync").len(), 1);
    g.sent("sys/sync")[0].assert_body(r#"{"ri":"i1","se":"e1","seq":0}"#);

    // The event comes after all.
    g.deliver(&changed("e1", 1, 1, "")).await;
    assert_eq!(seen.all(), ["S0", "E1#1", "E2#2"]);
}

// The end of a room

fn closed(reason: &str, message: &str) -> String {
    let data = json!({ "reason": reason, "message": message });
    json!({ "t": "$closed", "room": "counter/r1", "ri": "i1", "d": data }).to_string()
}

fn error(code: &str) -> String {
    format!(r#""status":"error","code":"{code}""#)
}

#[tokio::test(start_paused = true)]
async fn a_room_keeps_its_reason_when_the_reply_to_a_request_comes_behind_the_notice() {
    for (reason, want, code) in
        [("kicked", ClosedReason::Kicked, "not-member"), ("closed", ClosedReason::Closed, "room-not-found")]
    {
        let g = Gateway::new();
        let (_client, room, updates) = g.joined(Options::new(), &first()).await;
        let seen = watch(updates).await;
        let adding = requesting(&room, "add").await;

        // The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
        g.deliver(&closed(reason, "bye")).await;
        g.reply(&g.sent("cmd/add")[0], &error(code)).await;
        assert!(matches!(adding.failed(), Error::Room { code: got, reason: None } if got == code));
        assert_eq!(seen.all(), ["S0".to_owned(), format!("{reason}: bye"), "end".to_owned()]);
        assert!(matches!(room.send("add", &()), Err(Error::RoomClosed { reason }) if reason == want));
    }
}

#[tokio::test(start_paused = true)]
async fn the_app_is_told_why_its_room_is_closed() {
    for (reason, want) in [
        ("closed", ClosedReason::Closed),
        ("kicked", ClosedReason::Kicked),
        ("removed", ClosedReason::Removed),
        ("lost", ClosedReason::Lost),
        ("something new", ClosedReason::Closed),
    ] {
        let g = Gateway::new();
        let (_client, room, updates) = g.joined(Options::new(), &first()).await;
        let seen = watch(updates).await;
        g.deliver(&closed(reason, "why")).await;
        assert_eq!(seen.all(), ["S0".to_owned(), format!("{want}: why"), "end".to_owned()]);
        assert_eq!(room.closed_reason(), Some(want));
        assert_eq!(watch(room.updates()).await.all(), ["end"]);
    }
}

#[tokio::test(start_paused = true)]
async fn a_reply_that_says_the_player_or_the_room_is_gone_ends_the_room() {
    for (code, want) in [
        ("not-member", ClosedReason::Removed),
        ("room-not-found", ClosedReason::Lost),
        ("stale-room", ClosedReason::Lost),
    ] {
        let g = Gateway::new();
        let (_client, room, updates) = g.joined(Options::new(), &first()).await;
        let seen = watch(updates).await;
        let adding = requesting(&room, "add").await;
        g.reply(&g.sent("cmd/add")[0], &error(code)).await;
        assert_fails!(adding.failed(), Error::Room { .. });
        assert_eq!(seen.all(), ["S0".to_owned(), want.to_string(), "end".to_owned()]);
        assert_eq!(room.closed_reason(), Some(want));
    }
}

#[tokio::test(start_paused = true)]
async fn the_answer_to_a_sync_can_end_the_room() {
    for (code, want) in [("not-member", ClosedReason::Removed), ("room-not-found", ClosedReason::Lost)] {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let sync = syncing(&room).await;
        g.reply(&g.sent("sys/sync")[0], &error(code)).await;
        assert_eq!(room.closed_reason(), Some(want));
        sync.succeeded();
    }
}

#[tokio::test(start_paused = true)]
async fn a_sync_the_gateway_knows_no_member_for_makes_the_room_join_again() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    syncing(&room).await;
    g.reply(&g.sent("sys/sync")[0], NOT_JOINED).await;
    assert_fails!(room.send("add", &()), Err(Error::NotConnected));
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;
    room.send("add", &()).unwrap();
}

#[tokio::test(start_paused = true)]
async fn a_sync_is_over_at_once_while_the_room_is_not_joined() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    // The join that is on its way brings a snapshot of its own.
    g.reconnected(Acceptance::default()).await;
    syncing(&room).await.succeeded();
    assert_eq!(g.sent("sys/sync").len(), 0);
}

#[tokio::test(start_paused = true)]
async fn what_an_earlier_connection_still_brings_is_not_read() {
    let g = Gateway::new();
    let (_client, _room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let earlier = g.connection();
    g.reconnected(Acceptance::default()).await;
    earlier.receive(changed("e1", 1, 5, "").as_bytes());
    earlier.end(None).await;
    g.wait(2000).await;
    assert_eq!(seen.all(), ["S0"]);
    assert_eq!(g.connections(), 2);
}

#[tokio::test(start_paused = true)]
async fn what_the_app_asks_of_a_room_that_is_closed_fails() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    leaving(&room).await;
    let count = g.published().len();
    assert_fails!(requesting(&room, "add").await.failed(), Error::RoomClosed { .. });
    assert_fails!(syncing(&room).await.failed(), Error::RoomClosed { .. });
    for options in [HistoryOptions::new(), HistoryOptions::new().before(5)] {
        assert_fails!(room.history(options).await, Err(Error::RoomClosed { reason: ClosedReason::Left }));
    }
    leaving(&room).await.succeeded();
    assert_eq!(g.published().len(), count);
}

#[tokio::test(start_paused = true)]
async fn leaving_tells_the_server_and_ends_the_updates_without_a_word() {
    let g = Gateway::new();
    let (client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let leave = leaving(&room).await;
    assert_eq!(room.closed_reason(), Some(ClosedReason::Left));
    let _other = g.joining(&client, "r2", JoinOptions::new()).await;
    assert!(!leave.is_over());
    g.deliver(&changed("e1", 1, 1, "")).await;
    g.reply(&g.sent("sys/leave")[0], r#""status":"ok","code":"left""#).await;
    leave.succeeded();
    assert_eq!(seen.all(), ["S0", "end"]);

    // A second time does nothing, and joining again gives a new room.
    leaving(&room).await.succeeded();
    assert_eq!(g.sent("sys/leave").len(), 1);
    let (again, _updates) = g.join(&client, &first()).await;
    assert_eq!(again.closed_reason(), None);
    assert_eq!(room.closed_reason(), Some(ClosedReason::Left));
}

#[tokio::test(start_paused = true)]
async fn a_room_is_left_when_the_app_has_dropped_everything_of_it() {
    let g = Gateway::new();
    let (client, room, updates) = g.joined(Options::new(), &first()).await;
    let (other, more) = (room.clone(), room.updates());
    let (same, same_updates) = g.joining(&client, "r1", JoinOptions::new()).await.succeeded();
    drop((room, updates, other, more, same));
    settle().await;
    assert!(g.sent("sys/leave").is_empty(), "the updates of the last join are left");
    drop(same_updates);
    settle().await;
    assert_eq!(g.sent("sys/leave").len(), 1);
    assert_eq!(client.handle.with(|core| core.rooms.len()), 1, "only the user channel is kept");
    let (again, _updates) = g.join(&client, &first()).await;
    assert_eq!(again.closed_reason(), None);
}

// A join that fails

fn short() -> Options {
    Options::new().request_timeout(Duration::from_secs(1))
}

#[tokio::test(start_paused = true)]
async fn c31_a_room_is_left_again_when_the_server_accepted_the_join_and_only_the_reply_was_lost() {
    let g = Gateway::new();
    let client = g.connected(short(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    // The snapshot shows that the server has this connection in the room. The reply never comes.
    g.deliver(&first()).await;
    g.wait(1100).await;
    let id = g.sent("sys/join")[0].cmd().to_owned();
    assert!(matches!(joining.failed(), Error::OutcomeUnknown { command_id } if command_id == id));
    assert_eq!(g.sent("sys/leave").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn c31_a_room_is_left_again_when_no_snapshot_follows_the_reply() {
    let g = Gateway::new();
    let client = g.connected(short(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    g.reply(&g.sent("sys/join")[0], JOINED).await;
    g.wait(1100).await;
    let id = g.sent("sys/join")[0].cmd().to_owned();
    assert!(matches!(joining.failed(), Error::OutcomeUnknown { command_id } if command_id == id));
    assert_eq!(g.sent("sys/leave").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn c36_the_cleanup_after_a_join_is_sent_again_and_not_once_the_app_has_joined_anew() {
    let g = Gateway::new();
    let client = g.connected(short(), Acceptance::default()).await;
    let failed = g.joining(&client, "r1", JoinOptions::new()).await;
    g.wait(1100).await;
    assert_fails!(failed.failed(), Error::OutcomeUnknown { .. });

    // No reply comes, so it is sent again.
    let again = g.until_sent("sys/leave", 2).await;
    assert_eq!(again.cmd(), g.sent("sys/leave")[0].cmd());

    // The server did the cleanup, but its replies are lost. The app joins again, and this time it works.
    let (_room, updates) = g.join(&client, &first()).await;
    let seen = watch(updates).await;

    // Another copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
    g.wait(6000).await;
    g.deliver(&changed("e1", 1, 1, "")).await;
    assert_eq!(g.sent("sys/leave").len(), 2);
    assert_eq!(seen.all(), ["S0", "E1#1"]);
}

#[tokio::test(start_paused = true)]
async fn c36_a_leave_is_not_sent_again_once_the_app_has_joined_the_room_anew() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;

    // The server let the player go, but its reply is lost. The app joins again at once.
    let leave = leaving(&room).await;
    assert_eq!(g.sent("sys/leave").len(), 1);
    let (_again, updates) = g.join(&client, &first()).await;
    leave.succeeded();
    let seen = watch(updates).await;
    g.wait(6000).await;
    g.deliver(&changed("e1", 1, 1, "")).await;
    assert_eq!(g.sent("sys/leave").len(), 1);
    assert_eq!(seen.all(), ["S0", "E1#1"]);
}

#[tokio::test(start_paused = true)]
async fn there_is_nothing_to_leave_when_the_server_refused_the_join() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    let refusal = r#""status":"rejected","code":"room-full","reason":"No seat is left.""#;
    g.reply(&g.sent("sys/join")[0], refusal).await;
    g.wait(1000).await;
    let error = joining.failed();
    assert_eq!(error.to_string(), "the room refused: No seat is left. (room-full)");
    assert!(matches!(error, Error::Rejected { code, .. } if code == "room-full"));
    assert!(g.sent("sys/leave").is_empty());
}

#[tokio::test(start_paused = true)]
async fn a_join_is_refused_before_anything_is_sent_when_a_name_is_not_one_the_server_takes() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let long = "x".repeat(129);
    for (room_type, id) in
        [("", "r1"), ("counter", "a/b"), ("counter", "a\n"), ("counter", &long), ("$user", "me"), ("counter", "ü")]
    {
        let error = client.join(room_type, id, JoinOptions::new()).await.unwrap_err();
        assert!(error.to_string().contains("must be 1 to 128 characters"), "{room_type}/{id}: {error}");
    }
    assert!(g.published().is_empty());
}

// Joining from several places

#[tokio::test(start_paused = true)]
async fn calls_for_the_same_room_share_one_join_made_with_what_the_first_gave() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let options = |create, role: &str| JoinOptions::new().create(create).data(&json!({ "role": role }));
    let one = g.joining(&client, "r1", options(true, "white")).await;
    let other = g.joining(&client, "r1", options(false, "black")).await;
    assert_eq!(g.sent("sys/join").len(), 1);
    let join = &g.sent("sys/join")[0];
    join.assert_body(r#"{"create":true,"data":{"role":"white"}}"#);
    g.deliver_all([first(), changed("e1", 1, 1, "")]).await;
    g.reply(join, JOINED).await;

    // Both miss nothing. A room that is joined already gives a later call its snapshot too.
    let (_one, updates) = one.succeeded();
    assert_eq!(watch(updates).await.all(), ["S0", "E1#1"]);
    let (_other, updates) = other.succeeded();
    assert_eq!(watch(updates).await.all(), ["S0", "E1#1"]);
    let (_third, updates) = g.joining(&client, "r1", options(false, "red")).await.succeeded();
    assert_eq!(watch(updates).await.all(), ["S0"]);
    assert_eq!(g.sent("sys/join").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_join_that_loses_its_connection_goes_out_again_on_the_next_one() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    g.reconnected(Acceptance::default()).await;
    let joins = g.sent("sys/join");
    assert_eq!(joins.len(), 2);
    assert_eq!(joins[1].body, joins[0].body);
    g.reply(&joins[1], JOINED).await;
    g.deliver(&first()).await;
    let (_room, updates) = joining.succeeded();
    assert_eq!(watch(updates).await.all(), ["S0"]);
}

#[tokio::test(start_paused = true)]
async fn a_join_goes_on_while_somebody_waits_for_it_and_is_given_up_when_nobody_does() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let one = g.joining(&client, "r1", JoinOptions::new()).await;
    let other = g.joining(&client, "r1", JoinOptions::new()).await;
    one.give_up().await;
    assert!(g.sent("sys/leave").is_empty());
    assert!(!other.is_over());
    other.give_up().await;

    // The server may have accepted it: its events must not go on coming here.
    assert_eq!(g.sent("sys/leave").len(), 1);
    assert_eq!(client.handle.with(|core| (core.rooms.len(), core.by_key.len())), (1, 0));
    let _joined = g.join(&client, &first()).await;
}

#[tokio::test(start_paused = true)]
async fn a_join_whose_snapshot_is_lost_asks_for_another_one() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    g.reply(&g.sent("sys/join")[0], JOINED).await;
    let joined_at = g.now();
    let sync = g.until_sent("sys/sync", 1).await;
    let wait = (sync.at - joined_at).as_millis();
    assert!((250..=350).contains(&wait), "after the gap wait: {wait}");
    sync.assert_body(r#"{"seq":-1}"#);
    assert!(!joining.is_over());
    g.deliver(&snapshot("e1", 3, 7, "")).await;
    let (room, _updates) = joining.succeeded();
    assert_eq!(value_in(&room.snapshot()), 7);
}

#[tokio::test(start_paused = true)]
async fn a_join_fails_when_the_room_closes_before_its_first_snapshot() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let joining = g.joining(&client, "r1", JoinOptions::new()).await;
    g.reply(&g.sent("sys/join")[0], JOINED).await;
    g.deliver(&closed("kicked", "")).await;
    assert_fails!(joining.failed(), Error::RoomClosed { reason: ClosedReason::Kicked });
}

// A command answered with "not-joined"

#[tokio::test(start_paused = true)]
async fn a_command_goes_out_again_once_the_room_it_needs_is_back() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    let sent = g.sent("cmd/add").remove(0);
    g.reply(&sent, NOT_JOINED).await;
    // The join the command needs fails for a passing reason, again and again, for longer than the retry interval (3 s).
    for attempt in 2..6 {
        let rejoin = g.until_sent("sys/join", attempt).await;
        g.reply(&rejoin, UNAVAILABLE).await;
    }
    let last = g.until_sent("sys/join", 6).await;
    assert!(last.at - sent.at > Duration::from_secs(3));

    // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
    assert_eq!(g.sent("cmd/add").len(), 1);
    assert!(!adding.is_over());
    let joins = g.sent("sys/join");
    for (i, wait) in [500, 1000, 2000, 4000].into_iter().enumerate() {
        let waited = (joins[i + 2].at - joins[i + 1].at).as_millis();
        assert!((wait..=wait + 100).contains(&waited), "{waited}, not {wait}");
    }

    // Back in the room: the command goes out again at once, under its own id.
    g.deliver(&first()).await;
    g.reply(&last, JOINED).await;
    let commands = g.sent("cmd/add");
    assert_eq!(commands.len(), 2);
    assert_eq!(commands[1].cmd(), sent.cmd());
    g.reply(&commands[1], &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
    assert_eq!(g.sent("sys/join").len(), 6);
}

#[tokio::test(start_paused = true)]
async fn a_command_starts_no_join_before_the_one_that_waits_for_its_next_try() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let mut calls = vec![requesting(&room, "add").await, requesting(&room, "add").await];
    g.reply(&g.sent("cmd/add")[0], NOT_JOINED).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, UNAVAILABLE).await;

    // Another refusal, and a command made while the room waits to join again, wait for that join.
    g.reply(&g.sent("cmd/add")[1], NOT_JOINED).await;
    calls.push(requesting(&room, "subtract").await);
    assert_eq!(g.sent("sys/join").len(), 2);

    // All go out once the room is back, each once and in order.
    let rejoin = g.until_sent("sys/join", 3).await;
    g.deliver(&first()).await;
    let before = g.published().len();
    g.reply(&rejoin, JOINED).await;
    let commands = g.published().split_off(before);
    let ids: Vec<_> = g.sent("cmd/add")[..2].iter().map(|sent| sent.cmd().to_owned()).collect();
    assert_eq!(commands[..2].iter().map(|sent| sent.cmd().to_owned()).collect::<Vec<_>>(), ids);
    assert!(commands.len() == 3 && commands[2].topic.ends_with("subtract"));
    for (i, (command, call)) in commands.iter().zip(calls).enumerate() {
        g.reply(command, &ok(&i.to_string())).await;
        assert_eq!(call.succeeded().as_str(), i.to_string());
    }
}

// Joining again

#[tokio::test(start_paused = true)]
async fn a_rejoin_that_the_room_refuses_ends_it_and_is_not_tried_again() {
    for (answer, want) in [
        (r#""status":"rejected","code":"bad-payload","reason":"unreadable""#, "removed: unreadable"),
        (r#""status":"error","code":"not-member""#, "removed"),
        (NO_ROOM, "lost"),
    ] {
        let g = Gateway::new();
        let (_client, _room, updates) = g.joined(Options::new(), &first()).await;
        let seen = watch(updates).await;
        g.reconnected(Acceptance::default()).await;
        let rejoin = g.until_sent("sys/join", 2).await;
        g.reply(&rejoin, answer).await;
        assert_eq!(seen.all(), ["S0", want, "end"]);
        g.wait(60_000).await;
        assert_eq!(g.sent("sys/join").len(), 2);
    }
}

#[tokio::test(start_paused = true)]
async fn a_rejoin_is_tried_less_and_less_often_while_the_room_cannot_be_reached() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    g.reconnected(Acceptance::default()).await;
    for attempt in 2..10 {
        let rejoin = g.until_sent("sys/join", attempt).await;
        g.reply(&rejoin, UNAVAILABLE).await;
    }
    assert_eq!(room.closed_reason(), None);
    let joins = g.sent("sys/join");
    let waits: Vec<_> = joins[1..].windows(2).map(|two| (two[1].at - two[0].at).as_millis() / 100 * 100).collect();
    assert_eq!(waits, [500, 1000, 2000, 4000, 8000, 15000, 15000]);

    // It starts with the shortest wait again once one has worked.
    let rejoin = g.until_sent("sys/join", 10).await;
    g.reply(&rejoin, JOINED).await;
    g.reconnected(Acceptance::default()).await;
    let failed = g.until_sent("sys/join", 11).await;
    g.reply(&failed, UNAVAILABLE).await;
    let wait = (g.until_sent("sys/join", 12).await.at - failed.at).as_millis();
    assert!((500..=600).contains(&wait), "{wait}");
}

#[tokio::test(start_paused = true)]
async fn a_rejoin_without_an_answer_is_made_anew() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    g.reconnected(Acceptance::default()).await;
    let unanswered = g.until_sent("sys/join", 2).await;
    g.wait(16_000).await;
    let last = g.sent("sys/join").pop().unwrap();
    assert_ne!(last.cmd(), unanswered.cmd());
    g.reply(&last, JOINED).await;
    room.send("add", &()).unwrap();
}

#[tokio::test(start_paused = true)]
async fn a_rejoin_sends_the_data_of_the_join() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let options = JoinOptions::new().create(true).settings(&7).data(&json!({ "role": "white" }));
    let joining = g.joining(&client, "r1", options).await;
    g.deliver(&first()).await;
    g.reply(&g.sent("sys/join")[0], JOINED).await;
    let _joined = joining.succeeded();
    g.reconnected(Acceptance::default()).await;
    g.until_sent("sys/join", 2).await.assert_body(r#"{"create":false,"data":{"role":"white"}}"#);
}

// A command sent without waiting for its reply

#[tokio::test(start_paused = true)]
async fn c37_a_send_fails_in_the_moment_the_client_is_connected_again_and_works_once_the_room_is() {
    let g = Gateway::new();
    let (client, room, mut updates) = g.joined(Options::new(), &first()).await;
    let states = watch_states(client.state_changes()).await;
    g.reconnected(Acceptance::default()).await;
    assert_eq!(states.all(), ["Reconnecting", "Connected"]);
    assert_fails!(room.send("add", &()), Err(Error::NotConnected));

    // The snapshot of the join comes before its reply: an app that is given it can send.
    let rejoin = g.until_sent("sys/join", 2).await;
    g.deliver(&snapshot("e1", 1, 1, "")).await;
    for value in [0, 1] {
        assert!(matches!(updates.next().await, Some(Update::Snapshot(it)) if value_in(&it) == value));
    }
    room.send("add", &()).unwrap();
    assert_eq!(g.sent("cmd/add").len(), 1);
    g.sent("cmd/add")[0].assert_body(r#"{"ri":"i1","noreply":true}"#);
    g.reply(&rejoin, JOINED).await;
    room.send("add", &json!({ "amount": 2 })).unwrap();
    g.sent("cmd/add")[1].assert_body(r#"{"ri":"i1","noreply":true,"d":{"amount":2}}"#);
    assert_ne!(g.sent("cmd/add")[0].cmd(), g.sent("cmd/add")[1].cmd());
    assert_eq!(g.sent("cmd/add")[1].patience, None);
}

#[tokio::test(start_paused = true)]
async fn c37_a_send_fails_while_the_room_could_not_be_joined_again_yet() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    g.reconnected(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, UNAVAILABLE).await;
    g.wait(100).await;
    assert_eq!(client.state(), ClientState::Connected);
    assert_fails!(room.send("add", &()), Err(Error::NotConnected));
    let rejoin = g.until_sent("sys/join", 3).await;
    g.reply(&rejoin, JOINED).await;
    room.send("add", &()).unwrap();
    assert_eq!(g.sent("cmd/add").len(), 1);
}

// A command that waits for its reply across a reconnect

#[tokio::test(start_paused = true)]
async fn c29_a_command_goes_out_again_once_its_room_is_joined_again() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = start(async move { room.request("add", &json!({ "amount": 5 })).await }).await;
    g.reconnected(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    assert_eq!(g.sent("cmd/add").len(), 1);
    g.deliver(&first()).await;
    g.reply(&rejoin, JOINED).await;
    let commands = g.sent("cmd/add");
    assert_eq!(commands.len(), 2);
    assert_eq!(commands[1].body, commands[0].body);
    g.reply(&commands[1], &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn c30_a_command_waits_for_a_room_that_could_not_be_joined_again_yet() {
    let g = Gateway::new();
    let options = Options::new().request_timeout(Duration::from_secs(5));
    let (_client, room, _updates) = g.joined(options, &first()).await;
    let adding = requesting(&room, "add").await;

    // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
    g.reconnected(Acceptance::default()).await;
    for attempt in [2, 3] {
        let rejoin = g.until_sent("sys/join", attempt).await;
        g.reply(&rejoin, UNAVAILABLE).await;
    }

    // A command made now would only be answered with "not-joined": it waits too. The first has no time left.
    g.wait(500).await;
    let late = requesting(&room, "add").await;
    let rejoin = g.until_sent("sys/join", 5).await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    assert!(!late.is_over());
    assert_eq!(g.sent("cmd/add").len(), 1);

    // It goes out once, as soon as the room is back. The one whose time was up does not.
    g.deliver(&first()).await;
    g.reply(&rejoin, JOINED).await;
    let commands = g.sent("cmd/add");
    assert_eq!(commands.len(), 2);
    assert_ne!(commands[1].cmd(), commands[0].cmd());
    g.reply(&commands[1], &ok("5")).await;
    assert_eq!(late.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn a_command_fails_when_the_room_it_waits_for_turns_out_to_be_gone() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    g.reconnected(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, UNAVAILABLE).await;
    let adding = requesting(&room, "add").await;
    let rejoin = g.until_sent("sys/join", 3).await;
    g.reply(&rejoin, NO_ROOM).await;
    assert_fails!(adding.failed(), Error::RoomClosed { reason: ClosedReason::Lost });
    g.wait(20_000).await;
    assert!(g.sent("cmd/add").is_empty());
}

#[tokio::test(start_paused = true)]
async fn c30_a_command_does_not_wait_for_the_other_rooms_of_the_client() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let joining = g.joining(&client, "r2", JoinOptions::new()).await;
    g.deliver(&snapshot("e1", 0, 0, r#""room":"counter/r2""#)).await;
    g.reply(&g.sent("sys/join")[1], JOINED).await;
    let (other, _other_updates) = joining.succeeded();
    assert_eq!((other.room_type(), other.id()), ("counter", "r2"));
    assert_eq!(format!("{other:?}"), r#"Room("counter/r2")"#);
    let adding = requesting(&room, "add").await;
    g.reconnected(Acceptance::default()).await;
    g.until_sent("sys/join", 4).await;

    // The other room does not answer. This one is back, and its command goes out, once.
    let rejoin = |id: &str| {
        let topic = format!("rooms/counter/{id}/sys/join");
        g.sent("sys/join").into_iter().rfind(|join| join.topic == topic).unwrap()
    };
    g.deliver(&first()).await;
    g.reply(&rejoin("r1"), JOINED).await;
    assert_eq!(g.sent("cmd/add").len(), 2);
    g.reply(&rejoin("r2"), JOINED).await;
    assert_eq!(g.sent("cmd/add").len(), 2);
    g.reply(&g.sent("cmd/add")[1], &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn a_command_of_a_room_that_has_closed_goes_out_again_so_that_its_reply_can_still_arrive() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    g.deliver(&closed("closed", "")).await;
    assert!(!adding.is_over());
    g.reconnected(Acceptance::default()).await;
    let commands = g.sent("cmd/add");
    assert_eq!(commands.len(), 2);
    g.reply(&commands[1], &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
    assert_eq!(g.sent("sys/join").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_command_goes_out_again_when_the_server_could_not_reach_the_room() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    let sent = g.sent("cmd/add").remove(0);
    g.reply(&sent, UNAVAILABLE).await;
    let again = g.until_sent("cmd/add", 2).await;
    assert_eq!(again.cmd(), sent.cmd());
    let wait = (again.at - sent.at).as_millis();
    assert!((3000..=3100).contains(&wait), "after the retry interval: {wait}");
    g.reply(&again, &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn c35_a_command_is_not_sent_again_when_its_time_ran_out_while_the_computer_slept() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    g.wait(1000).await;
    g.connection().end(None).await;
    // The timers stand still meanwhile. The one for the reconnect is the first to go on.
    g.sleep(Duration::from_secs(660));
    g.wait(500).await;
    g.connection().accept(Acceptance::default()).await;
    g.deliver(&first()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    g.wait(20_000).await;
    assert_eq!(g.sent("cmd/add").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn each_command_without_a_reply_is_sent_again_every_3_seconds_until_its_time_is_up() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let started = g.now().as_millis();
    let one = requesting(&room, "one").await;
    g.wait(1000).await;
    let two = requesting(&room, "two").await;
    g.wait(20_000).await;
    for (path, begins) in [("cmd/one", 0), ("cmd/two", 1000)] {
        let sent = g.sent(path);
        assert!(sent.iter().all(|again| again.cmd() == sent[0].cmd()));
        let times: Vec<_> = sent.iter().map(|it| (it.at.as_millis() - started - begins + 500) / 1000).collect();
        assert_eq!(times, [0, 3, 6, 9, 12], "{path}");
        // One that waits for the network does so no longer than the caller.
        for again in &sent {
            assert_eq!(again.at + again.patience.unwrap(), sent[0].at + Duration::from_secs(15), "{path}");
        }
    }
    let id = g.sent("cmd/one")[0].cmd().to_owned();
    assert!(matches!(one.failed(), Error::OutcomeUnknown { command_id } if command_id == id));
    assert_fails!(two.failed(), Error::OutcomeUnknown { .. });
}

#[tokio::test(start_paused = true)]
async fn a_command_reports_an_unknown_outcome_at_its_deadline_without_a_connection_too() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    g.wait(500).await;
    g.connection().end(None).await;
    g.wait(14_000).await;
    assert!(!adding.is_over());
    g.wait(1000).await;
    assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
}

#[tokio::test(start_paused = true)]
async fn a_command_nobody_waits_for_is_not_sent_again() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let one = requesting(&room, "one").await;
    let two = requesting(&room, "two").await;
    one.give_up().await;
    assert_eq!(client.handle.with(|core| core.pending.len()), 1);
    g.wait(20_000).await;
    assert_eq!(g.sent("cmd/one").len(), 1);
    assert_eq!(g.sent("cmd/two").len(), 5);
    assert_fails!(two.failed(), Error::OutcomeUnknown { .. });
}

// What the app sends

#[tokio::test(start_paused = true)]
async fn a_command_the_server_would_not_take_or_json_has_no_form_for_is_not_sent() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &first()).await;
    let count = g.published().len();
    for name in ["", "a/b", "ü", &"a".repeat(129)] {
        assert_fails!(room.request(name, &()).await, Err(Error::InvalidArgument { .. }));
        assert_fails!(room.send(name, &()), Err(Error::InvalidArgument { .. }));
    }
    // JSON has only text for the keys of an object.
    let unwritable = std::collections::HashMap::from([(vec![1], 2)]);
    let error = room.request("add", &unwritable).await.unwrap_err();
    assert!(error.to_string().starts_with("the data of add cannot be written as JSON"), "{error}");
    assert_fails!(room.send("add", &unwritable), Err(Error::InvalidArgument { .. }));
    for options in [JoinOptions::new().settings(&unwritable), JoinOptions::new().data(&unwritable)] {
        assert_fails!(client.join("counter", "r2", options).await, Err(Error::InvalidArgument { .. }));
    }
    assert_eq!(g.published().len(), count);
}

#[tokio::test(start_paused = true)]
async fn a_result_is_read_into_the_type_the_app_asks_for() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let mut results: Vec<Data> = Vec::new();
    for (i, answer) in [ok("null"), r#""status":"ok""#.to_owned(), ok("7")].iter().enumerate() {
        let adding: Call<Data> = requesting(&room, "add").await;
        g.reply(&g.sent("cmd/add")[i], answer).await;
        results.push(adding.succeeded());
    }
    for none in &results[..2] {
        assert!(none.is_null());
        none.decode::<()>().unwrap();
        assert_eq!(none.decode::<Option<i32>>().unwrap(), None);
    }
    assert!(!results[2].is_null());
    assert!(results[0] == results[1] && results[1] != results[2]);
    assert_eq!(results[2].decode::<i32>().unwrap(), 7);
    assert_eq!(format!("{:?}", results[2]), "7");
    let error = results[2].decode::<String>().unwrap_err();
    assert!(error.to_string().starts_with("the data does not fit the type: "), "{error}");
}

#[tokio::test(start_paused = true)]
async fn a_command_is_not_sent_when_1000_requests_are_waiting_already() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let mut waiting = Vec::new();
    for _ in 0..1000 {
        waiting.push(requesting(&room, "add").await);
    }
    assert_fails!(requesting(&room, "add").await.failed(), Error::NotSent { .. });
    g.reply(&g.sent("cmd/add")[0], &ok("1")).await;
    assert!(waiting[0].is_over());
    requesting(&room, "last").await;
    assert_eq!(g.sent("cmd/last").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_command_is_not_sent_when_1000_messages_wait_for_the_network_already() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let waiting = requesting(&room, "add").await;
    g.connection().end(None).await;
    g.wait(500).await;
    g.set_unsent(1999);
    g.connection().accept(Acceptance::default()).await;

    // The client's own messages have 1,000 places more: the room is joined again.
    g.deliver(&first()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.reply(&rejoin, JOINED).await;
    g.set_unsent(1000);
    assert_fails!(room.send("add", &()), Err(Error::NotSent { .. }));
    assert_fails!(requesting(&room, "add").await.failed(), Error::NotSent { .. });

    // One that may have arrived already keeps waiting, and goes out when there is room again.
    assert!(!waiting.is_over());
    g.set_unsent(0);
    let again = g.until_sent("cmd/add", 2).await;
    assert_eq!(again.cmd(), g.sent("cmd/add")[0].cmd());
}

// What arrives

#[tokio::test(start_paused = true)]
async fn a_message_that_cannot_be_read_is_dropped_and_the_next_one_is_not() {
    let g = Gateway::new();
    let (_client, _room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let event = changed("e1", 1, 1, "");
    for payload in [
        "",
        "{",
        "null",
        "[]",
        "1",
        &"[".repeat(100_000),
        r#"{"t":"changed"}"#,
        r#"{"t":"changed","room":"counter/r1"}"#,
        r#"{"t":1,"room":"counter/r1"}"#,
        r#"{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":3}"#,
        &event.replace(r#""seq":1"#, r#""seq":true"#),
        &event.replace(r#""seq":1"#, r#""seq":"1""#),
        &event.replace(r#""seq":1"#, r#""seq":-1"#),
        &event.replace("r1", "other"),
        &changed("e1", 1, 1, r#""t":"$presence","d":null"#),
    ] {
        g.connection().receive(payload.as_bytes());
    }
    g.connection().receive(b"\xff\xfe");

    // The presence event names no player: it is not shown, and the stream goes on behind it. Nor is an event that only a later
    // version of the protocol knows.
    g.deliver_all([changed("e1", 2, 2, r#""t":"$new""#), changed("e1", 3, 3, "")]).await;
    assert_eq!(seen.all(), ["S0", "E3#3"]);
}

#[tokio::test(start_paused = true)]
async fn c43_no_more_members_are_kept_than_a_snapshot_could_list() {
    let g = Gateway::new();
    let options = Options::new().max_incoming_message_bytes(4096);
    let (_client, room, updates) = g.joined(options, &snapshot("e1", 0, 0, "")).await;
    let told = watch(updates).await;
    let member = |number: u32, status: &str| {
        format!(r#"{{"player":"p{number:02}{}","status":"{status}","role":"abcdefgh"}}"#, "x".repeat(97))
    };
    let presence = |seq: u64, number: u32, status: &str| {
        changed("e1", seq, 0, &format!(r#""t":"$presence","d":{}"#, member(number, status)))
    };
    let names = || room.members().iter().map(|member| member.player[1..3].parse().unwrap()).collect::<Vec<u32>>();

    // Each takes 128 bytes at least, so 32 of them fill a message.
    for number in 0..40 {
        g.deliver(&presence(u64::from(number) + 1, number, "online")).await;
    }
    assert_eq!(told.all().len(), 41);
    assert_eq!(names(), (0..32).collect::<Vec<_>>());

    // One that is there changes, one leaves, and another one takes the place.
    g.deliver(&presence(41, 5, "reconnecting")).await;
    g.deliver(&presence(42, 0, "left")).await;
    g.deliver(&presence(43, 50, "online")).await;
    g.deliver(&presence(44, 51, "online")).await;
    assert_eq!(told.all().len(), 45);
    assert_eq!(names().len(), 32);
    assert_eq!(names()[30..], [5, 50]);

    // A snapshot counts anew.
    g.deliver(&snapshot("e1", 50, 0, &format!(r#""members":[{}]"#, member(1, "online")))).await;
    for number in 2..40 {
        g.deliver(&presence(u64::from(number) + 49, number, "online")).await;
    }
    assert_eq!(names(), (1..33).collect::<Vec<_>>());
}

#[tokio::test(start_paused = true)]
async fn events_that_wait_for_a_missing_one_are_limited_by_their_size_too() {
    let g = Gateway::new();
    let options = Options::new().max_incoming_message_bytes(4096);
    let (_client, _room, updates) = g.joined(options, &snapshot("e1", 0, 0, "")).await;
    let seen = watch(updates).await;

    // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
    for seq in 2..=18 {
        g.deliver(&sized(&changed("e1", seq, i64::try_from(seq).unwrap(), ""), 4000)).await;
    }
    g.deliver(&changed("e1", 1, 1, "")).await;
    let sync = g.until_sent("sys/sync", 1).await;
    assert_eq!(sync.body["seq"], 1);
    g.deliver(&snapshot("e1", 2, 2, "")).await;
    g.reply(&sync, RESYNCED).await;
    let mut want = vec!["S0".to_owned(), "E1#1".to_owned(), "S2".to_owned()];
    want.extend((3..=18).map(|seq| format!("E{seq}#{seq}")));
    assert_eq!(seen.all(), want);
}

#[tokio::test(start_paused = true)]
async fn members_follow_presence_and_the_app_is_told() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let presence = |seq, data: &str| changed("e1", seq, 0, &format!(r#""t":"$presence","d":{data}"#));
    for (seq, status) in [(1, "online"), (2, "reconnecting"), (3, "online"), (4, "left")] {
        g.deliver(&presence(seq, &format!(r#"{{"player":"bob","status":"{status}","role":"black"}}"#))).await;
        let members = room.members();
        if status == "left" {
            assert!(members.is_empty());
        } else {
            assert_eq!((members.len(), members[0].role.as_deref()), (1, Some("black")));
        }
    }
    assert_eq!(seen.all(), ["S0", "bob Online", "bob Reconnecting", "bob Online", "bob Left"]);
    let you = room.you();
    assert_eq!((you.player.as_str(), you.role, you.status), ("alice", None, PresenceStatus::Online));

    // The player's own part follows too.
    g.deliver(&presence(5, r#"{"player":"alice","role":"owner"}"#)).await;
    assert_eq!(room.you().role.as_deref(), Some("owner"));

    // A snapshot has them as they are.
    let members = r#""members":[{"player":"alice"},{},7,{"player":"eve","status":"reconnecting","role":"white"}]"#;
    g.deliver(&snapshot("e1", 6, 0, members)).await;
    let names: Vec<_> = room.members().iter().map(|member| (member.player.clone(), member.status)).collect();
    assert_eq!(names, [("alice".to_owned(), PresenceStatus::Online), ("eve".to_owned(), PresenceStatus::Reconnecting)]);
    assert_eq!(room.you().role, None);
}

/// It compiles only if the futures can be spawned and the handles be shared between threads.
#[test]
fn everything_can_be_used_from_any_thread() {
    fn shared<T: Send + Sync + 'static>() {}
    fn sent<T: Send>(_: T) {}
    shared::<crate::Client>();
    shared::<Room>();
    shared::<crate::Updates>();
    shared::<crate::UserChannel>();
    shared::<crate::StateChanges>();
    shared::<Error>();
    _ = |client: crate::Client, room: Room, user: crate::UserChannel| {
        sent(room.request("add", &1));
        sent(room.history(HistoryOptions::new()));
        sent(room.sync());
        sent(room.leave());
        sent(user.history(HistoryOptions::new()));
        sent(client.join("a", "b", JoinOptions::new()));
        sent(client.close());
        sent(crate::Client::connect("ws://a", Options::new()));
    };
}
