//! An app that cannot keep up with a room, against a gateway the test scripts.

use std::sync::{Arc, Mutex};

use tokio::time::sleep;

use super::scripted::{
    Acceptance, Gateway, JOINED, RESYNCED, Seen, changed, line, missed, ok, requesting, settle, sized, snapshot,
    syncing, value_in, watch,
};
use crate::{Client, Options, Room, Update, Updates};

/// An app that reads nothing until the test says so. It has taken the room's first snapshot.
async fn busy(g: &Gateway, limit: usize, first: &str) -> (Client, Room, Updates) {
    let (client, room, mut updates) = g.joined(Options::new().max_pending_updates(limit), first).await;
    assert_eq!(line(&updates.next().await.unwrap()), "S0");
    (client, room, updates)
}

fn first() -> String {
    snapshot("e1", 0, 0, "")
}

fn kept(se: &str, seq: u64, h: u64) -> String {
    changed(se, seq, i64::try_from(h).unwrap(), &format!(r#""h":{h}"#))
}

#[tokio::test(start_paused = true)]
async fn updates_that_wait_for_a_busy_app_are_limited_and_the_room_carries_on_from_a_snapshot() {
    let g = Gateway::new();
    let (_client, room, updates) = busy(&g, 10, &first()).await;

    // Fifty events arrive while the app is busy. The client keeps reading its connection all the while: a request sent after
    // the events is answered.
    for seq in 1..=50 {
        g.deliver(&changed("e1", seq, i64::try_from(seq).unwrap(), "")).await;
    }
    let probing = requesting(&room, "add").await;
    let request = g.until_sent("cmd/add", 1).await;
    g.reply(&request, &ok("50")).await;
    assert_eq!(probing.succeeded().as_str(), "50");

    // The room asks the server for nothing as long as the app has not caught up.
    g.wait(14_000).await;
    assert!(g.sent("sys/sync").is_empty());

    // The app works off what waited: ten events, not fifty. Then the room asks for the state as it is now.
    let seen = watch(updates).await;
    let syncs = g.sent("sys/sync");
    assert_eq!(syncs.len(), 1);
    assert_eq!(syncs[0].body["seq"], -1);
    g.deliver(&snapshot("e1", 50, 50, "")).await;
    g.reply(&syncs[0], RESYNCED).await;
    g.deliver(&changed("e1", 51, 51, "")).await;

    // What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed, and the events
    // after it.
    let mut want: Vec<_> = (1..=10).map(|seq| format!("E{seq}#{seq}")).collect();
    want.extend(["S50".to_owned(), "E51#51".to_owned()]);
    assert_eq!(seen.all(), want);
    assert_eq!(value_in(&room.snapshot()), 50);
}

#[tokio::test(start_paused = true)]
async fn updates_that_wait_for_a_busy_app_are_limited_by_the_size_of_their_messages_too() {
    let g = Gateway::new();
    let options = Options::new().max_incoming_message_bytes(4096);
    let (_client, _room, updates) = g.joined(options, &first()).await;

    // 16 times 4,096 bytes may wait: 16 of these events, and not 17.
    for seq in 1..=30 {
        g.deliver(&sized(&changed("e1", seq, i64::try_from(seq).unwrap(), ""), 4000)).await;
    }
    let seen = watch(updates).await;
    let mut want = vec!["S0".to_owned()];
    want.extend((1..=16).map(|seq| format!("E{seq}#{seq}")));
    assert_eq!(seen.all(), want);
    let syncs = g.sent("sys/sync");
    assert_eq!(syncs.len(), 1);
    assert_eq!(syncs[0].body["seq"], -1);
    g.deliver(&snapshot("e1", 30, 30, "")).await;
    g.reply(&syncs[0], RESYNCED).await;

    // What was read makes room again.
    want.push("S30".to_owned());
    for seq in 31..=60 {
        g.deliver(&sized(&changed("e1", seq, i64::try_from(seq).unwrap(), ""), 4000)).await;
        want.push(format!("E{seq}#{seq}"));
    }
    assert_eq!(seen.all(), want);
}

#[tokio::test(start_paused = true)]
async fn a_snapshot_counts_for_what_waits_too_and_the_events_it_replays_share_its_size() {
    let g = Gateway::new();
    let options = Options::new().max_incoming_message_bytes(4096);
    let (_client, _room, updates) = g.joined(options, &snapshot("e1", 0, 0, r#""h":0"#)).await;
    let mut want = vec!["S0".to_owned()];
    for at in 1..=20 {
        let catch_up = format!(r#""h":{at},"after":{},{}"#, at - 1, missed(&[(at, i64::try_from(at).unwrap())]));
        g.deliver(&sized(&snapshot("e1", at, i64::try_from(at).unwrap(), &catch_up), 4000)).await;
        if at <= 16 {
            want.extend([format!("E{at}h{at}r"), format!("S{at}")]);
        }
    }
    let seen = watch(updates).await;
    assert_eq!(seen.all(), want);
    assert_eq!(g.sent("sys/sync").last().unwrap().body["h"], 16);
}

#[tokio::test(start_paused = true)]
async fn the_app_has_caught_up_once_half_of_the_updates_and_half_of_their_bytes_are_read() {
    // By size: 16 times 4,096 bytes may wait, and 8 of these events have fewer than half. By count: 3 are half of 6.
    for (limit, size, waiting, left) in [(1000, 4000, 16, 8), (6, 200, 6, 3)] {
        let g = Gateway::new();
        let options = Options::new().max_incoming_message_bytes(4096).max_pending_updates(limit);
        let (_client, _room, mut updates) = g.joined(options, &first()).await;
        updates.next().await.unwrap();
        for seq in 1..=waiting + 1 {
            g.deliver(&sized(&changed("e1", seq, 0, ""), size)).await;
        }
        for _ in left + 1..waiting {
            updates.next().await.unwrap();
        }
        settle().await;
        assert!(g.sent("sys/sync").is_empty(), "{size}");
        updates.next().await.unwrap();
        settle().await;
        assert_eq!(g.sent("sys/sync").len(), 1, "{size}");
    }
}

#[tokio::test(start_paused = true)]
async fn kept_events_that_were_skipped_are_replayed_with_the_snapshot_the_room_carries_on_from() {
    let g = Gateway::new();
    let (_client, _room, updates) = busy(&g, 10, &snapshot("e1", 0, 0, r#""h":0"#)).await;
    for seq in 1..=50 {
        g.deliver(&kept("e1", seq, seq)).await;
    }

    // The room names the last kept event the app was given, not the last one that arrived.
    let seen = watch(updates).await;
    let sync = g.until_sent("sys/sync", 1).await;
    sync.assert_body(r#"{"ri":"i1","se":"e1","seq":-1,"h":10}"#);

    // The server answers with the newest of what was missed and tells of the rest.
    let catch_up = format!(r#""h":50,"after":10,"gap":true,{}"#, missed(&[(49, 49), (50, 50)]));
    g.deliver(&snapshot("e1", 50, 50, &catch_up)).await;
    g.reply(&sync, RESYNCED).await;
    g.deliver(&kept("e1", 51, 51)).await;
    assert_eq!(seen.since(9), ["E10#10h10", "E49h49r", "E50h50r", "S50!", "E51#51h51"]);
}

#[tokio::test(start_paused = true)]
async fn a_late_snapshot_does_not_make_the_room_forget_the_kept_events_the_app_was_not_given() {
    let g = Gateway::new();
    let (_client, _room, updates) = busy(&g, 2, &snapshot("e2", 0, 0, r#""h":4"#)).await;
    // Events 5 and 6 wait for the app. There is no room for event 7.
    g.deliver_all([kept("e2", 1, 5), kept("e2", 2, 6), kept("e2", 3, 7)]).await;
    let seen = watch(updates).await;

    // A snapshot of an epoch the client never saw was on its way for a long time. It ends before event 7 and says nothing of it.
    g.deliver(&snapshot("e1", 3, 4, r#""h":4"#)).await;
    assert_eq!(seen.all(), ["E5#1h5", "E6#2h6", "S4"]);

    // The room is asked with the place before event 7, whichever sync gets there, and its answer brings the event.
    let syncs = g.sent("sys/sync");
    assert!(syncs.iter().all(|sync| sync.body["h"] == 6));
    let catch_up = format!(r#""h":7,"after":6,{}"#, missed(&[(7, 7)]));
    g.deliver(&snapshot("e2", 3, 7, &catch_up)).await;
    g.reply(syncs.last().unwrap(), &format!(r#"{RESYNCED},"ri":"i1","se":"e2","at":3"#)).await;
    g.deliver(&kept("e2", 4, 8)).await;
    assert_eq!(seen.since(3), ["E7h7r", "S7", "E8#4h8"]);
}

#[tokio::test(start_paused = true)]
async fn a_room_that_is_skipping_asks_again_when_its_snapshot_does_not_come_and_names_its_place() {
    let g = Gateway::new();
    let (_client, _room, updates) = busy(&g, 10, &snapshot("e1", 0, 0, r#""h":0"#)).await;
    for seq in 1..=20 {
        g.deliver(&kept("e1", seq, seq)).await;
    }
    let seen = watch(updates).await;
    let first = g.until_sent("sys/sync", 1).await;
    g.reply(&first, RESYNCED).await; // and its snapshot is lost
    let second = g.until_sent("sys/sync", 2).await;
    let pause = (second.at - first.at).as_millis();
    assert!((2000..=2100).contains(&pause), "two seconds later: {pause}");
    assert_eq!((&first.body["h"], &second.body["h"]), (&10.into(), &10.into()));

    g.reconnected(Acceptance::default()).await;
    let rejoin = g.until_sent("sys/join", 2).await;
    assert_eq!(rejoin.body["h"], 10);
    let events: Vec<_> = (11..=20).map(|h| (h, i64::try_from(h).unwrap())).collect();
    g.deliver(&snapshot("e1", 20, 20, &format!(r#""h":20,"after":10,{}"#, missed(&events)))).await;
    g.reply(&rejoin, JOINED).await;
    let mut want: Vec<_> = (11..=20).map(|h| format!("E{h}h{h}r")).collect();
    want.push("S20".to_owned());
    assert_eq!(seen.since(10), want);
}

#[tokio::test(start_paused = true)]
async fn a_snapshot_the_app_has_no_place_for_is_asked_for_again_once_it_has() {
    let g = Gateway::new();
    let (_client, room, updates) = busy(&g, 2, &first()).await;
    g.deliver_all([changed("e1", 1, 1, ""), changed("e1", 2, 2, ""), changed("e1", 3, 3, "")]).await;

    // The app syncs by itself, while it is still behind.
    let checking = syncing(&room).await;
    let sync = g.until_sent("sys/sync", 1).await;
    g.deliver(&snapshot("e1", 3, 3, "")).await;
    g.reply(&sync, RESYNCED).await;
    checking.succeeded();
    assert_eq!(value_in(&room.snapshot()), 3);
    let seen = watch(updates).await;
    assert_eq!(seen.all(), ["E1#1", "E2#2"]);
    let again = g.until_sent("sys/sync", 2).await;
    g.deliver(&snapshot("e1", 3, 3, "")).await;
    g.reply(&again, RESYNCED).await;
    assert_eq!(seen.since(2), ["S3"]);
}

#[tokio::test(start_paused = true)]
async fn kept_events_in_a_snapshot_the_app_has_no_place_for_come_with_the_next_one() {
    let g = Gateway::new();
    let (_client, _room, updates) = busy(&g, 2, &snapshot("e1", 0, 0, r#""h":0"#)).await;
    g.deliver_all([kept("e1", 1, 1), kept("e1", 2, 2)]).await;

    // The room restarts, and what it kept meanwhile comes with its snapshot, while the app is still behind.
    let restarted = snapshot("e2", 0, 4, &format!(r#""h":4,"after":2,{}"#, missed(&[(3, 3), (4, 4)])));
    g.deliver(&restarted).await;
    let seen = watch(updates).await;
    let sync = g.until_sent("sys/sync", 1).await;
    assert_eq!(sync.body["h"], 2);
    g.deliver(&restarted).await;
    g.reply(&sync, RESYNCED).await;
    assert_eq!(seen.all(), ["E1#1h1", "E2#2h2", "E3h3r", "E4h4r", "S4"]);
}

#[tokio::test(start_paused = true)]
async fn the_news_that_a_room_is_closed_reaches_an_app_that_is_behind() {
    let g = Gateway::new();
    let (_client, _room, updates) = busy(&g, 2, &first()).await;
    for seq in 1..=5 {
        g.deliver(&changed("e1", seq, 7, "")).await;
    }
    g.deliver(r#"{"t":"$closed","room":"counter/r1","ri":"i1","d":{"reason":"kicked"}}"#).await;
    assert_eq!(watch(updates).await.all(), ["E7#1", "E7#2", "kicked", "end"]);
}

#[tokio::test(start_paused = true)]
async fn all_readers_of_a_room_wait_for_the_slowest_one_until_it_is_dropped() {
    let g = Gateway::new();
    let (_client, room, updates) = busy(&g, 2, &first()).await;
    let seen = watch(room.updates()).await;
    g.deliver_all([changed("e1", 1, 1, ""), changed("e1", 2, 2, ""), changed("e1", 3, 3, "")]).await;
    assert_eq!(seen.all(), ["S0", "E1#1", "E2#2"]);
    assert!(g.sent("sys/sync").is_empty());
    drop(updates);
    settle().await;
    let sync = g.sent("sys/sync").pop().unwrap();
    g.deliver(&snapshot("e1", 3, 3, "")).await;
    g.reply(&sync, RESYNCED).await;
    g.deliver(&changed("e1", 4, 4, "")).await;
    assert_eq!(seen.since(3), ["S3", "E4#4"]);
}

#[tokio::test(start_paused = true)]
async fn a_client_whose_app_stays_behind_does_not_wake_over_and_over() {
    let g = Gateway::new();
    let (_client, _room, mut updates) = busy(&g, 2, &first()).await;
    g.deliver_all([changed("e1", 1, 1, ""), changed("e1", 2, 2, ""), changed("e1", 3, 3, "")]).await;
    // It has caught up for a moment, and the snapshot it is sent finds it behind again.
    updates.next().await;
    let sync = g.until_sent("sys/sync", 1).await;
    let catch_up = format!(r#""h":3,"after":0,{}"#, missed(&[(1, 1), (2, 2), (3, 3)]));
    g.deliver(&snapshot("e1", 3, 3, &catch_up)).await;
    g.reply(&sync, RESYNCED).await;
    g.wait(3000).await;
    let looks = g.looks();
    g.wait(5000).await;
    // Nobody answers its next sync, which it sends again, and gives up after a while.
    assert!(g.looks() - looks < 40, "{}", g.looks() - looks);
}

#[tokio::test(start_paused = true)]
async fn an_app_that_stays_slower_than_the_room_gets_snapshots_and_never_goes_backwards() {
    let g = Gateway::new();
    let (_client, _room, mut updates) = g.joined(Options::new().max_pending_updates(5), &first()).await;
    let seen = Arc::new(Mutex::new(Vec::new()));
    let all = seen.clone();
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            let (is_snapshot, value) = match &update {
                Update::Snapshot(snapshot) => (true, value_in(snapshot)),
                Update::Event(event) => (false, super::scripted::value_of(&event.data)),
                other => panic!("{other:?}"),
            };
            all.lock().unwrap().push((is_snapshot, value));
            if !is_snapshot {
                sleep(std::time::Duration::from_millis(3)).await;
            }
        }
    });

    // The room produces events three times as fast as the app takes them. Every sync is answered with a snapshot of where the
    // room is. Then the room goes quiet, and the app ends up where the room is.
    let mut answered = 0;
    for step in 1..=600 {
        let position = step.min(300);
        if step <= 300 {
            g.deliver(&changed("e1", step, i64::try_from(step).unwrap(), "")).await;
        }
        for sync in g.sent("sys/sync").split_off(answered) {
            answered += 1;
            g.deliver(&snapshot("e1", position, i64::try_from(position).unwrap(), "")).await;
            g.reply(&sync, RESYNCED).await;
        }
        g.wait(if step <= 300 { 1 } else { 10 }).await;
    }

    // The app missed events, and was told so with a snapshot each time: an event always follows the event or the snapshot right
    // before it.
    let seen = seen.lock().unwrap();
    for (before, next) in seen.iter().zip(&seen[1..]) {
        assert!(if next.0 { next.1 >= before.1 } else { next.1 == before.1 + 1 }, "{next:?} follows {before:?}");
    }
    let snapshots = seen.iter().filter(|(is_snapshot, _)| *is_snapshot).count();
    assert_eq!(seen.last().unwrap().1, 300);
    assert!(snapshots > 1 && (2..300).contains(&(seen.len() - snapshots)), "{snapshots} of {}", seen.len());
}

#[tokio::test(start_paused = true)]
async fn an_update_is_not_lost_when_the_app_stops_waiting_for_it() {
    let g = Gateway::new();
    let (_client, _room, mut updates) = busy(&g, 10, &first()).await;
    tokio::select! {
        biased;
        update = updates.next() => panic!("{update:?}"),
        () = sleep(std::time::Duration::from_millis(5)) => {}
    }
    g.deliver(&changed("e1", 1, 1, "")).await;
    let seen = Seen::default();
    seen.add(line(&updates.next().await.unwrap()));
    assert_eq!(seen.all(), ["E1#1"]);
}
