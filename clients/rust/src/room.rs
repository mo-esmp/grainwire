use std::fmt;
use std::sync::Arc;

use serde::Serialize;
use tokio::sync::oneshot;

use crate::client::{Answer, Handle};
use crate::core::RoomId;
use crate::options::require_name;
use crate::protocol::encode;
use crate::{ClosedReason, Data, Error, HistoryOptions, HistoryPage, Member, Snapshot, Updates};

/// A room this client has joined: what the app does with it. What the room tells the app is in its [`Updates`].
///
/// A clone is the same room. The room is left when the last [`Room`] and [`Updates`] of it are dropped.
pub struct Room {
    client: Handle,
    id: RoomId,
    key: Arc<str>,
}

impl Room {
    /// For a room that has counted this handle already.
    pub(crate) fn new(client: Handle, id: RoomId, key: Arc<str>) -> Self {
        Self { client, id, key }
    }

    /// The room's type, as in `[RoomType("chess")]` on the server.
    #[must_use]
    pub fn room_type(&self) -> &str {
        self.key.split_once('/').map_or("", |(room_type, _)| room_type)
    }

    /// The room's id among the rooms of its type.
    #[must_use]
    pub fn id(&self) -> &str {
        self.key.split_once('/').map_or("", |(_, id)| id)
    }

    /// The state of the room as the client has it. The members and this player's own membership are kept up to date from
    /// presence events. The view is that of the latest snapshot: events are not applied to it, which is the app's job.
    #[must_use]
    pub fn snapshot(&self) -> Snapshot {
        self.with_snapshot(Snapshot::clone)
    }

    /// The members of the room.
    #[must_use]
    pub fn members(&self) -> Arc<[Member]> {
        self.with_snapshot(|snapshot| snapshot.members.clone())
    }

    /// This player's own membership.
    #[must_use]
    pub fn you(&self) -> Member {
        self.with_snapshot(|snapshot| snapshot.you.clone())
    }

    #[expect(clippy::indexing_slicing, reason = "a room is there as long as this handle of it is")]
    fn with_snapshot<T>(&self, read: impl FnOnce(&Snapshot) -> T) -> T {
        self.client.with(|core| read(&core.rooms[&self.id].snapshot))
    }

    /// Why the room ended for this client; none while it has not.
    #[must_use]
    pub fn closed_reason(&self) -> Option<ClosedReason> {
        self.client.with(|core| core.rooms.get(&self.id)?.closed_reason)
    }

    /// More updates of this room, for another part of the app. They start with a snapshot too.
    pub fn updates(&self) -> Updates {
        let reader = self.client.with(|core| core.add_reader(self.id));
        Updates::new(self.client.clone(), self.id, reader)
    }

    /// Sends a command, and returns once it has committed, with what its handler on the server returned. The data is anything
    /// serde can write as JSON; `&()` stands for none.
    ///
    /// The command is sent again with the same command id until its reply arrives, so it cannot run twice. When the future is
    /// dropped before it is done, the command may still be applied, but it is not sent again.
    ///
    /// # Errors
    ///
    /// [`Error::Rejected`] when the room refused the command, and [`Error::Room`] when it could not be processed. After
    /// [`Error::OutcomeUnknown`] (no reply arrived in [`Options::request_timeout`](crate::Options::request_timeout), or
    /// before the client was closed) it may still be applied. It was not sent after [`Error::NotConnected`],
    /// [`Error::NotSent`], [`Error::RoomClosed`] and [`Error::InvalidArgument`].
    pub async fn request<T: Serialize + ?Sized>(&self, name: &str, data: &T) -> Result<Data, Error> {
        let answer = {
            let data = encode_command(name, data)?;
            let (call, answer) = oneshot::channel();
            self.client.with(|core| core.command(self.id, name, data.as_deref(), call));
            Answer::new(&self.client, answer)
        };
        answer.wait().await
    }

    /// Sends a command without waiting for a reply.
    ///
    /// # Errors
    ///
    /// [`Error::NotConnected`] when there is no connection, or when there is a new one and the room has not been joined again on
    /// it yet. That can be so while the client is [`Connected`](crate::ClientState::Connected); a [`request`](Self::request)
    /// waits for the room instead. [`Error::NotSent`] when 1,000 messages wait for a slow connection already, or when the server
    /// does not take it, [`Error::RoomClosed`] when the room has ended, and [`Error::InvalidArgument`].
    pub fn send<T: Serialize + ?Sized>(&self, name: &str, data: &T) -> Result<(), Error> {
        let data = encode_command(name, data)?;
        self.client.with(|core| core.command_without_reply(self.id, name, data.as_deref()))
    }

    /// Reads a page of the events the room keeps (`keep: true` on the server), backwards. A page holds the kept events that were
    /// sent to this player, oldest first; they are returned, and are not among the updates.
    ///
    /// Without a position the pages follow one another: the first call returns the kept events just before the ones this room has
    /// given the app since it joined, and each further call the page before that, so nothing is returned twice. After a snapshot
    /// with [`history_gap`](Snapshot::history_gap) the calls start again just before the events that were replayed with it.
    ///
    /// # Errors
    ///
    /// Those of [`request`](Self::request).
    pub async fn history(&self, options: HistoryOptions) -> Result<HistoryPage, Error> {
        history(&self.client, self.id, options).await
    }

    /// Checks this room against the server now, instead of waiting for the next automatic check.
    ///
    /// # Errors
    ///
    /// [`Error::NotConnected`] and [`Error::RoomClosed`].
    pub async fn sync(&self) -> Result<(), Error> {
        sync(&self.client, self.id).await
    }

    /// Stops following the room on this connection. The player stays a member until the server's grace period ends. The room is
    /// over for this client at once, and what is waited for is only the server's answer.
    pub async fn leave(&self) {
        let (call, answer) = oneshot::channel();
        self.client.with(|core| core.leave(self.id, Some(call)));
        let _ = answer.await;
    }
}

pub(crate) async fn history(client: &Handle, id: RoomId, options: HistoryOptions) -> Result<HistoryPage, Error> {
    options.check()?;
    let (call, answer) = oneshot::channel();
    client.with(|core| core.history(id, options, call));
    Answer::new(client, answer).wait().await
}

pub(crate) async fn sync(client: &Handle, id: RoomId) -> Result<(), Error> {
    let (call, answer) = oneshot::channel();
    client.with(|core| core.sync_now(id, call))?;
    Answer::new(client, answer).wait().await
}

fn encode_command<T: Serialize + ?Sized>(
    name: &str,
    data: &T,
) -> Result<Option<Box<serde_json::value::RawValue>>, Error> {
    require_name("the name of a command", name)?;
    encode(&format!("the data of {name}"), data)
}

impl Clone for Room {
    fn clone(&self) -> Self {
        self.client.with(|core| core.add_handle(self.id));
        Self::new(self.client.clone(), self.id, self.key.clone())
    }
}

impl Drop for Room {
    fn drop(&mut self) {
        self.client.with(|core| core.release(self.id));
    }
}

impl fmt::Debug for Room {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_tuple("Room").field(&self.key).finish()
    }
}
