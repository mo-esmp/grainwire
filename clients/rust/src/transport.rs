use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;

use bytes::Bytes;

use crate::error::ConnectError;

pub(crate) type BoxFuture<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

/// What the server said when it accepted a connection.
#[derive(Clone, Debug)]
pub(crate) struct Accepted {
    /// The user properties, in the server's order. One can come more than once.
    pub(crate) properties: Vec<(String, String)>,
    /// The highest `QoS` the server takes.
    pub(crate) maximum_qos: u8,
}

impl Accepted {
    /// The first property with that name.
    pub(crate) fn property(&self, name: &str) -> Option<&str> {
        self.properties.iter().find(|(other, _)| other == name).map(|(_, value)| value.as_str())
    }
}

/// What a connection tells the client. It never does so from within a call of the client.
pub(crate) trait Listener: Send + Sync {
    /// Called for one message after the other.
    fn received(&self, payload: Bytes);

    /// Called once when an open connection ends and the client did not close it, with the reason code of the server's
    /// DISCONNECT if it sent one.
    fn ended(&self, reason_code: Option<u8>);
}

/// Makes connections.
pub(crate) trait Transport: Send + Sync {
    /// A connection that is not open yet.
    fn connection(&self, listener: Box<dyn Listener>) -> Arc<dyn Connection>;
}

/// One connection to the server, used once. It is what the client needs of a transport: see `connection.rs` for the one there
/// is.
pub(crate) trait Connection: Send + Sync {
    /// Waits until the server has accepted the connection. It fails when that cannot be, and when `close` is called. Without a
    /// password none is sent.
    fn open<'a>(
        &'a self,
        username: &'a str,
        password: Option<&'a str>,
    ) -> BoxFuture<'a, Result<Accepted, ConnectError>>;

    /// Waits until the server has answered. It fails when the server refused, and when the connection ends.
    fn subscribe<'a>(&'a self, topic: &'a str, qos: u8) -> BoxFuture<'a, Result<(), ConnectError>>;

    /// Sends a message without waiting. It is false, and the message is not sent, when `limit` messages wait for the network
    /// or for the server's acknowledgement already. A message with a patience is left out when it takes longer than that until
    /// its turn comes.
    fn publish(&self, topic: &str, payload: &Bytes, qos: u8, limit: usize, patience: Option<Duration>) -> bool;

    /// Waits until the server has answered. It is false when the connection ends.
    fn probe(&self) -> BoxFuture<'_, bool>;

    /// Tells the server, and ends the connection. It does not wait, and can be called more than once.
    fn close(&self);

    /// Returns once a connection that was closed is gone. What was sent before has a moment to leave.
    fn gone(&self) -> BoxFuture<'_, ()>;
}
