use std::error::Error as StdError;
use std::fmt;
use std::ops::RangeInclusive;
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;

use serde::Serialize;
use serde_json::value::RawValue;

use crate::Error;
use crate::mqtt::MAX_STRING;
use crate::protocol::encode;

/// Well within the 10 minutes a server remembers a command id for. A command that is sent again later than that would run a
/// second time.
const LONGEST_REQUEST: Duration = Duration::from_secs(5 * 60);

/// A year stands for any longer wait.
const LONGEST_WAIT: Duration = Duration::from_secs(365 * 24 * 60 * 60);

/// A server refuses a client that takes less, and there is no larger packet in MQTT.
const INCOMING_MESSAGE_BYTES: RangeInclusive<u32> = 4096..=268_435_460;

type BoxError = Box<dyn StdError + Send + Sync>;
type TokenFuture = Pin<Box<dyn Future<Output = Result<String, BoxError>> + Send>>;

#[derive(Clone)]
pub(crate) enum Token {
    None,
    Fixed(String),
    Provider(Arc<dyn Fn() -> TokenFuture + Send + Sync>),
}

/// The options of [`Client::connect`](crate::Client::connect).
///
/// ```
/// # use std::time::Duration;
/// # use grainwire::Options;
/// let options = Options::new().token("alice").connect_timeout(Duration::from_secs(5));
/// ```
#[derive(Clone)]
#[must_use]
pub struct Options {
    pub(crate) token: Token,
    pub(crate) username: String,
    /// A new one for each client until the app names one (see `checked`).
    pub(crate) client_id: Option<String>,
    pub(crate) root_certificates: Vec<Vec<u8>>,
    pub(crate) sync_interval: Duration,
    pub(crate) gap_wait: Duration,
    pub(crate) request_timeout: Duration,
    pub(crate) retry_interval: Duration,
    pub(crate) reconnect_delay: Duration,
    pub(crate) max_reconnect_delay: Duration,
    pub(crate) connect_timeout: Duration,
    pub(crate) command_qos: u8,
    pub(crate) inbox_qos: u8,
    pub(crate) max_pending_updates: usize,
    pub(crate) max_incoming_message_bytes: u32,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            token: Token::None,
            username: "token".to_owned(),
            client_id: None,
            root_certificates: Vec::new(),
            sync_interval: Duration::from_secs(15),
            gap_wait: Duration::from_millis(250),
            request_timeout: Duration::from_secs(15),
            retry_interval: Duration::from_secs(3),
            reconnect_delay: Duration::from_millis(500),
            max_reconnect_delay: Duration::from_secs(15),
            connect_timeout: Duration::from_secs(10),
            command_qos: 1,
            inbox_qos: 0,
            max_pending_updates: 1000,
            max_incoming_message_bytes: 1 << 20,
        }
    }
}

impl Options {
    /// The default options: no token, and a random client id.
    pub fn new() -> Self {
        Self::default()
    }

    /// The access token, one that does not expire. The client sends no password without a token.
    pub fn token(mut self, token: impl Into<String>) -> Self {
        self.token = Token::Fixed(token.into());
        self
    }

    /// Gets the access token. It is called for every attempt to connect, so that each one has a token that is still valid. An
    /// error fails the first connection, and makes a later one try again. Its future is dropped when the attempt is given up.
    ///
    /// ```
    /// # use grainwire::Options;
    /// # async fn fetch_token() -> Result<String, std::io::Error> { Ok(String::new()) }
    /// let options = Options::new().token_provider(|| async { fetch_token().await });
    /// ```
    pub fn token_provider<F, Fut, E>(mut self, provider: F) -> Self
    where
        F: Fn() -> Fut + Send + Sync + 'static,
        Fut: Future<Output = Result<String, E>> + Send + 'static,
        E: Into<BoxError>,
    {
        self.token = Token::Provider(Arc::new(move || {
            let token = provider();
            Box::pin(async move { token.await.map_err(Into::into) })
        }));
        self
    }

    /// The MQTT user name: `token` by default. What it means is up to the server's authenticator.
    pub fn username(mut self, username: impl Into<String>) -> Self {
        self.username = username.into();
        self
    }

    /// The MQTT client id; a random one by default.
    pub fn client_id(mut self, client_id: impl Into<String>) -> Self {
        self.client_id = Some(client_id.into());
        self
    }

    /// Trusts the certificates in this PEM text for a `wss://` address, besides those the system trusts.
    pub fn root_certificates(mut self, pem: impl Into<Vec<u8>>) -> Self {
        self.root_certificates.push(pem.into());
        self
    }

    /// How long a room may be silent before it is checked against the server: 15 s by default.
    pub fn sync_interval(mut self, interval: Duration) -> Self {
        self.sync_interval = interval;
        self
    }

    /// How long to wait for a missing event before asking for a snapshot: 250 ms by default.
    pub fn gap_wait(mut self, wait: Duration) -> Self {
        self.gap_wait = wait;
        self
    }

    /// How long a request waits for a reply before it fails with [`Error::OutcomeUnknown`]: 15 s by default, 5 minutes
    /// at most. It is sent again until then, and the server remembers a command for 10 minutes only.
    pub fn request_timeout(mut self, timeout: Duration) -> Self {
        self.request_timeout = timeout;
        self
    }

    /// How often a request without a reply is sent again, with the same command id: 3 s by default.
    pub fn retry_interval(mut self, interval: Duration) -> Self {
        self.retry_interval = interval;
        self
    }

    /// The wait before the first try to reconnect: 500 ms by default. It doubles with every try, up to
    /// [`max_reconnect_delay`](Self::max_reconnect_delay), and starts again once a connection has lasted that long, or when
    /// the server closed it because its token expired.
    pub fn reconnect_delay(mut self, delay: Duration) -> Self {
        self.reconnect_delay = delay;
        self
    }

    /// The longest wait between two tries to reconnect: 15 s by default.
    pub fn max_reconnect_delay(mut self, delay: Duration) -> Self {
        self.max_reconnect_delay = delay;
        self
    }

    /// How long one attempt to connect may take, the token included: 10 s by default.
    pub fn connect_timeout(mut self, timeout: Duration) -> Self {
        self.connect_timeout = timeout;
        self
    }

    /// The MQTT quality of service requests are published with: 1, the default, or 2. A level holds inside one connection
    /// only: a higher one costs more packets and adds no guarantee across reconnects, which come from command ids and
    /// sequence numbers.
    pub fn command_qos(mut self, qos: u8) -> Self {
        self.command_qos = qos;
        self
    }

    /// The highest MQTT quality of service the server may deliver at: 0, the default, to 2. See
    /// [`command_qos`](Self::command_qos).
    pub fn inbox_qos(mut self, qos: u8) -> Self {
        self.inbox_qos = qos;
        self
    }

    /// How many updates may wait in each [`Updates`](crate::Updates): 1,000 by default. Once this many wait, the room skips
    /// ahead: it gives the app no updates until the app has caught up, and then carries on from a fresh snapshot, as after a
    /// reconnect. Events the room keeps are not lost: they are replayed before that snapshot.
    pub fn max_pending_updates(mut self, updates: usize) -> Self {
        self.max_pending_updates = updates;
        self
    }

    /// The largest MQTT packet the client accepts, which bounds the largest snapshot, event or reply: 1 MiB by default, from
    /// 4,096 to 268,435,460 bytes. The server is told the limit. A larger packet ends the connection, and the client reconnects
    /// as after any other loss. The updates that wait in each [`Updates`](crate::Updates) have 16 times as many bytes at most,
    /// and so have the events of a room that wait for a missing one.
    pub fn max_incoming_message_bytes(mut self, bytes: u32) -> Self {
        self.max_incoming_message_bytes = bytes;
        self
    }

    /// How many bytes may wait for the app in each [`Updates`](crate::Updates), and in each room for a missing event: a few of
    /// the largest messages, so that one of them never fills it alone.
    pub(crate) fn max_waiting_bytes(&self) -> u64 {
        16 * u64::from(self.max_incoming_message_bytes)
    }

    /// The options, or which of them the client does not take.
    pub(crate) fn checked(mut self) -> Result<Self, Error> {
        let refused = |message: String| Err(Error::InvalidArgument { message });
        for (name, value) in [
            ("sync_interval", &mut self.sync_interval),
            ("gap_wait", &mut self.gap_wait),
            ("request_timeout", &mut self.request_timeout),
            ("retry_interval", &mut self.retry_interval),
            ("reconnect_delay", &mut self.reconnect_delay),
            ("max_reconnect_delay", &mut self.max_reconnect_delay),
            ("connect_timeout", &mut self.connect_timeout),
        ] {
            if *value < Duration::from_millis(1) {
                return refused(format!("{name} must be a millisecond or more, not {value:?}"));
            }
            *value = (*value).min(LONGEST_WAIT);
        }
        if self.request_timeout > LONGEST_REQUEST {
            return refused(format!("request_timeout must be 5 minutes or less, not {:?}", self.request_timeout));
        }
        if !(1..=2).contains(&self.command_qos) {
            return refused(format!("command_qos must be 1 or 2, not {}", self.command_qos));
        }
        if self.inbox_qos > 2 {
            return refused(format!("inbox_qos must be 0, 1 or 2, not {}", self.inbox_qos));
        }
        if self.max_pending_updates == 0 {
            return refused("max_pending_updates must be positive".to_owned());
        }
        if !INCOMING_MESSAGE_BYTES.contains(&self.max_incoming_message_bytes) {
            let (least, most) = INCOMING_MESSAGE_BYTES.into_inner();
            let given = self.max_incoming_message_bytes;
            return refused(format!("max_incoming_message_bytes must be {least} to {most}, not {given}"));
        }
        let client_id = self.client_id.get_or_insert_with(new_id);
        if client_id.is_empty() || client_id.len() > MAX_STRING || self.username.len() > MAX_STRING {
            return refused(format!("client_id must be 1 to {MAX_STRING} bytes, and username {MAX_STRING} at most"));
        }
        Ok(self)
    }

    /// The client id of options that were [`checked`](Self::checked).
    pub(crate) fn chosen_id(&self) -> &str {
        self.client_id.as_deref().unwrap_or_default()
    }
}

/// Leaves out the token.
impl fmt::Debug for Options {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Options")
            .field("username", &self.username)
            .field("client_id", &self.client_id)
            .field("sync_interval", &self.sync_interval)
            .field("gap_wait", &self.gap_wait)
            .field("request_timeout", &self.request_timeout)
            .field("retry_interval", &self.retry_interval)
            .field("reconnect_delay", &self.reconnect_delay)
            .field("max_reconnect_delay", &self.max_reconnect_delay)
            .field("connect_timeout", &self.connect_timeout)
            .field("command_qos", &self.command_qos)
            .field("inbox_qos", &self.inbox_qos)
            .field("max_pending_updates", &self.max_pending_updates)
            .field("max_incoming_message_bytes", &self.max_incoming_message_bytes)
            .finish_non_exhaustive()
    }
}

/// The options of [`Client::join`](crate::Client::join).
#[derive(Clone, Debug, Default)]
#[must_use]
pub struct JoinOptions {
    pub(crate) create: bool,
    pub(crate) settings: Option<Box<RawValue>>,
    pub(crate) data: Option<Box<RawValue>>,
    /// Why the settings or the data could not be written.
    pub(crate) error: Option<Error>,
}

impl JoinOptions {
    /// The default options: the room is not created, and no data is sent.
    pub fn new() -> Self {
        Self::default()
    }

    /// Whether to create the room when it does not exist.
    pub fn create(mut self, create: bool) -> Self {
        self.create = create;
        self
    }

    /// The room's settings, used only when the room is created.
    pub fn settings<T: Serialize + ?Sized>(mut self, settings: &T) -> Self {
        self.settings = self.encoded("the settings of the room", settings);
        self
    }

    /// What the app sends with the join, such as a role or an invite code. It is sent again when the client joins again after a
    /// reconnect.
    pub fn data<T: Serialize + ?Sized>(mut self, data: &T) -> Self {
        self.data = self.encoded("the data of the join", data);
        self
    }

    fn encoded<T: Serialize + ?Sized>(&mut self, what: &str, value: &T) -> Option<Box<RawValue>> {
        encode(what, value).unwrap_or_else(|error| {
            self.error = Some(error);
            None
        })
    }
}

/// The options of [`Room::history`](crate::Room::history).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[must_use]
pub struct HistoryOptions {
    pub(crate) limit: Option<u8>,
    pub(crate) before: Option<u64>,
}

impl HistoryOptions {
    /// The default options: the next page, of the server's own length.
    pub fn new() -> Self {
        Self::default()
    }

    /// The most events to return, 1 to 100. The server returns 50 without it, and fewer when their payloads are large.
    pub fn limit(mut self, limit: u8) -> Self {
        self.limit = Some(limit);
        self
    }

    /// Asks for the page that ends before this history position. Without it the pages follow one another.
    pub fn before(mut self, position: u64) -> Self {
        self.before = Some(position);
        self
    }

    pub(crate) fn check(self) -> Result<(), Error> {
        let refused = |message: String| Err(Error::InvalidArgument { message });
        match self {
            Self { limit: Some(limit), .. } if !(1..=100).contains(&limit) => {
                refused(format!("the limit of a page must be 1 to 100, not {limit}"))
            }
            Self { before: Some(0), .. } => refused("the position to read before must be positive".to_owned()),
            _ => Ok(()),
        }
    }
}

/// 32 random hexadecimal digits.
pub(crate) fn new_id() -> String {
    format!("{:032x}", random())
}

/// Panics when the system has no random numbers to give, which does not happen on a system that works.
fn random() -> u128 {
    let mut bytes = [0; 16];
    getrandom::fill(&mut bytes).expect("the system gives random numbers");
    u128::from_ne_bytes(bytes)
}

/// A number from 0 up to 1.
#[expect(clippy::cast_precision_loss, reason = "it need not be exact")]
pub(crate) fn random_fraction() -> f64 {
    (random() >> 64) as f64 / u64::MAX as f64
}

/// Checks a room's type or id, or the name of a command. They follow the same rule as in the other clients; the server would
/// refuse anything else.
pub(crate) fn require_name(kind: &str, name: &str) -> Result<(), Error> {
    let is_allowed = |c: u8| c.is_ascii_alphanumeric() || b"_.~-".contains(&c);
    if (1..=128).contains(&name.len()) && name.bytes().all(is_allowed) {
        return Ok(());
    }
    Err(Error::InvalidArgument {
        message: format!("{kind} must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-', not {name:?}"),
    })
}
