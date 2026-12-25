//! Kept events and pages of history, against a gateway the test scripts.

use serde_json::{Value, json};

use super::scripted::{
    Acceptance, Call, Gateway, IN_SYNC, JOINED, Published, RESYNCED, assert_fails, changed, missed, snapshot, start,
    syncing, value_in, watch,
};
use crate::{Error, HistoryOptions, HistoryPage, Options, Room};

#[tokio::test(start_paused = true)]
async fn a_room_names_its_place_after_a_reconnect_and_gets_the_missed_kept_events_before_the_snapshot() {
    let g = Gateway::new();
    let (_client, _room, updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":2"#)).await;
    let seen = watch(updates).await;
    g.deliver(&changed("e1", 1, 1, r#""h":3"#)).await;
    g.reconnected(Acceptance::default()).await;

    // The join after the reconnect says which room the client followed and how far it got in its history.
    let rejoin = g.until_sent("sys/join", 2).await;
    rejoin.assert_body(r#"{"create":false,"ri":"i1","h":3}"#);

    // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which the app
    // already has.
    let catch_up = format!(r#""h":6,"after":3,{}"#, missed(&[(3, 1), (5, 4), (6, 5)]));
    g.deliver(&snapshot("e2", 0, 5, &catch_up)).await;
    g.reply(&rejoin, JOINED).await;
    g.deliver(&changed("e2", 1, 6, r#""h":7"#)).await;
    assert_eq!(seen.all(), ["S0", "E1#1h3", "E4h5r", "E5h6r", "S5", "E6#1h7"]);
}

#[tokio::test(start_paused = true)]
async fn a_room_that_has_seen_no_kept_event_names_no_place() {
    let g = Gateway::new();
    let _joined = g.joined(Options::new(), &snapshot("e1", 0, 0, "")).await;
    g.reconnected(Acceptance::default()).await;
    g.until_sent("sys/join", 2).await.assert_body(r#"{"create":false}"#);
}

#[tokio::test(start_paused = true)]
async fn a_sync_names_the_place_and_the_app_is_told_of_a_gap_in_the_catch_up() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":2"#)).await;
    let seen = watch(updates).await;
    syncing(&room).await;
    let sync = &g.sent("sys/sync")[0];
    sync.assert_body(r#"{"ri":"i1","se":"e1","seq":0,"h":2}"#);
    let catch_up = format!(r#""h":400,"after":2,"gap":true,{}"#, missed(&[(399, 298), (400, 299)]));
    g.deliver(&snapshot("e1", 300, 300, &catch_up)).await;
    g.reply(sync, RESYNCED).await;
    assert_eq!(seen.all(), ["S0", "E298h399r", "E299h400r", "S300!"]);

    // A reader that comes later gets the snapshot the room has, and is told of its gap too.
    assert_eq!(watch(room.updates()).await.all(), ["S300!"]);
}

#[tokio::test(start_paused = true)]
async fn a_snapshot_that_could_hide_kept_events_is_held_back_until_the_room_has_been_asked() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":2"#)).await;
    let seen = watch(updates).await;

    // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the room was
    // never told where this client is. The client does not apply it; it asks, from where it stands.
    g.deliver(&changed("e1", 1, 1, r#""h":3"#)).await;
    g.deliver(&snapshot("e2", 0, 9, r#""h":5"#)).await;
    let sync = g.until_sent("sys/sync", 1).await;
    sync.assert_body(r#"{"ri":"i1","se":"e1","seq":1,"h":3}"#);
    assert_eq!(seen.all(), ["S0", "E1#1h3"]);
    assert_eq!(value_in(&room.snapshot()), 0);
    let catch_up = format!(r#""h":5,"after":3,{}"#, missed(&[(4, 7), (5, 9)]));
    g.deliver(&snapshot("e2", 0, 9, &catch_up)).await;
    g.reply(&sync, RESYNCED).await;
    assert_eq!(seen.all(), ["S0", "E1#1h3", "E7h4r", "E9h5r", "S9"]);
}

#[tokio::test(start_paused = true)]
async fn a_snapshot_that_was_held_back_is_shown_when_the_room_says_that_nothing_was_missed() {
    let g = Gateway::new();
    let (_client, _room, updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":1"#)).await;
    let seen = watch(updates).await;
    g.deliver(&snapshot("e1", 1, 5, r#""h":2"#)).await;
    let sync = g.until_sent("sys/sync", 1).await;
    g.deliver(&changed("e1", 1, 5, r#""h":2"#)).await; // it had overtaken the event
    g.reply(&sync, IN_SYNC).await;
    assert_eq!(seen.all(), ["S0", "E5#1h2", "S5"]);
}

#[tokio::test(start_paused = true)]
async fn a_room_asks_once_its_join_is_over_when_a_snapshot_is_held_back_in_the_middle_of_it() {
    let g = Gateway::new();
    let _joined = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":2"#)).await;
    g.reconnected(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    g.deliver(&snapshot("e2", 0, 9, r#""h":5"#)).await;
    g.wait(1000).await;
    assert!(g.sent("sys/sync").is_empty());
    g.reply(&rejoin, JOINED).await;
    assert_eq!(g.sent("sys/sync").len(), 1);
    assert_eq!(g.sent("sys/sync")[0].body["h"], 2);
}

// Pages of history

/// Answers a request for history with "changed" events at the given positions.
pub(super) async fn page(g: &Gateway, to: &Published, next: Option<u64>, positions: &[u64]) {
    let entries: Vec<_> =
        positions.iter().map(|h| json!({ "t": "changed", "h": h, "d": { "value": h * 10 } })).collect();
    let next = next.map_or(String::new(), |next| format!(r#","next":{next}"#));
    let events = Value::from(entries);
    g.reply(to, &format!(r#""status":"ok","code":"history","ri":"i1","events":{events}{next}"#)).await;
}

async fn paging(room: &Room, options: HistoryOptions) -> Call<HistoryPage> {
    let room = room.clone();
    start(async move { room.history(options).await }).await
}

fn next_page() -> HistoryOptions {
    HistoryOptions::new().limit(1)
}

#[track_caller]
pub(super) fn positions(paging: Call<HistoryPage>) -> Vec<u64> {
    paging.succeeded().events.iter().map(|event| event.history_position.unwrap()).collect()
}

#[tokio::test(start_paused = true)]
async fn pages_go_backwards_from_what_the_app_has_been_given() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":10"#)).await;
    g.deliver(&changed("e1", 1, 11, r#""h":11"#)).await;

    // Without a position the first page ends just before the join: the live event after it is not asked for again.
    let first = paging(&room, HistoryOptions::new().limit(2)).await;
    let request = &g.sent("sys/history")[0];
    request.assert_body(r#"{"ri":"i1","before":11,"limit":2}"#);
    page(&g, request, Some(8), &[8, 10]).await;
    let first = first.succeeded();
    assert!(first.more);
    let event = &first.events[0];
    assert_eq!((event.name.as_str(), event.data.as_str()), ("changed", r#"{"value":80}"#));
    assert_eq!((event.seq, event.history_position, event.replayed), (None, Some(8), false));

    // A position the app names does not move where the pages without one continue.
    let named = paging(&room, HistoryOptions::new().before(5)).await;
    let request = &g.sent("sys/history")[1];
    request.assert_body(r#"{"ri":"i1","before":5}"#);
    page(&g, request, None, &[]).await;
    let named = named.succeeded();
    assert!(named.events.is_empty() && !named.more);

    // The next page without a position ends where the first one began. It is the last: the reply names no next.
    let second = paging(&room, HistoryOptions::new()).await;
    let request = &g.sent("sys/history")[2];
    request.assert_body(r#"{"ri":"i1","before":8}"#);
    page(&g, request, None, &[3]).await;
    assert_eq!(positions(second), [3]);
    paging(&room, HistoryOptions::new()).await;
    g.sent("sys/history")[3].assert_body(r#"{"ri":"i1","before":3}"#);

    // Options are checked before anything is sent.
    for options in [HistoryOptions::new().limit(0), HistoryOptions::new().limit(101), HistoryOptions::new().before(0)] {
        assert_fails!(paging(&room, options).await.failed(), Error::InvalidArgument { .. });
    }
    assert_eq!(g.sent("sys/history").len(), 4);
}

#[tokio::test(start_paused = true)]
async fn pages_asked_for_at_the_same_time_follow_one_another() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":10"#)).await;
    let first = paging(&room, next_page()).await;
    let second = paging(&room, next_page()).await;
    let named = paging(&room, HistoryOptions::new().before(4)).await;
    let given_up = paging(&room, next_page()).await;
    let third = paging(&room, next_page()).await;
    given_up.give_up().await;

    // Only the first is sent, and the one that names its position, which does not wait in that line.
    g.wait(500).await;
    let sent = g.sent("sys/history");
    assert_eq!(sent.len(), 2);
    assert_eq!(sent[1].body["before"], 4);
    page(&g, &sent[0], Some(10), &[10]).await;
    assert_eq!(positions(first), [10]);
    let request = &g.sent("sys/history")[2];
    assert_eq!(request.body["before"], 10);
    page(&g, request, Some(9), &[9]).await;
    assert_eq!(positions(second), [9]);
    page(&g, &sent[1], Some(3), &[3]).await;
    assert_eq!(positions(named), [3]);
    let request = &g.sent("sys/history")[3];
    assert_eq!(request.body["before"], 9);
    page(&g, request, None, &[8]).await;
    assert_eq!(positions(third), [8]);
}

#[tokio::test(start_paused = true)]
async fn pages_go_on_from_where_they_stood_when_one_fails() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":10"#)).await;
    let (first, second) = (paging(&room, next_page()).await, paging(&room, next_page()).await);
    g.reply(&g.sent("sys/history")[0], r#""status":"rejected","code":"bad-payload""#).await;
    assert_fails!(first.failed(), Error::Rejected { .. });
    let request = &g.sent("sys/history")[1];
    assert_eq!(request.body["before"], 11);
    page(&g, request, Some(10), &[10]).await;
    assert_eq!(positions(second), [10]);
}

#[tokio::test(start_paused = true)]
async fn pages_do_not_move_back_when_one_arrives_after_a_gap_set_the_starting_point_anew() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":10"#)).await;
    let early = paging(&room, HistoryOptions::new()).await;

    // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
    syncing(&room).await;
    let catch_up = format!(r#""h":500,"after":10,"gap":true,{}"#, missed(&[(499, 1), (500, 2)]));
    g.deliver(&snapshot("e1", 300, 300, &catch_up)).await;
    g.reply(&g.sent("sys/sync")[0], RESYNCED).await;
    page(&g, &g.sent("sys/history")[0], Some(9), &[9, 10]).await;
    assert_eq!(positions(early), [9, 10]);
    let late = paging(&room, HistoryOptions::new()).await;
    let request = &g.sent("sys/history")[1];
    assert_eq!(request.body["before"], 499);
    page(&g, request, Some(497), &[497, 498]).await;
    assert_eq!(positions(late), [497, 498]);
}

#[tokio::test(start_paused = true)]
async fn a_page_nobody_waits_for_is_not_asked_for_again() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":9"#)).await;
    let (first, second) = (paging(&room, next_page()).await, paging(&room, next_page()).await);
    second.give_up().await;
    first.give_up().await;
    assert_eq!(g.sent("sys/history").len(), 1);
    g.wait(10_000).await;
    assert_eq!(g.sent("sys/history").len(), 1);

    // The one after them is asked for at once.
    paging(&room, next_page()).await;
    assert_eq!(g.sent("sys/history").len(), 2);
}

#[tokio::test(start_paused = true)]
async fn a_thousand_pages_that_fail_at_once_end_and_one_more_is_not_taken() {
    let g = Gateway::new();
    let (client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":10"#)).await;
    let mut pages = Vec::new();
    for _ in 0..=1000 {
        pages.push(paging(&room, next_page()).await);
    }
    assert_fails!(paging(&room, next_page()).await.failed(), Error::NotSent { .. });
    client.close().await;
    super::scripted::settle().await;
    let mut pages = pages.into_iter();
    // One page is asked for at a time: only the first had been sent.
    assert_fails!(pages.next().unwrap().failed(), Error::OutcomeUnknown { .. });
    for page in pages {
        assert_fails!(page.failed(), Error::NotConnected);
    }
}
