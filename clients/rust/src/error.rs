use std::error::Error as StdError;
use std::fmt;
use std::sync::Arc;

use crate::ClosedReason;

/// Why a call failed.
#[derive(Clone, Debug)]
#[non_exhaustive]
pub enum Error {
    /// The room refused the command. Nothing changed.
    Rejected {
        /// Names the refusal, for the app's code.
        code: String,
        /// The room's words for it, when it gave any.
        reason: Option<String>,
    },
    /// The request could not be processed. Nothing changed.
    Room {
        /// What went wrong, such as `room-not-found` or `handler-error`.
        code: String,
        /// More about it, when the server gave any.
        reason: Option<String>,
    },
    /// No reply arrived in time, or before the client was closed. The command may or may not have been applied: this is not a
    /// rejection. The room's next snapshot or events will show what happened.
    OutcomeUnknown {
        /// The id of the command, which the server's logs name.
        command_id: String,
    },
    /// Nothing was sent: there is no connection right now, the client was closed, or, for
    /// [`Room::send`](crate::Room::send), the room has not been joined again yet after a reconnect.
    NotConnected,
    /// Nothing was sent, and trying again would not help at once: too much waits already, or the server does not take
    /// messages at the quality of service that [`Options::command_qos`](crate::Options::command_qos) asks for.
    NotSent {
        /// Which of them it is.
        message: String,
    },
    /// The room is closed for this client.
    RoomClosed {
        /// Why it closed.
        reason: ClosedReason,
    },
    /// The connection could not be made: the server refused it, did not answer, or speaks another version of the protocol.
    Connect(ConnectError),
    /// An argument is not one the client takes, or cannot be written as JSON. Nothing was sent.
    InvalidArgument {
        /// What is wrong with it.
        message: String,
    },
    /// Data from the server does not fit the type it was read into.
    Decode {
        /// What does not fit.
        message: String,
    },
}

/// Why a connection could not be made.
#[derive(Clone, Debug)]
pub struct ConnectError {
    pub(crate) message: String,
    pub(crate) reason_code: Option<u8>,
    pub(crate) source: Option<Arc<dyn StdError + Send + Sync>>,
}

impl ConnectError {
    pub(crate) fn new(message: impl Into<String>) -> Self {
        Self { message: message.into(), reason_code: None, source: None }
    }

    pub(crate) fn caused_by(mut self, source: impl Into<Box<dyn StdError + Send + Sync>>) -> Self {
        self.source = Some(source.into().into());
        self
    }

    /// The MQTT reason code of a refusal by the server; none when it was not the server that refused.
    #[must_use]
    pub fn reason_code(&self) -> Option<u8> {
        self.reason_code
    }
}

impl fmt::Display for ConnectError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.message)?;
        match &self.source {
            Some(source) => write!(f, ": {source}"),
            None => Ok(()),
        }
    }
}

impl StdError for ConnectError {
    fn source(&self) -> Option<&(dyn StdError + 'static)> {
        self.source.as_deref().map(|source| source as _)
    }
}

impl From<ConnectError> for Error {
    fn from(error: ConnectError) -> Self {
        Self::Connect(error)
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let describe = |f: &mut fmt::Formatter<'_>, what: &str, code: &str, reason: &Option<String>| match reason {
            Some(reason) => write!(f, "{what}: {reason} ({code})"),
            None => write!(f, "{what}: {code}"),
        };
        match self {
            Self::Rejected { code, reason } => describe(f, "the room refused", code, reason),
            Self::Room { code, reason } => describe(f, "the request could not be processed", code, reason),
            Self::OutcomeUnknown { .. } => f.write_str("the outcome is unknown: no reply arrived"),
            Self::NotConnected => f.write_str("not sent: the client or the room is not connected"),
            Self::NotSent { message } => write!(f, "not sent: {message}"),
            Self::RoomClosed { reason } => write!(f, "the room is closed ({reason})"),
            Self::Connect(error) => write!(f, "the connection could not be made: {error}"),
            Self::InvalidArgument { message } => f.write_str(message),
            Self::Decode { message } => write!(f, "the data does not fit the type: {message}"),
        }
    }
}

impl StdError for Error {
    fn source(&self) -> Option<&(dyn StdError + 'static)> {
        match self {
            Self::Connect(error) => error.source(),
            _ => None,
        }
    }
}
