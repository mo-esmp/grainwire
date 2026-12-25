use std::fmt;
use std::pin::Pin;
use std::sync::Arc;
use std::task::{Context, Poll};

use futures_core::Stream;

use crate::client::Handle;
use crate::core::{RoomId, Shared};
use crate::{ClientState, Update};

/// What a room tells the app: events in order, each exactly once, snapshots, and who comes and goes. It is also a [`Stream`].
///
/// The first update is a snapshot. It ends when the room has ended for this client, or the client is closed, once everything
/// before that was taken.
///
/// The client goes on reading its connection however long the app takes for an update, and keeps what waits. When too much waits
/// ([`Options::max_pending_updates`](crate::Options::max_pending_updates)) the room skips ahead: its next updates are a fresh
/// snapshot, after the events it missed that the room keeps. When a room has several `Updates`, all of them wait for the
/// slowest then, so drop one that is not read.
#[must_use = "a room whose updates are not read skips ahead"]
pub struct Updates {
    client: Handle,
    room: RoomId,
    reader: u64,
}

impl Updates {
    pub(crate) fn new(client: Handle, room: RoomId, reader: u64) -> Self {
        Self { client, room, reader }
    }

    /// Waits for the next update; there is none after the end. Nothing is lost when the future is dropped before it is done, as
    /// in `tokio::select!`.
    pub async fn next(&mut self) -> Option<Update> {
        std::future::poll_fn(|context| Pin::new(&mut *self).poll_next(context)).await
    }
}

impl Stream for Updates {
    type Item = Update;

    fn poll_next(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<Option<Update>> {
        self.client.with(|core| {
            let update = core.queue(self.room, self.reader).map_or(Poll::Ready(None), |queue| queue.poll(context));
            if update.is_ready() {
                core.has_read(self.room);
            }
            update
        })
    }
}

impl Drop for Updates {
    fn drop(&mut self) {
        self.client.with(|core| core.remove_reader(self.room, self.reader));
    }
}

impl fmt::Debug for Updates {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Updates").finish_non_exhaustive()
    }
}

/// The changes of a client's state. It is also a [`Stream`], which ends when the client is closed, after
/// [`ClientState::Disconnected`]. It does not keep the client open.
#[must_use = "it does nothing unless it is read"]
pub struct StateChanges {
    shared: Arc<Shared>,
    number: u64,
}

impl StateChanges {
    pub(crate) fn new(shared: Arc<Shared>) -> Self {
        let number = shared.with(crate::core::Core::add_state_queue);
        Self { shared, number }
    }

    /// Waits for the next change; there is none after the client is closed. When a thousand changes wait, the oldest go.
    pub async fn next(&mut self) -> Option<ClientState> {
        std::future::poll_fn(|context| Pin::new(&mut *self).poll_next(context)).await
    }
}

impl Stream for StateChanges {
    type Item = ClientState;

    fn poll_next(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<Option<ClientState>> {
        self.shared.with(|core| core.state_queue(self.number).map_or(Poll::Ready(None), |queue| queue.poll(context)))
    }
}

impl Drop for StateChanges {
    fn drop(&mut self) {
        self.shared.with(|core| core.remove_state_queue(self.number));
    }
}

impl fmt::Debug for StateChanges {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("StateChanges").finish_non_exhaustive()
    }
}
