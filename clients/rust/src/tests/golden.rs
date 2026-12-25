//! The same example messages the server's tests are checked against (docs/protocol-golden).

use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use serde_json::json;

use super::ordering::shown;
use super::scripted::{Acceptance, Gateway, JOINED, changed, snapshot, start, syncing};
use crate::ordering::{OrderingEngine, OrderingOptions, Position};
use crate::protocol::{EventMessage, Message, ReplyMessage, SnapshotMessage, Stream, read_member, read_message};
use crate::{ClosedReason, Error, HistoryOptions, JoinOptions, Options, PresenceStatus};

fn golden_files() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../docs/protocol-golden")
}

pub(super) fn golden_file(name: &str) -> String {
    std::fs::read_to_string(golden_files().join(format!("{name}.json"))).unwrap()
}

fn golden(name: &str) -> (String, Message) {
    read_message(golden_file(name).as_bytes()).unwrap_or_else(|| panic!("{name} cannot be read"))
}

fn event(name: &str) -> EventMessage {
    let Message::Event(event) = golden(name).1 else { panic!("{name} is not an event") };
    event
}

fn golden_snapshot(name: &str) -> Arc<SnapshotMessage> {
    let Message::Snapshot(snapshot) = golden(name).1 else { panic!("{name} is not a snapshot") };
    Arc::new(snapshot)
}

fn reply(name: &str) -> ReplyMessage {
    let Message::Reply(reply) = golden(name).1 else { panic!("{name} is not a reply") };
    reply
}

fn engine() -> OrderingEngine {
    let options = OrderingOptions {
        gap_wait: Duration::from_millis(250),
        sync_interval: Duration::from_secs(15),
        sync_retry: Duration::from_secs(2),
        max_buffered: 2000,
        max_buffered_bytes: 1 << 24,
    };
    OrderingEngine::new(options, Duration::ZERO)
}

#[test]
fn c34_every_message_a_server_sends_is_read() {
    let mut read = 0;
    for file in std::fs::read_dir(golden_files()).unwrap() {
        let name = file.unwrap().file_name().into_string().unwrap();
        if let Some(name) = name.strip_suffix(".json").filter(|name| !name.starts_with("client-")) {
            golden(name);
            read += 1;
        }
    }
    assert!(read >= 13, "there are {read} messages");
}

#[test]
fn c34_the_messages_of_a_stream_flow_through_the_ordering_engine() {
    let mut engine = engine();
    let first = golden_snapshot("snapshot");
    assert_eq!(shown(&engine.receive_snapshot(first.clone(), Duration::ZERO)), ["snapshot c1a0/7f30/41"]);
    assert_eq!((first.you.player.as_str(), first.you.role.as_deref()), ("alice", Some("white")));
    assert_eq!(first.members.len(), 2);
    for name in ["event", "event-no-data", "presence"] {
        assert_eq!(engine.receive_event(event(name), Duration::ZERO).len(), 1, "{name}");
    }
    let stream = Stream { ri: "c1a0".to_owned(), se: "7f30".to_owned() };
    assert_eq!(engine.current(), Position { stream: Some(stream), seq: 44, h: None });
    assert!(event("event-no-data").data.is_null());
    let bob = read_member(event("presence").data.as_str()).unwrap();
    assert_eq!(
        (bob.player.as_str(), bob.role.as_deref(), bob.status),
        ("bob", Some("black"), PresenceStatus::Reconnecting)
    );
}

#[test]
fn c34_the_replies_carry_the_fields_the_client_relies_on() {
    let ok = reply("reply-ok");
    assert_eq!((ok.cmd.as_str(), ok.data.as_str()), ("0b6e", r#"{"accepted":true}"#));
    assert!(ok.error().is_none());
    let Some(Error::Rejected { code, reason }) = reply("reply-rejected").error() else { panic!("not rejected") };
    assert_eq!((code.as_str(), reason.as_deref()), ("rejected", Some("illegal move")));
    let Some(Error::Room { code, .. }) = reply("reply-error").error() else { panic!("not an error") };
    assert_eq!(code, "room-not-found");

    let resynced = reply("reply-resynced");
    assert_eq!(resynced.code(), "resynced");
    assert_eq!(resynced.stream, Stream { ri: "c1a0".to_owned(), se: "7f30".to_owned() });
    assert_eq!(resynced.at, Some(41));
    let Message::Closed(closed) = golden("closed").1 else { panic!("not closed") };
    assert_eq!((closed.reason, closed.message.as_deref()), (ClosedReason::Kicked, Some("bye")));
}

#[test]
fn c34_a_kept_events_position_a_snapshots_catch_up_and_a_page_of_history_are_read() {
    let mut engine = engine();
    let snapshot = golden_snapshot("snapshot-missed");
    assert_eq!(
        shown(&engine.receive_snapshot(snapshot.clone(), Duration::ZERO)),
        ["replayed 1005", "replayed 1009", "snapshot c1a0/9b21/0 gap"]
    );
    let missed: Vec<_> = snapshot.missed.iter().map(|kept| (kept.name.as_str(), kept.data.as_str())).collect();
    assert_eq!(missed, [("said", r#"{"text":"a"}"#), ("cleared", "null")]);
    assert_eq!((snapshot.h, snapshot.after), (1010, Some(1004)));
    assert_eq!(engine.current().h, Some(1010));

    let kept = event("event-kept");
    assert_eq!((kept.name.as_str(), kept.seq, kept.h, kept.data.as_str()), ("said", 42, 1007, r#"{"text":"hi"}"#));
    let page = reply("reply-history");
    assert_eq!((page.next, page.events[0].h, page.events[1].h), (998, 998, 1001));
}

#[test]
fn a_kept_event_without_a_name_or_a_position_is_left_out() {
    let page = r#"{"t":"$reply","room":"counter/r1","cmd":"c","status":"ok","events":
        [{"t":"","h":4},{"t":"said"},{"t":"said","h":0},7,{"t":"said","h":5}]}"#;
    let Some((_, Message::Reply(page))) = read_message(page.as_bytes()) else { panic!("it cannot be read") };
    assert_eq!(page.events.iter().map(|kept| (kept.name.as_str(), kept.h)).collect::<Vec<_>>(), [("said", 5)]);
}

#[test]
fn c34_the_user_channel_is_named_the_same_whoever_the_user_is() {
    assert_eq!(golden("event-user").0, crate::protocol::USER_CHANNEL_KEY);
    assert_eq!(event("event-user").name, "invite");
}

#[tokio::test(start_paused = true)]
async fn c34_the_client_writes_its_requests_as_the_examples_show() {
    const IDS: &str = r#""ri":"c1a0","se":"7f30""#;
    let g = Gateway::new();
    let client = g.connected(Options::new(), Acceptance::default()).await;
    let options =
        JoinOptions::new().create(true).settings(&json!({ "minutes": 10 })).data(&json!({ "role": "player" }));
    let joining = g.joining(&client, "r1", options).await;
    g.sent("sys/join")[0].assert_body(&golden_file("client-join"));
    g.deliver(&snapshot("e1", 42, 0, IDS)).await;
    g.reply(&g.sent("sys/join")[0], JOINED).await;
    let (room, _updates) = joining.succeeded();

    let moving = room.clone();
    start(async move { moving.request("move", &json!({ "from": "e2", "to": "e4" })).await }).await;
    g.sent("cmd/move")[0].assert_body(&golden_file("client-command"));
    syncing(&room).await;
    g.sent("sys/sync")[0].assert_body(&golden_file("client-sync"));
    let reading = room.clone();
    start(async move { reading.history(HistoryOptions::new().limit(50).before(1005)).await }).await;
    g.sent("sys/history")[0].assert_body(&golden_file("client-history"));

    g.deliver(&changed("e1", 43, 0, &format!(r#"{IDS},"h":1004"#))).await;
    g.reconnected(Acceptance::default()).await;
    g.until_sent("sys/join", 2).await.assert_body(&golden_file("client-rejoin"));
}
