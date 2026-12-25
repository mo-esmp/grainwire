use std::sync::Arc;
use std::time::Duration;

use bytes::Bytes;
use tokio::sync::oneshot;

use crate::core::RoomId;
use crate::protocol::ReplyMessage;
use crate::{Data, Error, HistoryOptions, HistoryPage};

/// How many commands may wait for a reply at the same time, and how many pages of a room's history.
pub(crate) const MAX_PENDING: usize = 1000;
/// How long a leave waits for its reply.
pub(crate) const LEAVE_TIMEOUT: Duration = Duration::from_secs(5);
/// How long a sync waits for its answer.
pub(crate) const SYNC_TIMEOUT: Duration = Duration::from_secs(5);

/// How a request ended: with the reply, whatever its status, or with why there is none.
pub(crate) type Outcome = Result<ReplyMessage, Error>;

/// What a request is for, and so what happens when it is over.
pub(crate) enum Purpose {
    /// The app's join of a room.
    Join(RoomId),
    /// A join after a reconnect, or after one that failed.
    Rejoin(RoomId),
    Sync(RoomId),
    /// With who waits for it, if anyone does.
    Leave(Option<oneshot::Sender<()>>),
    Command(RoomId, oneshot::Sender<Result<Data, Error>>),
    Page(RoomId, PageCall),
}

impl Purpose {
    /// True for what the app sends to a room it has joined. It is held back while the room is not joined.
    pub(crate) fn is_command(&self) -> bool {
        matches!(self, Self::Command(..) | Self::Page(..))
    }

    pub(crate) fn is_join(&self) -> bool {
        matches!(self, Self::Join(_) | Self::Rejoin(_))
    }

    /// True when the app has stopped waiting for the answer.
    pub(crate) fn is_given_up(&self) -> bool {
        match self {
            Self::Command(_, answer) => answer.is_closed(),
            Self::Page(_, call) => call.answer.is_closed(),
            _ => false,
        }
    }
}

/// A call of the app that waits for a page of history.
pub(crate) struct PageCall {
    pub(crate) options: HistoryOptions,
    pub(crate) answer: oneshot::Sender<Result<HistoryPage, Error>>,
    /// For a page that goes on from where the one before it ended: how often the room had set that place anew when the page
    /// was asked for.
    pub(crate) continues: Option<u64>,
}

/// A request that waits for its reply.
pub(crate) struct PendingRequest {
    pub(crate) cmd: String,
    pub(crate) purpose: Purpose,
    /// The key of the room it is for.
    pub(crate) key: Arc<str>,
    pub(crate) topic: String,
    pub(crate) payload: Bytes,
    pub(crate) deadline: Duration,
    pub(crate) last_sent_at: Duration,
    /// True once the request was handed to a connection: the server may have it, whatever happened to that connection.
    pub(crate) may_have_arrived: bool,
    /// The number of the connection the request was last sent on. There is none when it was not sent, or when the gateway said
    /// that it did nothing with it: it is then to be sent as soon as its room is joined.
    pub(crate) sent_on: Option<u64>,
}
