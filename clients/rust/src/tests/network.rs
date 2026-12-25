//! What lies between a client and a server in the tests of the connection: a network that can go silent, stand still, be cut or
//! speak TLS, and a server that a test scripts, packet by packet.

use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

use bytes::{Buf, BufMut, BytesMut};
use futures_util::{SinkExt, StreamExt};
use rcgen::{CertifiedKey, generate_simple_self_signed};
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, split};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{Notify, watch};
use tokio::task::JoinHandle;
use tokio::time::timeout;
use tokio_rustls::TlsAcceptor;
use tokio_rustls::rustls::ServerConfig;
use tokio_rustls::rustls::pki_types::PrivateKeyDer;
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::tungstenite::handshake::server::{ErrorResponse, Request, Response};
use tokio_tungstenite::tungstenite::http::HeaderValue;
use tokio_tungstenite::{WebSocketStream, accept_hdr_async};

use super::host::host;

/// A network between the client and the test server.
pub(super) struct Network {
    pub(super) port: u16,
    state: Arc<Mutex<State>>,
    stands: watch::Sender<bool>,
    cut: Arc<Notify>,
    /// What the server sends beside what it sends, on the newest connection.
    to_client: Arc<Mutex<Vec<u8>>>,
    has_more: Arc<Notify>,
}

#[derive(Default)]
struct State {
    /// Connections made so far, and how many of them the client has closed.
    opened: usize,
    closed: usize,
    /// Those up to this number pass nothing on.
    silent: usize,
    /// What the client sent on the newest connection.
    sent: Vec<u8>,
}

/// A certificate for a host name, and the same as PEM.
pub(super) struct Certificate {
    acceptor: TlsAcceptor,
    pub(super) pem: String,
}

impl Certificate {
    pub(super) fn new(host: &str) -> Self {
        let CertifiedKey { cert, signing_key } = generate_simple_self_signed([host.to_owned()]).unwrap();
        let key = PrivateKeyDer::try_from(signing_key.serialize_der()).unwrap();
        let config =
            ServerConfig::builder_with_provider(Arc::new(tokio_rustls::rustls::crypto::aws_lc_rs::default_provider()))
                .with_safe_default_protocol_versions()
                .unwrap()
                .with_no_client_auth()
                .with_single_cert(vec![cert.der().clone()], key)
                .unwrap();
        Self { acceptor: TlsAcceptor::from(Arc::new(config)), pem: cert.pem() }
    }
}

impl Network {
    pub(super) async fn new(certificate: Option<&Certificate>) -> Self {
        let server = host().await.port;
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let network = Self {
            port: listener.local_addr().unwrap().port(),
            state: Arc::default(),
            stands: watch::Sender::new(false),
            cut: Arc::default(),
            to_client: Arc::default(),
            has_more: Arc::default(),
        };
        let acceptor = certificate.map(|certificate| certificate.acceptor.clone());
        let (state, stands, cut) = (network.state.clone(), network.stands.subscribe(), network.cut.clone());
        let (to_client, has_more) = (network.to_client.clone(), network.has_more.clone());
        tokio::spawn(async move {
            while let Ok((client, _)) = listener.accept().await {
                let server = TcpStream::connect(("127.0.0.1", server)).await.unwrap();
                let number = {
                    let mut state = state.lock().unwrap();
                    state.opened += 1;
                    state.sent.clear();
                    state.opened
                };
                let line = Line {
                    number,
                    state: state.clone(),
                    stands: stands.clone(),
                    to_client: to_client.clone(),
                    has_more: has_more.clone(),
                };
                let (cut, acceptor) = (cut.clone(), acceptor.clone());
                tokio::spawn(async move {
                    let run = async {
                        match acceptor {
                            None => line.run(client, server).await,
                            Some(acceptor) => {
                                if let Ok(client) = acceptor.accept(client).await {
                                    line.run(client, server).await;
                                }
                            }
                        }
                    };
                    tokio::select! {
                        () = run => {}
                        () = cut.notified() => {}
                    }
                });
            }
        });
        network
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap()
    }

    pub(super) fn url(&self) -> String {
        format!("ws://127.0.0.1:{}/mqtt", self.port)
    }

    /// How many connections were made.
    pub(super) fn opened(&self) -> usize {
        self.state().opened
    }

    /// How many of them the client has closed.
    pub(super) fn closed(&self) -> usize {
        self.state().closed
    }

    /// Has the connections that are there pass nothing on any more, and nobody is told. New ones work.
    pub(super) fn lose_connections(&self) {
        let mut state = self.state();
        state.silent = state.opened;
    }

    /// Ends every connection, and nobody says why.
    pub(super) fn cut(&self) {
        self.cut.notify_waiters();
    }

    /// Has nothing pass until [`go_on`](Self::go_on). What the client sends fills the buffers on the way.
    pub(super) fn stand_still(&self) {
        self.stands.send_replace(true);
    }

    pub(super) fn go_on(&self) {
        self.stands.send_replace(false);
    }

    /// Puts something into what the server sends.
    pub(super) fn send_to_client(&self, data: &[u8]) {
        self.to_client.lock().unwrap().extend_from_slice(data);
        self.has_more.notify_one();
    }

    /// The WebSocket frames that the client sent on the newest connection: the first byte of each, and the payload.
    pub(super) fn frames(&self) -> Vec<(u8, Vec<u8>)> {
        let sent = self.state().sent.clone();
        let start = sent.windows(4).position(|end| end == b"\r\n\r\n").expect("the handshake is over") + 4;
        let mut data = &sent[start..];
        let mut frames = Vec::new();
        while data.has_remaining() {
            let (first, second) = (data.get_u8(), data.get_u8());
            assert!(second >= 128, "a client masks what it sends");
            let size = match second & 127 {
                126 => data.get_u16().into(),
                127 => data.get_u64().try_into().unwrap(),
                size => usize::from(size),
            };
            let mask = data.copy_to_bytes(4);
            let payload = data.copy_to_bytes(size);
            frames.push((first, payload.iter().zip(mask.iter().cycle()).map(|(byte, mask)| byte ^ mask).collect()));
        }
        frames
    }
}

/// One connection through the network.
struct Line {
    number: usize,
    state: Arc<Mutex<State>>,
    stands: watch::Receiver<bool>,
    to_client: Arc<Mutex<Vec<u8>>>,
    has_more: Arc<Notify>,
}

impl Line {
    async fn run(&self, client: impl AsyncRead + AsyncWrite, server: TcpStream) {
        let (from_client, to_client) = split(client);
        let (from_server, to_server) = split(server);
        tokio::join!(self.pass(from_client, to_server, true), self.pass(from_server, to_client, false));
    }

    async fn pass(&self, mut from: impl AsyncRead + Unpin, mut to: impl AsyncWrite + Unpin, is_of_client: bool) {
        let mut stands = self.stands.clone();
        let mut data = vec![0; 65_536];
        loop {
            let size = tokio::select! {
                size = from.read(&mut data) => size.unwrap_or(0),
                () = self.has_more.notified(), if !is_of_client => {
                    let more = std::mem::take(&mut *self.to_client.lock().unwrap());
                    to.write_all(&more).await.unwrap();
                    continue;
                }
            };
            if size == 0 {
                break;
            }
            if stands.wait_for(|stands| !stands).await.is_err() {
                return; // the test is over
            }
            let is_silent = {
                let mut state = self.state.lock().unwrap();
                let is_silent = self.number <= state.silent;
                if is_of_client && self.number == state.opened && !is_silent {
                    state.sent.extend_from_slice(&data[..size]);
                }
                is_silent
            };
            if !is_silent {
                let _ = to.write_all(&data[..size]).await;
            }
        }
        let _ = to.shutdown().await;
        if is_of_client {
            self.state.lock().unwrap().closed += 1;
        }
    }
}

/// A connection to a server that the test scripts.
pub(super) struct Server {
    socket: WebSocketStream<TcpStream>,
    rest: BytesMut,
}

/// A packet the client sent: its first byte, and what comes after its size.
#[derive(Debug)]
pub(super) struct Sent {
    pub(super) first: u8,
    pub(super) body: Vec<u8>,
}

/// The server's script, which runs beside the test.
pub(super) struct Script(JoinHandle<()>);

impl Script {
    /// Waits until the server has done all that the script says.
    pub(super) async fn finished(self) {
        timeout(Duration::from_secs(5), self.0).await.expect("the server waits for more").unwrap();
    }
}

/// Starts a server that does what the script says with the one connection it takes, and then ends that.
pub(super) async fn scripted<F>(script: impl FnOnce(Server) -> F + Send + 'static) -> (String, Script)
where
    F: Future<Output = ()> + Send + 'static,
{
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("ws://127.0.0.1:{}/mqtt", listener.local_addr().unwrap().port());
    let task = tokio::spawn(async move {
        let (stream, _) = listener.accept().await.unwrap();
        let accept = |request: &Request, mut response: Response| -> Result<Response, ErrorResponse> {
            assert_eq!(request.headers()["Sec-WebSocket-Protocol"], "mqtt");
            response.headers_mut().insert("Sec-WebSocket-Protocol", HeaderValue::from_static("mqtt"));
            Ok(response)
        };
        let socket = accept_hdr_async(stream, accept).await.unwrap();
        script(Server { socket, rest: BytesMut::new() }).await;
    });
    (url, Script(task))
}

impl Server {
    /// The packet the client sends next, or none when the connection ends first. A client that sends nothing for too long fails
    /// the script, and its connection ends with that, so that nothing in the test goes on waiting for the server.
    pub(super) async fn next(&mut self) -> Option<Sent> {
        loop {
            if let Some(sent) = self.cut_next() {
                return Some(sent);
            }
            let next = timeout(Duration::from_secs(10), self.socket.next()).await;
            match next.expect("the client sent nothing for 10 s")? {
                Ok(Message::Binary(data)) => self.rest.extend_from_slice(&data),
                Ok(_) => {}
                Err(_) => return None,
            }
        }
    }

    fn cut_next(&mut self) -> Option<Sent> {
        let mut data = &self.rest[..];
        let first = data.try_get_u8().ok()?;
        let mut size = 0;
        for shift in (0..).step_by(7) {
            let byte = data.try_get_u8().ok()?;
            size |= usize::from(byte & 127) << shift;
            if byte < 128 {
                break;
            }
        }
        let start = self.rest.len() - data.len();
        if data.len() < size {
            return None;
        }
        self.rest.advance(start);
        Some(Sent { first, body: self.rest.split_to(size).to_vec() })
    }

    /// What the next packet holds, which must be one with this first byte.
    pub(super) async fn expect(&mut self, first: u8) -> Vec<u8> {
        let sent = self.next().await.expect("the client ended the connection");
        assert_eq!(sent.first, first, "{:?}", &sent.body[..sent.body.len().min(100)]);
        sent.body
    }

    /// The packet id and the payload of the next message, which must be at this `QoS`.
    pub(super) async fn expect_message(&mut self, qos: u8) -> ([u8; 2], Vec<u8>) {
        let body = self.expect(0x30 | qos << 1).await;
        assert_eq!(body[..3], [0, 1, b't']);
        assert_eq!(body[5], 0, "no properties");
        ([body[3], body[4]], body[6..].to_vec())
    }

    pub(super) async fn send(&mut self, data: &[u8]) {
        // A client that is gone already is what some tests are about.
        let _ = self.socket.send(Message::Binary(data.to_vec().into())).await;
    }

    pub(super) async fn send_text(&mut self, data: &str) {
        let _ = self.socket.send(Message::Text(data.into())).await;
    }

    /// Answers the client's first packet, with these properties.
    pub(super) async fn accept(&mut self, properties: &[u8]) {
        self.expect(0x10).await;
        self.send(&connack(0, properties)).await;
    }

    pub(super) async fn until_closed(&mut self) {
        while self.next().await.is_some() {}
    }
}

pub(super) fn connack(code: u8, properties: &[u8]) -> Vec<u8> {
    let size = u8::try_from(properties.len()).unwrap();
    let mut packet = vec![0x20, size + 3, 0, code, size];
    packet.put_slice(properties);
    packet
}
