//! The client's MQTT connection, against the test server and against one that the test scripts: what the other scripted tests
//! take for granted.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use bytes::Bytes;
use serde_json::{Value, json};
use tokio::sync::oneshot;
use tokio::time::{Instant, sleep, timeout};

use super::host::{host, until};
use super::network::{Certificate, Network, Script, Server, connack, scripted};
use super::scripted::{Seen, assert_fails, start};
use crate::connection::WebSocketTransport;
use crate::error::ConnectError;
use crate::options::new_id;
use crate::protocol::{PLAYER_PROPERTY, inbox_topic};
use crate::transport::{Connection, Listener, Transport};
use crate::{Client, ClientState, Error, JoinOptions, Options, Room, Update, Updates};

const CONNECT: u8 = 0x10;
const PUBACK: u8 = 0x40;
const PUBREC: u8 = 0x50;
const PUBREL: u8 = 0x62;
const PUBCOMP: u8 = 0x70;
const PINGREQ: u8 = 0xC0;
const PINGRESP: &[u8] = b"\xD0\x00";
const DISCONNECT: u8 = 0xE0;

/// Tells the client how many messages may wait for their acknowledgement.
const fn receive_maximum(count: u8) -> [u8; 3] {
    [0x21, 0, count]
}

const fn server_keep_alive(seconds: u8) -> [u8; 3] {
    [0x13, 0, seconds]
}

fn acknowledgement(kind: u8, id: [u8; 2]) -> [u8; 4] {
    [kind, 2, id[0], id[1]]
}

fn milliseconds(count: u64) -> Duration {
    Duration::from_millis(count)
}

/// A connection by itself, without a client.
struct Direct {
    id: String,
    connection: Arc<dyn Connection>,
    told: Arc<Told>,
}

/// What it told.
#[derive(Default)]
struct Told {
    messages: Mutex<Vec<Bytes>>,
    endings: Mutex<Vec<Option<u8>>>,
}

struct Teller(Arc<Told>);

impl Listener for Teller {
    fn received(&self, payload: Bytes) {
        self.0.messages.lock().unwrap().push(payload);
    }

    fn ended(&self, reason_code: Option<u8>) {
        self.0.endings.lock().unwrap().push(reason_code);
    }
}

impl Direct {
    fn new(url: &str) -> Self {
        let id = format!("direct-{}", new_id());
        let options = Options::new().client_id(&id).checked().unwrap();
        let told = Arc::<Told>::default();
        let connection = WebSocketTransport::new(url, &options).unwrap().connection(Box::new(Teller(told.clone())));
        // Ends the calls that wait for an answer, should one never come.
        let limited = connection.clone();
        tokio::spawn(async move {
            sleep(Duration::from_secs(60)).await;
            limited.close();
        });
        Self { id, connection, told }
    }

    /// One that is open, and has its inbox.
    async fn opened(url: &str) -> Self {
        let direct = Self::new(url);
        direct.open().await;
        direct.connection.subscribe(&inbox_topic(&direct.id), 0).await.unwrap();
        direct
    }

    /// One to a server that does what the script says.
    async fn scripted<F>(script: impl FnOnce(Server) -> F + Send + 'static) -> (Self, Script)
    where
        F: Future<Output = ()> + Send + 'static,
    {
        let (url, script) = scripted(script).await;
        (Self::new(&url), script)
    }

    async fn open(&self) {
        self.connection.open("alice", None).await.unwrap();
    }

    fn publish(&self, payload: impl Into<Bytes>, qos: u8, limit: usize) -> bool {
        self.connection.publish("t", &payload.into(), qos, limit, None)
    }

    fn publish_within(&self, payload: &'static str, patience: Duration) -> bool {
        self.connection.publish("t", &payload.into(), 1, 1000, Some(patience))
    }

    fn send(&self, path: &str, body: impl Into<Bytes>, qos: u8, limit: usize) -> bool {
        self.connection.publish(&format!("rooms/counter/{path}"), &body.into(), qos, limit, None)
    }

    /// The status of the reply to a command.
    async fn reply(&self, cmd: &str) -> String {
        let find = || {
            let messages = self.messages();
            messages
                .iter()
                .find(|message| message["cmd"] == cmd)
                .map(|reply| reply["status"].as_str().unwrap().to_owned())
        };
        until(&format!("the reply to {cmd}"), || find().is_some()).await;
        find().unwrap()
    }

    fn messages(&self) -> Vec<Value> {
        self.told.messages.lock().unwrap().iter().map(|payload| serde_json::from_slice(payload).unwrap()).collect()
    }

    fn endings(&self) -> Vec<Option<u8>> {
        self.told.endings.lock().unwrap().clone()
    }

    async fn ended(&self) {
        until("the end", || !self.endings().is_empty()).await;
        self.connection.gone().await;
    }
}

async fn connect(url: &str, options: Options) -> Client {
    let options = options.username("alice").reconnect_delay(milliseconds(100));
    Client::connect(url, options).await.unwrap()
}

async fn create_room(client: &Client) -> (Room, Updates) {
    client.join("counter", &new_id(), JoinOptions::new().create(true)).await.unwrap()
}

async fn add(room: &Room) -> i64 {
    room.request("add", &json!({ "amount": 1 })).await.unwrap().decode().unwrap()
}

/// Reads what is said in a room.
fn watch_talk(mut updates: Updates) -> Seen {
    let seen = Seen::default();
    let said = seen.clone();
    tokio::spawn(async move {
        while let Some(update) = updates.next().await {
            match update {
                Update::Event(event) if event.name == "said" => {
                    said.add(event.data.decode::<Value>().unwrap()["text"].as_str().unwrap().to_owned());
                }
                _ => {}
            }
        }
    });
    seen
}

// Against the test server

#[tokio::test]
async fn a_network_that_went_silent_is_found_by_resume_and_its_socket_is_closed() {
    let network = Network::new(None).await;
    let client = connect(&network.url(), Options::new()).await;
    let states = super::scripted::watch_states(client.state_changes()).await;
    let (room, _updates) = create_room(&client).await;
    assert_eq!(add(&room).await, 1);

    // On a connection that answers, it changes nothing.
    client.resume();
    sleep(milliseconds(300)).await;
    assert!(states.all().is_empty());

    network.lose_connections();
    client.resume();
    until("the client finds out and is back", || states.all().len() == 2).await;
    assert_eq!(states.all(), ["Reconnecting", "Connected"]);
    assert_eq!(add(&room).await, 2);
    until("the old socket is closed", || network.closed() == 1).await;
    assert_eq!(network.opened(), 2);
}

#[tokio::test]
async fn the_reason_the_server_gives_for_closing_arrives_once() {
    let direct = Direct::new(&host().await.url());
    let accepted = direct.connection.open("alice", Some("expires-in-ms:700")).await.unwrap();
    assert_eq!(accepted.property(PLAYER_PROPERTY), Some("alice"));
    assert_eq!(accepted.maximum_qos, 2);
    direct.ended().await;
    assert_eq!(direct.endings(), [Some(0xA0)]);
    direct.connection.close();
    direct.connection.close();
}

#[tokio::test]
async fn a_connection_that_is_cut_says_so_once_and_without_a_reason() {
    let network = Network::new(None).await;
    let direct = Direct::opened(&network.url()).await;
    network.cut();
    direct.ended().await;
    assert_eq!(direct.endings(), [None]);
    assert!(!direct.connection.probe().await);
    assert!(direct.connection.subscribe("t", 0).await.is_err());
}

#[tokio::test]
async fn a_connection_that_is_closed_says_nothing_more_also_when_it_was_still_being_made() {
    let open = Direct::opened(&host().await.url()).await;
    open.send("x/sys/leave", r#"{"cmd":"c1"}"#, 1, 1000);
    open.connection.close();
    open.connection.gone().await;
    assert!(open.messages().is_empty() && open.endings().is_empty());

    let network = Network::new(None).await;
    network.stand_still();
    let slow = Direct::new(&network.url());
    let connection = slow.connection.clone();
    let opening = start(async move { connection.open("alice", None).await.map_err(Error::Connect) }).await;
    until("the attempt has begun", || network.opened() == 1).await;
    slow.connection.close();
    opening.give_up().await; // as the client does
    network.go_on();
    until("the socket is closed", || network.closed() == 1).await;
    slow.connection.gone().await;
    assert!(slow.endings().is_empty());
}

#[tokio::test]
async fn closing_sends_what_waits_and_tells_the_server() {
    let network = Network::new(None).await;
    let direct = Direct::opened(&network.url()).await;
    for number in 0..3 {
        direct.send("x/sys/leave", format!(r#"{{"cmd":"c{number}"}}"#), 1, 1000);
    }
    direct.connection.close();
    direct.connection.gone().await;
    until("the socket is closed", || network.closed() == 1).await;
    let packets = network.frames().into_iter().filter(|(first, _)| *first == 0x82).flat_map(|(_, payload)| payload);
    let sent = String::from_utf8_lossy(&Vec::from_iter(packets)).into_owned();
    for number in 0..3 {
        assert!(sent.contains(&format!(r#""c{number}""#)), "{sent}");
    }
    assert!(sent.ends_with("\u{FFFD}\0"), "the last packet is MQTT's goodbye: {sent:?}");
}

#[tokio::test]
async fn closing_takes_a_second_and_no_more_with_a_network_that_takes_nothing() {
    let network = Network::new(None).await;
    let direct = Direct::opened(&network.url()).await;
    network.stand_still();
    direct.publish(vec![0; 20_000_000], 1, 1000);
    let started = Instant::now();
    direct.connection.close();
    direct.connection.gone().await;
    let took = started.elapsed();
    assert!(milliseconds(900) < took && took < milliseconds(3000), "{took:?}");
    assert!(direct.endings().is_empty());
}

#[tokio::test]
async fn a_server_that_is_not_there_or_speaks_something_else_is_a_connect_error() {
    let port = host().await.port;
    let addresses = [
        "ws://127.0.0.1:1/mqtt".to_owned(),
        format!("ws://127.0.0.1:{port}/health"),
        "ws://no-such-host.invalid/mqtt".to_owned(),
    ];
    for address in addresses {
        let error = Client::connect(&address, Options::new()).await.unwrap_err();
        assert_fails!(error, Error::Connect(ConnectError { reason_code: None, .. }));
    }
}

#[tokio::test]
async fn the_query_of_the_address_reaches_the_server() {
    // Asked for in the address, as a client of a later protocol version would.
    let direct = Direct::new(&format!("{}?gw-format=msgpack", host().await.url()));
    let accepted = direct.connection.open("alice", None).await.unwrap();
    assert_eq!(accepted.property("gw-format"), Some("msgpack"));
}

#[tokio::test]
async fn a_subscription_the_server_refuses_fails() {
    let direct = Direct::new(&host().await.url());
    direct.open().await;
    let error = direct.connection.subscribe(&inbox_topic("somebody-else"), 0).await.unwrap_err();
    assert!(error.reason_code.is_some_and(|code| code >= 0x80), "{error:?}");
}

#[tokio::test]
async fn what_does_not_fit_into_a_packet_is_refused_and_not_cut() {
    let url = host().await.url();
    let large = "x".repeat(65_536);
    let error = Client::connect(&url, Options::new().token(&large)).await.unwrap_err();
    assert!(error.to_string().contains("too long"), "{error}");
    assert_fails!(Client::connect(&url, Options::new().username(large)).await, Err(Error::InvalidArgument { .. }));
}

#[tokio::test]
async fn a_ping_of_the_server_is_answered_and_the_connection_goes_on() {
    let network = Network::new(None).await;
    let client = connect(&network.url(), Options::new()).await;
    let (room, _updates) = create_room(&client).await;
    network.send_to_client(b"\x89\x04ping");
    until("the answer", || network.frames().contains(&(0x8A, b"ping".to_vec()))).await;
    assert_eq!(add(&room).await, 1);
    assert_eq!(network.opened(), 1);
}

#[tokio::test]
async fn c36_a_leave_and_the_join_right_behind_it_reach_the_server_in_that_order() {
    let url = host().await.url();
    for qos in [1, 2] {
        let direct = Direct::opened(&url).await;
        let id = new_id();
        direct.send(&format!("{id}/sys/join"), r#"{"cmd":"join0","create":true}"#, qos, 1000);
        assert_eq!(direct.reply("join0").await, "ok");
        for count in 1..=50 {
            direct.send(&format!("{id}/sys/leave"), format!(r#"{{"cmd":"leave{count}"}}"#), qos, 1000);
            direct.send(&format!("{id}/sys/join"), format!(r#"{{"cmd":"join{count}"}}"#), qos, 1000);
            assert_eq!(direct.reply(&format!("join{count}")).await, "ok");
            let adding = format!(r#"{{"cmd":"add{count}","d":{{"amount":1}}}}"#);
            direct.send(&format!("{id}/cmd/add"), adding, qos, 1000);
            assert_eq!(direct.reply(&format!("add{count}")).await, "ok");
        }
    }
}

#[tokio::test]
async fn a_connection_that_stands_still_takes_so_many_messages_and_no_more_and_sends_all_it_took() {
    for qos in [1, 2] {
        let network = Network::new(None).await;
        let direct = Direct::opened(&network.url()).await;
        network.stand_still();
        let large = Bytes::from(format!(r#"{{"cmd":"c","pad":"{}"}}"#, "x".repeat(30_000)));
        let send = |limit| direct.send("x/sys/leave", large.clone(), qos, limit);
        assert_eq!((0..200).filter(|_| send(100)).count(), 100);
        sleep(milliseconds(300)).await;
        assert!(!send(100), "it takes no more");
        // Those with a higher limit still have places.
        assert!(send(200));

        // It takes one with a limit of 1 only when nothing of the others waits any more.
        network.go_on();
        until("every message to leave", || direct.send("x/sys/leave", r#"{"cmd":"last"}"#, qos, 1)).await;
        assert!(direct.connection.probe().await);
        direct.reply("last").await;
        assert!(direct.endings().is_empty());
        assert_eq!(network.opened(), 1);
    }
}

#[tokio::test]
async fn an_app_that_sends_faster_than_the_network_is_told_so() {
    let network = Network::new(None).await;
    let client = connect(&network.url(), Options::new()).await;
    let (room, _updates) = create_room(&client).await;
    network.stand_still();
    // Not one that comes back to this client: the server closes a connection for which too much waits.
    let text = json!({ "text": "x".repeat(10_000) });
    let mut sent = 0;
    let error = loop {
        match room.send("say-to-others", &text) {
            Ok(()) => sent += 1,
            Err(error) => break error,
        }
    };
    assert_fails!(error, Error::NotSent { .. });
    assert_eq!(sent, 1000);
    // The client's own messages, what resume asks say, still have places.
    client.resume();
    network.go_on();
    sleep(milliseconds(1000)).await;
    assert_eq!(client.state(), ClientState::Connected);
    assert_eq!(network.opened(), 1);
}

#[tokio::test]
async fn messages_are_sent_in_order_and_large_ones_arrive_whole() {
    let client = connect(&host().await.url(), Options::new()).await;
    let (room, updates) = create_room(&client).await;
    let said = watch_talk(updates);
    let mut want = Vec::new();
    for count in 0..500 {
        want.push(count.to_string());
        room.send("say", &json!({ "text": want[count] })).unwrap();
        // The server drops commands of a client that has too many under way.
        if count % 20 == 0 {
            room.request("typing", &()).await.unwrap();
        }
    }
    until("every message", || said.all().len() == 500).await;
    assert_eq!(said.all(), want);

    let large = "abcdefgh".repeat(5000);
    room.request("say", &json!({ "text": large })).await.unwrap();
    until("the large one", || said.all().len() == 501).await;
    assert!(said.all()[500] == large, "it is whole");
}

#[tokio::test]
async fn connects_over_tls_to_a_host_whose_certificate_is_trusted() {
    let certificate = Certificate::new("localhost");
    let network = Network::new(Some(&certificate)).await;
    let local = format!("wss://localhost:{}/mqtt", network.port);
    let trusting = || Options::new().root_certificates(certificate.pem.clone());
    let client = connect(&local, trusting()).await;
    let (room, updates) = create_room(&client).await;
    let said = watch_talk(updates);
    // More than one TLS record.
    let large = "0123456789".repeat(5000);
    room.request("say", &json!({ "text": large })).await.unwrap();
    until("the large one", || said.all().len() == 1).await;
    assert!(said.all()[0] == large, "it is whole");

    // Not one that nobody it trusts has signed, nor one that is for another host.
    let other = format!("wss://127.0.0.1:{}/mqtt", network.port);
    for (url, options) in [(local, Options::new()), (other, trusting())] {
        let Error::Connect(error) = Client::connect(&url, options).await.unwrap_err() else { panic!("{url}") };
        let cause = std::error::Error::source(&error).unwrap().to_string();
        assert!(cause.contains("certificate"), "{url}: {cause}");
    }
}

// Against a server that the test scripts

#[tokio::test]
async fn the_first_packet_names_the_client_and_asks_for_no_session() {
    let (sender, connect) = oneshot::channel();
    let (direct, script) = Direct::scripted(|mut server| async move {
        sender.send(server.expect(CONNECT).await).unwrap();
        server.send(&connack(0, &[])).await;
    })
    .await;
    // An empty token is one too.
    direct.connection.open("alice", Some("")).await.unwrap();
    script.finished().await;
    let mut want = b"\0\x04MQTT\x05\xC2\0\x3C\x05\x27\0\x10\0\0\0\x27".to_vec();
    want.extend_from_slice(direct.id.as_bytes());
    want.extend_from_slice(b"\0\x05alice\0\0");
    assert_eq!(connect.await.unwrap(), want);
}

#[tokio::test]
async fn a_refusal_says_why() {
    for (properties, want) in [(&b"\x1F\0\x03why"[..], "why (0x87)"), (b"", "not authorized (0x87)")] {
        let (direct, script) = Direct::scripted(move |mut server| async move {
            server.expect(CONNECT).await;
            server.send(&connack(0x87, properties)).await;
        })
        .await;
        let error = direct.connection.open("alice", None).await.unwrap_err();
        assert_eq!(error.reason_code, Some(0x87));
        assert!(error.to_string().ends_with(want), "{error}");
        script.finished().await;
        direct.connection.gone().await;
        assert!(direct.endings().is_empty());
    }
}

#[tokio::test]
async fn what_is_not_mqtt_ends_the_connection() {
    const MESSAGE: &[u8] = b"\x30\x05\0\x01a\0x";
    let wrong: [(&str, &[u8]); 5] = [
        ("a text", b""),
        ("a length without an end", b"\x30\xFF\xFF\xFF\xFF\x01"),
        ("a packet cut short", b"\x30\x02\0\x09"),
        ("an acknowledgement without an id", b"\x40\0"),
        ("an unknown property", b"\xE0\x03\0\x01\x7F"),
    ];
    for (name, sent) in wrong {
        for is_open in [true, false] {
            let (direct, script) = Direct::scripted(move |mut server| async move {
                if is_open {
                    server.accept(&[]).await;
                }
                if sent.is_empty() {
                    server.send_text("text").await;
                }
                server.send(&[sent, MESSAGE].concat()).await;
                server.until_closed().await;
            })
            .await;
            let opening = direct.connection.open("alice", None).await;
            assert_eq!(opening.is_ok(), is_open, "{name}");
            if is_open {
                direct.ended().await;
            }
            script.finished().await;
            direct.connection.gone().await;
            assert_eq!(direct.endings().len(), usize::from(is_open), "{name}");
            assert!(direct.told.messages.lock().unwrap().is_empty(), "{name}");
        }
    }
}

#[tokio::test]
async fn c42_a_message_larger_than_the_client_accepts_ends_the_connection_before_it_is_read() {
    // The first bytes of a packet of 1 MiB and one byte, and of a WebSocket message with 2 MiB and one byte in it.
    let packet = b"\x82\x04\x30\xFD\xFF\x3F".to_vec();
    let message = b"\x82\x7F\0\0\0\0\0\x20\0\x01".to_vec();
    for frame in [packet, message] {
        let network = Network::new(None).await;
        let direct = Direct::opened(&network.url()).await;
        network.send_to_client(&frame);
        direct.ended().await;
        assert_eq!(direct.endings(), [None]);
    }
}

#[tokio::test]
async fn packets_are_found_however_they_are_cut_into_messages() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&[]).await;
        let mut all = Vec::new();
        for number in 0..3 {
            let body = format!(r#"{{"number":{number},"pad":"{}"}}"#, "x".repeat(200));
            let size = body.len() + 4;
            all.extend([
                0x30,
                u8::try_from(size % 128).unwrap() | 128,
                u8::try_from(size / 128).unwrap(),
                0,
                1,
                b't',
                0,
            ]);
            all.extend(body.into_bytes());
        }
        server.send(&all).await;
        for byte in &all {
            server.send(&[*byte]).await;
        }
        server.send(&[]).await;
        for part in all.chunks(150) {
            server.send(part).await;
        }
        server.until_closed().await;
    })
    .await;
    direct.open().await;
    until("every message", || direct.messages().len() == 9).await;
    assert!(direct.messages().iter().enumerate().all(|(place, message)| message["number"] == place % 3));
    direct.connection.close();
    script.finished().await;
}

#[tokio::test]
async fn no_more_messages_are_on_their_way_than_the_server_allows() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&receive_maximum(2)).await;
        let (first, payload) = server.expect_message(1).await;
        assert_eq!(payload, b"a");
        assert_eq!(server.expect_message(1).await.1, b"b");
        // The probe went out before the third.
        server.expect(PINGREQ).await;
        server.send(&acknowledgement(PUBACK, first)).await;
        assert_eq!(server.expect_message(1).await.1, b"c");
        server.send(PINGRESP).await;
        server.expect(PINGREQ).await;
        server.send(PINGRESP).await;
        server.until_closed().await;
    })
    .await;
    direct.open().await;
    let taken = ["a", "b", "c", "d", "e"].map(|payload| direct.publish(payload, 1, 4));
    assert_eq!(taken, [true, true, true, true, false]);
    assert!(direct.connection.probe().await);
    assert!(direct.connection.probe().await);
    direct.connection.close();
    script.finished().await;
}

/// An id has 16 bits, and 0 is none.
#[tokio::test]
async fn a_message_gets_an_id_that_is_free_also_after_the_last_one() {
    const MESSAGES: usize = 65_600;
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&[]).await;
        // The answer to the first one never comes.
        let (first, _) = server.expect_message(1).await;
        let mut acknowledgements = Vec::new();
        for i in 1..=MESSAGES {
            let (id, _) = server.expect_message(1).await;
            assert!(id != [0, 0] && id != first, "message {i} has the id {id:?}");
            acknowledgements.extend(acknowledgement(PUBACK, id));
            if i % 500 == 0 || i == MESSAGES {
                server.send(&std::mem::take(&mut acknowledgements)).await;
            }
        }
    })
    .await;
    direct.open().await;
    for _ in 0..=MESSAGES {
        until("a free place", || direct.publish("a", 1, 1000)).await;
    }
    script.finished().await;
}

#[tokio::test]
async fn c35_a_message_whose_time_is_up_before_the_server_takes_another_one_is_not_sent() {
    let (time_is_up, go_on) = oneshot::channel();
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&receive_maximum(1)).await;
        let (first, _) = server.expect_message(1).await;
        go_on.await.unwrap();
        server.send(&acknowledgement(PUBACK, first)).await;
        assert_eq!(server.expect_message(1).await.1, b"d");
    })
    .await;
    direct.open().await;
    direct.publish("a", 1, 1000);
    direct.publish_within("b", milliseconds(20));
    direct.publish_within("c", milliseconds(20));
    direct.publish_within("d", milliseconds(60_000));
    sleep(milliseconds(50)).await;
    time_is_up.send(()).unwrap();
    script.finished().await;
}

#[tokio::test]
async fn c35_a_message_whose_time_is_up_before_the_network_takes_it_is_not_sent() {
    const LARGE: usize = 20_000_000; // more than the buffers on the way hold
    let (time_is_up, go_on) = oneshot::channel();
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&receive_maximum(6)).await;
        go_on.await.unwrap();
        assert_eq!(server.expect_message(1).await.1.len(), LARGE);
        // Those that were late have left their places to these.
        for want in ["b", "d", "f", "g", "h"] {
            assert_eq!(server.expect_message(1).await.1, want.as_bytes());
        }
        server.until_closed().await;
    })
    .await;
    direct.open().await;
    direct.publish(vec![0; LARGE], 1, 1000);
    sleep(milliseconds(50)).await; // it is on its way
    let (short, long) = (milliseconds(20), milliseconds(60_000));
    for (payload, patience) in [
        ("b", Some(long)),
        ("c", Some(short)),
        ("d", None),
        ("e", Some(short)),
        ("f", None),
        ("g", Some(long)),
        ("h", None),
    ] {
        assert!(direct.connection.publish("t", &payload.into(), 1, 8, patience));
    }
    assert!(!direct.publish("", 1, 8), "there is no place left");
    sleep(milliseconds(50)).await;
    time_is_up.send(()).unwrap();
    // Six wait for their acknowledgement: the places of the late ones are free.
    until("there are two places", || direct.publish("", 1, 7)).await;
    direct.connection.close();
    script.finished().await;
}

#[tokio::test]
async fn a_message_at_qos_2_is_over_when_the_server_has_completed_or_refused_it() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&receive_maximum(1)).await;
        let (first, payload) = server.expect_message(2).await;
        assert_eq!(payload, b"a");
        server.expect(PINGREQ).await;
        server.send(&acknowledgement(PUBREC, first)).await;
        assert_eq!(server.expect(PUBREL).await, first);
        server.send(PINGRESP).await;
        // Received, and not yet completed.
        server.expect(PINGREQ).await;
        server.send(&acknowledgement(PUBCOMP, first)).await;
        let (second, payload) = server.expect_message(2).await;
        assert_eq!(payload, b"b");
        server.send(&[PUBREC, 3, second[0], second[1], 0x87]).await;
        assert_eq!(server.expect_message(2).await.1, b"c");
        server.send(PINGRESP).await;
        server.until_closed().await;
    })
    .await;
    direct.open().await;
    for payload in ["a", "b", "c"] {
        assert!(direct.publish(payload, 2, 1000));
    }
    assert!(direct.connection.probe().await);
    assert!(direct.connection.probe().await);
    direct.connection.close();
    script.finished().await;
}

#[tokio::test]
async fn messages_are_acknowledged_and_given_once() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&[]).await;
        server.send(b"\x30\x05\0\x01t\x000\x32\x07\0\x01t\0\x07\x001\x34\x07\0\x01t\0\x07\x002").await;
        assert_eq!(server.expect(PUBACK).await, [0, 7]);
        assert_eq!(server.expect(PUBREC).await, [0, 7]);
        server.send(&acknowledgement(PUBREL, [0, 7])).await;
        assert_eq!(server.expect(PUBCOMP).await, [0, 7]);
    })
    .await;
    direct.open().await;
    script.finished().await;
    assert_eq!(direct.messages(), [0, 1, 2]);
}

#[tokio::test]
async fn a_server_that_sends_and_does_not_read_the_answers_loses_the_connection() {
    let pubrels = |count| acknowledgement(PUBREL, [0, 7]).repeat(count);
    let (read_all, has_read) = oneshot::channel();
    let (is_stuck, may_send) = oneshot::channel();
    let (more, may_send_more) = oneshot::channel();
    let (over, is_over) = oneshot::channel::<()>();
    let (direct, script) = Direct::scripted(move |mut server| async move {
        server.accept(&[]).await;
        // The answers that a server has read count no more.
        server.send(&pubrels(20_000)).await;
        for _ in 0..20_000 {
            server.expect(PUBCOMP).await;
        }
        read_all.send(()).unwrap();
        may_send.await.unwrap();
        server.send(&pubrels(90_000)).await;
        server.send(b"\x30\x06\0\x01t\0{}").await;
        may_send_more.await.unwrap();
        server.send(&pubrels(20_000)).await;
        let _ = is_over.await;
    })
    .await;
    direct.open().await;
    has_read.await.unwrap();
    direct.publish(vec![0; 20_000_000], 0, 1000); // more than the buffers on the way hold
    sleep(milliseconds(50)).await; // it is on its way
    is_stuck.send(()).unwrap();
    until("the message behind the first ones", || direct.messages().len() == 1).await;
    assert!(direct.endings().is_empty());
    more.send(()).unwrap();
    direct.ended().await;
    assert_eq!(direct.endings(), [None]);
    over.send(()).unwrap();
    script.finished().await;
}

#[tokio::test]
async fn an_answer_that_nobody_asked_for_changes_nothing() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&[]).await;
        // Of a kind the client has no use for, too.
        server.send(b"\xF0\0").await;
        server.send(PINGRESP).await;
        server.send(&acknowledgement(PUBACK, [0, 9])).await;
        server.send(b"\x90\x04\0\x09\0\0").await;
        server.send(&connack(0, &[])).await;
        server.expect(PINGREQ).await;
        server.send(PINGRESP).await;
        server.expect(DISCONNECT).await;
    })
    .await;
    direct.open().await;
    assert!(direct.connection.probe().await);
    direct.connection.close();
    script.finished().await;
    assert!(direct.endings().is_empty());
}

#[tokio::test]
async fn the_keep_alive_is_the_servers_and_finds_a_server_that_does_not_answer() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&server_keep_alive(1)).await;
        for _ in 0..2 {
            server.expect(PINGREQ).await;
            server.send(PINGRESP).await;
        }
        server.expect(PINGREQ).await;
        server.until_closed().await;
    })
    .await;
    direct.open().await;
    let started = Instant::now();
    direct.ended().await;
    assert_eq!(direct.endings(), [None]);
    let took = started.elapsed();
    assert!(milliseconds(2900) < took && took < milliseconds(4000), "not four times 0.75 s: {took:?}");
    script.finished().await;
}

#[tokio::test]
async fn a_server_that_wants_no_keep_alive_gets_none() {
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&server_keep_alive(0)).await;
        let next = timeout(milliseconds(500), server.next()).await;
        assert!(next.is_err(), "the client sent {next:?}");
    })
    .await;
    direct.open().await;
    script.finished().await;
}

#[tokio::test]
async fn closing_waits_until_the_network_has_taken_what_was_sent() {
    const LARGE: usize = 8_000_000; // more than the buffers on the way hold
    let (direct, script) = Direct::scripted(|mut server| async move {
        server.accept(&[]).await;
        sleep(milliseconds(100)).await;
        assert_eq!(server.expect_message(1).await.1.len(), LARGE);
        server.expect(DISCONNECT).await;
    })
    .await;
    direct.open().await;
    direct.publish(vec![0; LARGE], 1, 1000);
    direct.connection.close();
    direct.connection.gone().await;
    script.finished().await;
}
