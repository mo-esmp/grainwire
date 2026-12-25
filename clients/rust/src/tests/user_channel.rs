//! The user channel, against a gateway the test scripts.

use std::time::Duration;

use serde_json::{Value, json};

use super::history::{page, positions};
use super::scripted::{
    Acceptance, Call, Gateway, JOINED, Published, Seen, UNAVAILABLE, WITH_CHANNEL, assert_fails, settle, start,
};
use crate::{Client, ClientState, Error, HistoryOptions, HistoryPage, Options, Update, Updates, UserChannel};

const KEY: &str = "$user/me";

/// The snapshot of the channel, with what was missed after a position: the games "g1" for position 1 and so on.
fn caught_up(ri: &str, se: &str, h: u64, missed: Option<(u64, &[u64])>, gap: bool) -> String {
    let mut fields = json!({
        "t": "$snapshot", "room": KEY, "ri": ri, "se": se, "at": 0, "h": h, "d": null, "members": [], "gap": gap,
        "you": { "player": "alice", "status": "online" },
    });
    if let Some((after, positions)) = missed {
        let invite = |h: &u64| json!({ "t": "invite", "h": h, "d": { "game": format!("g{h}") } });
        fields["after"] = after.into();
        fields["missed"] = positions.iter().map(invite).collect();
    }
    fields.to_string()
}

/// The snapshot of a channel in which nothing was kept yet.
fn first() -> String {
    caught_up("i1", "e1", 0, None, false)
}

fn invite(ri: &str, se: &str, seq: u64, h: u64) -> String {
    let game = json!({ "game": format!("g{h}") });
    json!({ "t": "invite", "room": KEY, "ri": ri, "se": se, "seq": seq, "h": h, "d": game }).to_string()
}

/// Reads what the channel tells the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!" a snapshot that
/// tells of a gap.
async fn watch(mut updates: Updates) -> Seen {
    let seen = Seen::default();
    let all = seen.clone();
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            all.add(match update {
                Update::Snapshot(snapshot) => {
                    assert!(snapshot.view.is_null());
                    if snapshot.history_gap { "S!".to_owned() } else { "S".to_owned() }
                }
                Update::Event(event) => {
                    let data: Value = event.data.decode().unwrap();
                    let game = data["game"].as_str().unwrap();
                    event.seq.map_or(format!("{game}r"), |seq| format!("{game}#{seq}"))
                }
                other => format!("{other:?}"),
            });
        }
        all.add("end".to_owned());
    });
    settle().await;
    seen
}

/// Waits for this join of the channel and answers it with a snapshot and a reply.
async fn answer_join(g: &Gateway, count: usize, snapshot: &str) -> Published {
    let join = g.until_sent("me/sys/join", count).await;
    g.deliver(snapshot).await;
    g.reply(&join, JOINED).await;
    join
}

/// A client whose gateway offers the channel, with its first join answered.
async fn offered(g: &Gateway) -> (Client, UserChannel) {
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;
    answer_join(g, 1, &first()).await;
    let client = connecting.succeeded();
    let user = client.user().unwrap();
    (client, user)
}

async fn paging(user: &UserChannel, options: HistoryOptions) -> Call<HistoryPage> {
    let user = user.clone();
    start(async move { user.history(options).await }).await
}

#[tokio::test(start_paused = true)]
async fn the_channel_is_not_there_when_the_gateway_offers_none() {
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    assert!(client.user().is_none());
    g.wait(500).await;
    assert!(g.published().is_empty());
}

#[tokio::test(start_paused = true)]
async fn c38_a_page_of_its_history_fails_at_once_when_the_gateway_offers_none() {
    let g = Gateway::new();
    let (client, user) = offered(&g).await;
    g.reconnected(Acceptance::default()).await;
    assert!(client.user().is_none());
    for options in [HistoryOptions::new(), HistoryOptions::new().before(5)] {
        assert_fails!(paging(&user, options).await.failed(), Error::NotConnected);
    }
    assert!(g.sent("sys/history").is_empty());

    // From one that does it gets its page.
    g.reconnected(WITH_CHANNEL).await;
    answer_join(&g, 2, &first()).await;
    let reading = paging(&user, HistoryOptions::new()).await;
    let request = g.until_sent("sys/history", 1).await;
    page(&g, &request, None, &[]).await;
    assert!(positions(reading).is_empty());
}

#[tokio::test(start_paused = true)]
async fn the_channel_is_joined_as_part_of_connecting_and_its_first_reader_gets_what_was_kept() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;

    // A new client names the start of the channel's history: every notice it still keeps.
    let join = g.until_sent("me/sys/join", 1).await;
    join.assert_body(r#"{"create":false,"h":0}"#);
    g.wait(1000).await;
    assert!(!connecting.is_over());

    // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
    g.deliver(&caught_up("i1", "e1", 2, Some((0, &[1, 2])), false)).await;
    g.reply(&join, JOINED).await;
    let client = connecting.succeeded();
    g.deliver(&invite("i1", "e1", 1, 3)).await;
    let user = client.user().unwrap();
    let seen = watch(user.updates()).await;
    assert_eq!(seen.all(), ["g1r", "g2r", "S", "g3#1"]);

    // Another reader starts with the snapshot.
    let other = watch(user.updates()).await;
    g.deliver(&invite("i1", "e1", 2, 4)).await;
    assert_eq!(other.all(), ["S", "g4#2"]);
    assert_eq!(seen.since(4), ["g4#2"]);
    assert_eq!(g.sent("me/sys/join").len(), 1);
    client.close().await;
    settle().await;
    assert_eq!(other.since(2), ["end"]);
}

#[tokio::test(start_paused = true)]
async fn dropping_a_reader_of_the_channel_ends_neither_the_channel_nor_the_client() {
    let g = Gateway::new();
    let (client, user) = offered(&g).await;
    for _ in 0..3 {
        drop(user.updates());
    }
    settle().await;
    assert_eq!(client.state(), ClientState::Connected);
    let seen = watch(user.updates()).await;
    g.deliver(&invite("i1", "e1", 1, 1)).await;
    assert_eq!(seen.all(), ["S", "g1#1"]);
    assert!(g.sent("sys/leave").is_empty());
}

#[tokio::test(start_paused = true)]
async fn a_refused_join_does_not_hold_up_connecting_and_is_tried_again() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;
    let join = g.until_sent("me/sys/join", 1).await;
    g.reply(&join, UNAVAILABLE).await;
    let client = connecting.succeeded();
    assert_eq!(client.state(), ClientState::Connected);
    answer_join(&g, 2, &first()).await;
}

#[tokio::test(start_paused = true)]
async fn connecting_fails_when_the_join_gets_no_answer_in_time() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new().connect_timeout(Duration::from_secs(2))).await;
    g.connection().accept(WITH_CHANNEL).await;
    g.until_sent("me/sys/join", 1).await;
    g.wait(2000).await;
    assert_fails!(connecting.failed(), Error::Connect(_));
    assert!(g.connection().is_closed());
}

#[tokio::test(start_paused = true)]
async fn connecting_fails_when_the_connection_ends_before_the_join_is_answered() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;
    g.connection().end(Some(0x8B)).await;
    let Error::Connect(error) = connecting.failed() else { panic!("another error") };
    assert_eq!(error.reason_code(), Some(0x8B));
}

#[tokio::test(start_paused = true)]
async fn the_channel_is_joined_again_with_its_place_after_a_reconnect() {
    let g = Gateway::new();
    let (_client, user) = offered(&g).await;
    let seen = watch(user.updates()).await;
    g.deliver(&invite("i1", "e1", 1, 1)).await;
    g.reconnected(WITH_CHANNEL).await;
    assert_eq!(seen.all(), ["S", "g1#1"]);
    let join = answer_join(&g, 2, &caught_up("i1", "e1", 1, None, false)).await;
    join.assert_body(r#"{"create":false,"ri":"i1","h":1}"#);
}

#[tokio::test(start_paused = true)]
async fn the_channel_names_the_start_of_its_history_when_it_has_seen_no_kept_notice() {
    let g = Gateway::new();
    let _offered = offered(&g).await;
    g.reconnected(WITH_CHANNEL).await;
    answer_join(&g, 2, &first()).await.assert_body(r#"{"create":false,"ri":"i1","h":0}"#);
}

#[tokio::test(start_paused = true)]
async fn the_channel_is_joined_again_from_the_start_when_it_is_taken_away() {
    let g = Gateway::new();
    let (_client, user) = offered(&g).await;
    let seen = watch(user.updates()).await;
    // The channel is lost (with its silo, say). Its place was in the channel that is gone.
    g.deliver(&invite("i1", "e1", 1, 5)).await;
    let closed = json!({ "t": "$closed", "room": KEY, "ri": "i1", "d": { "reason": "removed" } });
    g.deliver(&closed.to_string()).await;
    let join = answer_join(&g, 2, &caught_up("i2", "e2", 1, Some((0, &[1])), false)).await;
    join.assert_body(r#"{"create":false,"h":0}"#);
    g.deliver(&invite("i2", "e2", 1, 2)).await;
    assert_eq!(seen.all(), ["S", "g5#1", "g1r", "S", "g2#1"]);
}

#[tokio::test(start_paused = true)]
async fn the_channel_pages_its_history_from_where_its_first_snapshot_starts_however_early_the_app_asks() {
    let g = Gateway::new();
    // The join's reply comes first; the snapshot is late.
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;
    let join = g.until_sent("me/sys/join", 1).await;
    g.reply(&join, JOINED).await;
    let client = connecting.succeeded();
    let user = client.user().unwrap();
    let options = HistoryOptions::new().limit(1);
    let (first, second) = (paging(&user, options).await, paging(&user, options).await);
    g.wait(200).await;
    assert!(g.sent("sys/history").is_empty());

    // Three invites are kept; the catch-up carries the newest alone.
    g.deliver(&caught_up("i1", "e1", 3, Some((0, &[3])), true)).await;
    let request = g.until_sent("sys/history", 1).await;
    request.assert_body(r#"{"ri":"i1","before":3,"limit":1}"#);
    page(&g, &request, Some(2), &[2]).await;
    let request = g.until_sent("sys/history", 2).await;
    request.assert_body(r#"{"ri":"i1","before":2,"limit":1}"#);
    page(&g, &request, None, &[1]).await;
    assert_eq!((positions(first), positions(second)), (vec![2], vec![1]));
    assert_eq!(watch(user.updates()).await.all(), ["g3r", "S!"]);
}

#[tokio::test(start_paused = true)]
async fn a_page_that_is_given_up_while_it_waits_for_the_first_snapshot_leaves_nothing_behind() {
    let g = Gateway::new();
    let connecting = g.connecting(Options::new()).await;
    g.connection().accept(WITH_CHANNEL).await;
    let join = g.until_sent("me/sys/join", 1).await;
    g.reply(&join, JOINED).await;
    let client = connecting.succeeded();
    let user = client.user().unwrap();
    let (given_up, waiting) = (paging(&user, HistoryOptions::new()).await, paging(&user, HistoryOptions::new()).await);
    given_up.give_up().await;
    assert_eq!(client.handle.with(|core| core.waiting_calls()), 1);
    g.deliver(&caught_up("i1", "e1", 1, None, false)).await;
    let request = g.until_sent("sys/history", 1).await;
    page(&g, &request, None, &[1]).await;
    assert_eq!(positions(waiting), [1]);
    assert_eq!(g.sent("sys/history").len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_page_waits_for_the_first_snapshot_no_longer_than_for_a_reply() {
    let g = Gateway::new();
    let options = Options::new().request_timeout(Duration::from_secs(2));
    let connecting = g.connecting(options).await;
    g.connection().accept(WITH_CHANNEL).await;
    let join = g.until_sent("me/sys/join", 1).await;
    g.reply(&join, JOINED).await;
    let client = connecting.succeeded();
    let user = client.user().unwrap();
    let reading = paging(&user, HistoryOptions::new()).await;
    g.wait(2100).await;
    assert_fails!(reading.failed(), Error::OutcomeUnknown { .. });
    assert!(g.sent("sys/history").is_empty());

    // Nor longer than the client is open.
    let reading = paging(&user, HistoryOptions::new()).await;
    client.close().await;
    settle().await;
    assert_fails!(reading.failed(), Error::NotConnected);
    let sync = start(async move { user.sync().await }).await;
    assert_fails!(sync.failed(), Error::NotConnected);
}

#[tokio::test(start_paused = true)]
async fn c40_a_join_that_was_under_way_is_not_sent_to_a_gateway_that_offers_no_channel() {
    let g = Gateway::new();
    let (client, user) = offered(&g).await;
    let seen = watch(user.updates()).await;
    g.deliver(&invite("i1", "e1", 1, 1)).await;
    g.reconnected(WITH_CHANNEL).await;
    g.until_sent("me/sys/join", 2).await;

    // That join has no answer yet when the connection ends, and the next gateway offers no channel.
    g.reconnected(Acceptance::default()).await;
    g.wait(20_000).await;
    assert_eq!(client.state(), ClientState::Connected);
    assert_eq!(g.sent("me/sys/join").len(), 2);

    // One that does gets a new join, from the channel's place.
    g.reconnected(WITH_CHANNEL).await;
    let join = answer_join(&g, 3, &caught_up("i1", "e2", 2, Some((1, &[2])), false)).await;
    join.assert_body(r#"{"create":false,"ri":"i1","h":1}"#);
    assert_eq!(seen.all(), ["S", "g1#1", "g2r", "S"]);
}

#[tokio::test(start_paused = true)]
async fn the_channel_can_be_checked() {
    let g = Gateway::new();
    let (_client, user) = offered(&g).await;
    let sync = start(async move { user.sync().await }).await;
    assert!(!sync.is_over());
    g.reply(&g.sent("me/sys/sync")[0], super::scripted::IN_SYNC).await;
    sync.succeeded();
}
