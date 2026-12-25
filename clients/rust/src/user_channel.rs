use std::fmt;

use tokio::sync::oneshot;

use crate::client::{Answer, Handle};
use crate::room::{history, sync};
use crate::{Error, HistoryOptions, HistoryPage, Updates};

/// This user's channel: notices the server sends the user outside any room (`IRoomCommands.SendToUserAsync` on the server), such
/// as an invite or a message in a chat the user does not have open. Every connection of the user that has the channel open gets
/// them, in order, each once. Get it from [`Client::user`](crate::Client::user); there is nothing to join or leave.
///
/// The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new client gets
/// the notices the server still keeps for the user, and a client that comes back gets those kept since it left, marked as
/// replayed, before newer ones. One catch-up carries at most 100 notices; [`history_gap`](crate::Snapshot::history_gap) then says
/// so, and [`history`](Self::history) reads older ones. The channel never closes for the client: if the server loses it, the
/// client joins again.
#[derive(Clone)]
pub struct UserChannel {
    client: Handle,
}

impl UserChannel {
    pub(crate) fn new(client: Handle) -> Self {
        Self { client }
    }

    /// The notices, and a snapshot without a view each time the client has caught up: after joining, after a reconnect, and
    /// whenever it had to.
    ///
    /// The first call for a client gets everything since it connected, the notices of the first join included. Others start with
    /// a snapshot.
    pub fn updates(&self) -> Updates {
        let (id, reader) = self.client.with(|core| (core.user_room, core.add_user_reader()));
        Updates::new(self.client.clone(), id, reader)
    }

    /// Reads a page of the notices the server kept for this user (`keep: true`), backwards, oldest first in the page. They are
    /// returned, and are not among the updates. See [`Room::history`](crate::Room::history). It waits for the channel's first
    /// snapshot: pages without a position continue from where it starts.
    ///
    /// # Errors
    ///
    /// Those of [`Room::history`](crate::Room::history). It fails with [`Error::NotConnected`] also when the server of the current
    /// connection does not offer the channel.
    pub async fn history(&self, options: HistoryOptions) -> Result<HistoryPage, Error> {
        options.check()?;
        let (call, answer) = oneshot::channel();
        self.client.with(|core| core.wait_for_user_channel(call));
        Answer::new(&self.client, answer).wait().await?;
        history(&self.client, self.client.with(|core| core.user_room), options).await
    }

    /// Checks the channel against the server now, instead of waiting for the next automatic check.
    ///
    /// # Errors
    ///
    /// [`Error::NotConnected`].
    pub async fn sync(&self) -> Result<(), Error> {
        sync(&self.client, self.client.with(|core| core.user_room)).await
    }
}

impl fmt::Debug for UserChannel {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("UserChannel").finish_non_exhaustive()
    }
}
