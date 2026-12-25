//! One MQTT connection over a WebSocket. This is the only file that names the WebSocket library, and the TLS one.

use std::collections::{HashMap, HashSet, VecDeque};
use std::ops::Range;
use std::pin::pin;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError, Weak};
use std::time::Duration;

use bytes::{Buf, Bytes, BytesMut};
use futures_core::Stream;
use futures_util::{SinkExt, StreamExt};
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;
use tokio::sync::{Notify, OnceCell, oneshot, watch};
use tokio::time::{sleep, timeout};
use tokio_rustls::TlsConnector;
use tokio_rustls::client::TlsStream;
use tokio_rustls::rustls::pki_types::pem::PemObject;
use tokio_rustls::rustls::pki_types::{CertificateDer, ServerName};
use tokio_rustls::rustls::{self, ClientConfig, RootCertStore};
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::http::{HeaderValue, Uri};
use tokio_tungstenite::tungstenite::protocol::WebSocketConfig;
use tokio_tungstenite::tungstenite::{self, Message};
use tokio_tungstenite::{WebSocketStream, client_async_with_config};

use crate::clock::Clock;
use crate::error::ConnectError;
use crate::mqtt::{self, Answer, FIRST_REFUSAL, MAX_STRING, Packet, PacketReader};
use crate::transport::{Accepted, BoxFuture, Connection, Listener, Transport};
use crate::{Error, Options};

/// The longest the gateway allows.
const KEEP_ALIVE: Duration = Duration::from_secs(60);
/// How long the last bytes may take to leave when the connection is closed.
const GOODBYE_TIMEOUT: Duration = Duration::from_secs(1);
/// The most bytes that go out in one WebSocket message. MQTT allows a packet to be cut anywhere.
const MAX_FRAME: usize = 32 * 1024;
/// The most answers to packets of the server that may wait for the network. A server that keeps to MQTT leaves at most 65,535
/// messages unanswered. One that sends more and reads nothing ends the connection, and does not fill the memory.
const MAX_UNSENT_ANSWERS: usize = 100_000;
/// A WebSocket message can hold several packets, and be this much larger than the largest of them.
const MORE_PACKETS: usize = 1 << 20;
/// The library keeps a buffer of this size for each connection.
const READ_BUFFER: usize = 16 * 1024;

trait Socket: AsyncRead + AsyncWrite + Send + Unpin + 'static {}
impl<T: AsyncRead + AsyncWrite + Send + Unpin + 'static> Socket for T {}
type WebSocket = WebSocketStream<Box<dyn Socket>>;

/// Makes MQTT connections to one address.
pub(crate) struct WebSocketTransport {
    address: Arc<Address>,
    client_id: String,
}

struct Address {
    uri: Uri,
    host: String,
    port: u16,
    /// None for a `ws://` address.
    tls: Option<Tls>,
    /// The largest packet to accept, in bytes. A larger one ends the connection.
    max_packet: u32,
}

struct Tls {
    server_name: ServerName<'static>,
    extra_roots: Vec<CertificateDer<'static>>,
    /// Made once: the system's certificates are read for it.
    config: OnceCell<Arc<ClientConfig>>,
}

impl WebSocketTransport {
    pub(crate) fn new(address: &str, options: &Options) -> Result<Self, Error> {
        let refused = |message: String| Error::InvalidArgument { message };
        let bad_address = || refused(format!("the address must be a ws:// or wss:// one, not {address:?}"));
        let uri: Uri = address.parse().map_err(|_| bad_address())?;
        let host = uri.host().unwrap_or_default().trim_matches(['[', ']']).to_owned();
        let is_secure = match uri.scheme_str() {
            Some("ws") => false,
            Some("wss") => true,
            _ => return Err(bad_address()),
        };
        // The library takes any text for a port.
        let host_and_port = uri.authority().map_or("", |authority| authority.as_str());
        let has_port = host_and_port.rsplit(['@', ']']).next().is_some_and(|end| end.contains(':'));
        if host.is_empty() || (has_port && uri.port_u16().is_none()) {
            return Err(bad_address());
        }

        let tls = if is_secure {
            let mut extra_roots = Vec::new();
            for pem in &options.root_certificates {
                for certificate in CertificateDer::pem_slice_iter(pem) {
                    let certificate = certificate
                        .map_err(|error| refused(format!("root_certificates must be certificates in PEM: {error}")))?;
                    extra_roots.push(certificate);
                }
            }
            let server_name = ServerName::try_from(host.clone()).map_err(|_| bad_address())?;
            Some(Tls { server_name, extra_roots, config: OnceCell::new() })
        } else {
            None
        };
        let port = uri.port_u16().unwrap_or(if is_secure { 443 } else { 80 });
        Ok(Self {
            address: Arc::new(Address { uri, host, port, tls, max_packet: options.max_incoming_message_bytes }),
            client_id: options.chosen_id().to_owned(),
        })
    }
}

impl Transport for WebSocketTransport {
    fn connection(&self, listener: Box<dyn Listener>) -> Arc<dyn Connection> {
        MqttConnection::new(self.address.clone(), self.client_id.clone(), listener)
    }
}

impl Address {
    async fn connect(&self) -> Result<WebSocket, ConnectError> {
        let failed = |error| ConnectError::new("the server could not be reached").caused_by(error);
        let tcp = TcpStream::connect((self.host.as_str(), self.port)).await.map_err(failed)?;
        // Without it a small message could wait for the acknowledgement of the one before it.
        tcp.set_nodelay(true).map_err(failed)?;
        let socket: Box<dyn Socket> = match &self.tls {
            None => Box::new(tcp),
            Some(tls) => Box::new(tls.secure(tcp).await?),
        };

        let failed = |error: tungstenite::Error| {
            ConnectError::new("there is no WebSocket for MQTT at the address").caused_by(error)
        };
        let mut request = self.uri.clone().into_client_request().map_err(failed)?;
        request.headers_mut().insert("Sec-WebSocket-Protocol", HeaderValue::from_static("mqtt"));
        // The library reads a whole message before it gives it away.
        let max_message = Some(self.max_packet as usize + MORE_PACKETS);
        let config = WebSocketConfig::default()
            .read_buffer_size(READ_BUFFER)
            .write_buffer_size(0)
            .max_message_size(max_message)
            .max_frame_size(max_message);
        let (socket, _) = client_async_with_config(request, socket, Some(config)).await.map_err(failed)?;
        Ok(socket)
    }
}

impl Tls {
    async fn secure(&self, tcp: TcpStream) -> Result<TlsStream<TcpStream>, ConnectError> {
        let config = self.config.get_or_try_init(|| async {
            let extra_roots = self.extra_roots.clone();
            // It reads files.
            tokio::task::spawn_blocking(move || tls_config(extra_roots))
                .await
                .map_err(|error| ConnectError::new("TLS could not be set up").caused_by(error))?
                .map_err(|error| ConnectError::new("TLS could not be set up").caused_by(error))
        });
        TlsConnector::from(config.await?.clone())
            .connect(self.server_name.clone(), tcp)
            .await
            .map_err(|error| ConnectError::new("there is no safe connection to the server").caused_by(error))
    }
}

/// Trusts what the system trusts, and these certificates.
fn tls_config(extra_roots: Vec<CertificateDer<'static>>) -> Result<Arc<ClientConfig>, rustls::Error> {
    let mut roots = RootCertStore::empty();
    roots.add_parsable_certificates(rustls_native_certs::load_native_certs().certs);
    for root in extra_roots {
        roots.add(root)?;
    }
    // Named here, so that it does not matter what the app chooses for the whole process.
    let config = ClientConfig::builder_with_provider(Arc::new(rustls::crypto::aws_lc_rs::default_provider()))
        .with_safe_default_protocol_versions()?
        .with_root_certificates(roots)
        .with_no_client_auth();
    Ok(Arc::new(config))
}

/// Speaks MQTT 5 over a WebSocket. One task reads and writes, at the same time, and nothing else waits for the network.
struct MqttConnection {
    this: Weak<Self>,
    address: Arc<Address>,
    client_id: String,
    listener: Box<dyn Listener>,
    state: Mutex<State>,
    /// There is something to write, or the connection was closed.
    has_outgoing: Notify,
    /// The server has accepted the connection.
    accepted: Notify,
    /// The connection was closed.
    closing: Notify,
    /// It has ended once the task has let go of the sender.
    gone: watch::Receiver<()>,
}

struct State {
    /// True once the server has accepted the connection.
    is_open: bool,
    is_closed: bool,
    gone: Option<watch::Sender<()>>,
    /// Who waits for the CONNACK. Whoever waits for an answer gets none when the connection ends.
    opening: Option<oneshot::Sender<Answer>>,
    /// Who waits for the answers to subscribe requests, by packet id, and to pings, oldest first.
    subscribing: HashMap<u16, oneshot::Sender<u8>>,
    pings: VecDeque<oneshot::Sender<()>>,
    keep_alive: Duration,

    /// Packets the network has not taken yet, and which of them may come too late. The writer takes all of them at once.
    outgoing: BytesMut,
    timed: VecDeque<TimedPacket>,
    /// How many of them answer a packet of the server.
    unsent_answers: usize,
    /// What the deadlines count by.
    clock: Clock,
    /// Messages the server has not acknowledged, by packet id, and those that wait because it takes no more of them at the same
    /// time.
    unacknowledged: HashSet<u16>,
    receive_maximum: usize,
    waiting: VecDeque<WaitingMessage>,
    last_packet_id: u16,
}

struct WaitingMessage {
    topic: String,
    payload: Bytes,
    qos: u8,
    /// None for a message that is never late.
    deadline: Option<Duration>,
}

/// A message in the outgoing packets that is left out when its turn comes after its deadline. The server may have forgotten its
/// command by then, and would run it again.
struct TimedPacket {
    start: usize,
    end: usize,
    packet_id: u16,
    deadline: Duration,
}

impl MqttConnection {
    fn new(address: Arc<Address>, client_id: String, listener: Box<dyn Listener>) -> Arc<Self> {
        let (sender, gone) = watch::channel(());
        Arc::new_cyclic(|this| Self {
            this: this.clone(),
            address,
            client_id,
            listener,
            state: Mutex::new(State {
                is_open: false,
                is_closed: false,
                gone: Some(sender),
                opening: None,
                subscribing: HashMap::new(),
                pings: VecDeque::new(),
                keep_alive: KEEP_ALIVE,
                outgoing: BytesMut::new(),
                timed: VecDeque::new(),
                unsent_answers: 0,
                clock: Clock::of_the_system(),
                unacknowledged: HashSet::new(),
                receive_maximum: u16::MAX.into(),
                waiting: VecDeque::new(),
                last_packet_id: 0,
            }),
            has_outgoing: Notify::new(),
            accepted: Notify::new(),
            closing: Notify::new(),
            gone,
        })
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// Changes the state, and has the writer send what that gives it to send.
    fn change<T>(&self, change: impl FnOnce(&mut State) -> T) -> T {
        let mut state = self.state();
        let result = change(&mut state);
        if state.is_closed {
            // Only the goodbye may follow (see `close`).
            return result;
        }
        let has_outgoing = !state.outgoing.is_empty();
        drop(state);
        if has_outgoing {
            self.has_outgoing.notify_one();
        }
        result
    }

    /// Reads and writes until the connection has ended.
    async fn run(self: Arc<Self>, socket: WebSocket, _gone: watch::Sender<()>) {
        let (sink, stream) = socket.split();
        let reason_code = tokio::select! {
            reason_code = self.read(stream) => reason_code,
            () = self.write(sink) => None,
            () = self.stay_alive() => None,
            () = self.say_goodbye() => None,
        };
        let has_ended = {
            let mut state = self.state();
            !std::mem::replace(&mut state.is_closed, true) && state.is_open
        };
        self.let_go();
        if has_ended {
            self.listener.ended(reason_code);
        }
    }

    /// Ends the calls that wait.
    fn let_go(&self) {
        let mut state = self.state();
        let calls = (state.opening.take(), std::mem::take(&mut state.subscribing), std::mem::take(&mut state.pings));
        state.waiting.clear();
        drop(state);
        drop(calls);
    }

    /// Returns when nothing more arrives, with the reason code if the server gave one.
    async fn read(&self, socket: impl Stream<Item = Result<Message, tungstenite::Error>>) -> Option<u8> {
        let mut socket = pin!(socket);
        let mut reader = PacketReader::new(self.address.max_packet as usize);
        while let Some(Ok(message)) = socket.next().await {
            match message {
                Message::Binary(data) => reader.add(data),
                Message::Text(_) => return None, // not MQTT
                _ => continue,
            }
            loop {
                match reader.next() {
                    Ok(None) => break,
                    Ok(Some(Packet::Disconnect(answer))) => return Some(answer.code),
                    Ok(Some(packet)) => {
                        self.received(packet);
                        if self.state().unsent_answers > MAX_UNSENT_ANSWERS {
                            return None; // it sends, and does not read
                        }
                    }
                    Err(mqtt::Malformed) => return None,
                }
            }
        }
        None
    }

    /// Sends what waits. It does not end when it cannot: the reader hears of it too, and there may be something left to read.
    async fn write(&self, mut socket: impl SinkExt<Message> + Unpin) {
        loop {
            self.has_outgoing.notified().await;
            let (mut outgoing, mut timed) = {
                let mut state = self.state();
                state.unsent_answers = 0;
                (std::mem::take(&mut state.outgoing), std::mem::take(&mut state.timed))
            };
            let mut position = 0;
            while !outgoing.is_empty() {
                let mut frame = position..position + outgoing.len().min(MAX_FRAME);
                if timed.front().is_some_and(|packet| packet.start < frame.end) {
                    frame = self.change(|state| state.leave_out_late(frame, &mut timed));
                    outgoing.advance(frame.start - position);
                }
                position = frame.end;
                if frame.is_empty() {
                    continue;
                }
                let frame = outgoing.split_to(frame.len()).freeze();
                if socket.send(Message::Binary(frame)).await.is_err() {
                    return std::future::pending().await;
                }
            }
        }
    }

    /// Sends a ping well before the server would miss the client, and ends when the one before had no answer. A server that
    /// asks for no keep-alive gets none.
    async fn stay_alive(&self) {
        // The server may have a keep-alive of its own.
        self.accepted.notified().await;
        let wait = self.state().keep_alive * 3 / 4;
        if wait.is_zero() {
            return std::future::pending().await;
        }
        loop {
            sleep(wait).await;
            let answer = self.change(State::ping);
            if timeout(wait, answer).await.is_err() {
                return;
            }
        }
    }

    /// Once the connection was closed, gives what waits a moment to leave, the DISCONNECT last. The server ends the connection
    /// when it has read everything.
    async fn say_goodbye(&self) {
        self.closing.notified().await;
        if self.state().is_open {
            sleep(GOODBYE_TIMEOUT).await;
        }
    }

    fn received(&self, packet: Packet) {
        if let Packet::Publish { qos, packet_id, payload } = packet {
            self.change(|state| match qos {
                0 => {}
                1 => state.answer_with(|out| mqtt::put_puback(out, packet_id)),
                _ => state.answer_with(|out| mqtt::put_pubrec(out, packet_id)),
            });
            // At QoS 2 too, and not only once the server has released it: a server sends nothing twice on the same connection.
            if !self.state().is_closed {
                self.listener.received(payload);
            }
            return;
        }
        // An answer wakes its caller, which is not to happen under the lock.
        let answering = self.change(|state| -> Option<Box<dyn FnOnce()>> {
            match packet {
                Packet::Puback(id) | Packet::Pubcomp(id) => state.acknowledged(id),
                Packet::Pubrec(id, code) if code >= FIRST_REFUSAL => state.acknowledged(id),
                Packet::Pubrec(id, _) => state.answer_with(|out| mqtt::put_pubrel(out, id)),
                Packet::Pubrel(id) => state.answer_with(|out| mqtt::put_pubcomp(out, id)),
                Packet::Pingresp => {
                    let call = state.pings.pop_front()?;
                    return Some(Box::new(move || _ = call.send(())));
                }
                Packet::Suback(id, code) => {
                    let call = state.subscribing.remove(&id)?;
                    return Some(Box::new(move || _ = call.send(code)));
                }
                Packet::Connack(answer) => {
                    let call = state.opening.take()?;
                    state.connected(&answer);
                    self.accepted.notify_one();
                    return Some(Box::new(move || _ = call.send(answer)));
                }
                _ => {}
            }
            None
        });
        if let Some(answer) = answering {
            answer();
        }
    }
}

impl State {
    /// Adds an answer to a packet of the server to those the writer sends.
    fn answer_with(&mut self, write: impl FnOnce(&mut BytesMut)) {
        self.unsent_answers += 1;
        self.put(write);
    }

    /// Adds a packet to those the writer sends.
    fn put(&mut self, write: impl FnOnce(&mut BytesMut)) {
        if !self.is_closed {
            write(&mut self.outgoing);
        }
    }

    fn connected(&mut self, answer: &Answer) {
        if answer.code >= FIRST_REFUSAL || self.is_closed {
            return;
        }
        self.is_open = true;
        if let Some(maximum) = answer.receive_maximum {
            self.receive_maximum = maximum.into();
        }
        if let Some(seconds) = answer.server_keep_alive {
            self.keep_alive = Duration::from_secs(seconds.into());
        }
    }

    fn ping(&mut self) -> oneshot::Receiver<()> {
        let (call, answer) = oneshot::channel();
        if !self.is_closed {
            self.pings.push_back(call);
            self.put(mqtt::put_pingreq);
        }
        answer
    }

    fn acknowledged(&mut self, packet_id: u16) {
        self.unacknowledged.remove(&packet_id);
        if !self.is_closed && self.unacknowledged.len() < self.receive_maximum {
            if let Some(message) = self.waiting.pop_front() {
                self.publish(&message);
            }
        }
    }

    fn publish(&mut self, message: &WaitingMessage) {
        let packet_id = self.next_packet_id();
        self.unacknowledged.insert(packet_id);
        let start = self.outgoing.len();
        self.put(|out| mqtt::put_publish(out, &message.topic, &message.payload, message.qos, packet_id));
        if let Some(deadline) = message.deadline {
            self.timed.push_back(TimedPacket { start, end: self.outgoing.len(), packet_id, deadline });
        }
    }

    /// Looks at the messages that begin in the next frame, and returns the frame without the late ones. It ends before a late
    /// message, and a message that has begun is sent whole.
    fn leave_out_late(&mut self, mut frame: Range<usize>, timed: &mut VecDeque<TimedPacket>) -> Range<usize> {
        let now = self.clock.now();
        while let Some(packet) = timed.front().filter(|packet| packet.start < frame.end) {
            if now >= packet.deadline {
                if packet.start > frame.start {
                    frame.end = packet.start;
                    break;
                }
                // Its id and its place are free again.
                self.acknowledged(packet.packet_id);
                frame = packet.end..frame.end.max(packet.end);
            }
            timed.pop_front();
        }
        frame
    }

    fn next_packet_id(&mut self) -> u16 {
        loop {
            self.last_packet_id = self.last_packet_id.wrapping_add(1);
            let id = self.last_packet_id;
            if id != 0 && !self.unacknowledged.contains(&id) && !self.subscribing.contains_key(&id) {
                return id;
            }
        }
    }
}

impl Connection for MqttConnection {
    fn open<'a>(
        &'a self,
        username: &'a str,
        password: Option<&'a str>,
    ) -> BoxFuture<'a, Result<Accepted, ConnectError>> {
        Box::pin(async move {
            if password.is_some_and(|password| password.len() > MAX_STRING) {
                return Err(ConnectError::new("the token is too long for MQTT"));
            }
            let socket = self.address.connect().await?;
            let (call, answer) = oneshot::channel();
            let gone = self.change(|state| {
                state.opening = Some(call);
                let keep_alive = u16::try_from(KEEP_ALIVE.as_secs()).unwrap_or(u16::MAX);
                let max_packet = self.address.max_packet;
                state.put(|out| mqtt::put_connect(out, &self.client_id, username, password, keep_alive, max_packet));
                state.gone.take().filter(|_| !state.is_closed)
            });
            let (Some(gone), Some(this)) = (gone, self.this.upgrade()) else { return Err(ended()) };
            tokio::spawn(this.run(socket, gone));

            let answer = answer.await.map_err(|_| ended())?;
            if answer.code >= FIRST_REFUSAL {
                return Err(refusal("the server refused the connection", answer.code, answer.reason.as_deref()));
            }
            Ok(Accepted { properties: answer.user_properties, maximum_qos: answer.maximum_qos.unwrap_or(2) })
        })
    }

    fn subscribe<'a>(&'a self, topic: &'a str, qos: u8) -> BoxFuture<'a, Result<(), ConnectError>> {
        Box::pin(async move {
            let (call, answer) = oneshot::channel();
            self.change(|state| {
                if !state.is_closed {
                    let packet_id = state.next_packet_id();
                    state.subscribing.insert(packet_id, call);
                    state.put(|out| mqtt::put_subscribe(out, packet_id, topic, qos));
                }
            });
            match answer.await {
                Ok(code) if code < FIRST_REFUSAL => Ok(()),
                Ok(code) => Err(refusal("the server refused the subscription to the inbox", code, None)),
                Err(_) => Err(ended()),
            }
        })
    }

    fn publish(&self, topic: &str, payload: &Bytes, qos: u8, limit: usize, patience: Option<Duration>) -> bool {
        self.change(|state| {
            if state.unacknowledged.len() + state.waiting.len() >= limit {
                return false;
            }
            if state.is_closed {
                return true; // the client hears of it in a moment
            }
            let deadline = patience.map(|patience| state.clock.now() + patience);
            let message = WaitingMessage { topic: topic.to_owned(), payload: payload.clone(), qos, deadline };
            if state.unacknowledged.len() >= state.receive_maximum {
                state.waiting.push_back(message);
            } else {
                state.publish(&message);
            }
            true
        })
    }

    fn probe(&self) -> BoxFuture<'_, bool> {
        let answer = self.change(State::ping);
        Box::pin(async move { answer.await.is_ok() })
    }

    fn close(&self) {
        let mut state = self.state();
        if state.is_closed {
            return;
        }
        state.put(mqtt::put_disconnect);
        state.is_closed = true;
        state.gone = None; // there is no task to wait for when it was not started yet
        drop(state);
        self.let_go();
        self.has_outgoing.notify_one();
        self.closing.notify_one();
    }

    fn gone(&self) -> BoxFuture<'_, ()> {
        let mut gone = self.gone.clone();
        Box::pin(async move { while gone.changed().await.is_ok() {} })
    }
}

fn refusal(message: &str, code: u8, reason: Option<&str>) -> ConnectError {
    let mut error = ConnectError::new(format!("{message}: {}", mqtt::describe(code, reason)));
    error.reason_code = Some(code);
    error
}

fn ended() -> ConnectError {
    ConnectError::new("the connection ended")
}
