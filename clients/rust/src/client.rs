use std::fmt;
use std::sync::Arc;

use tokio::sync::oneshot;

use crate::clock::Clock;
use crate::connection::WebSocketTransport;
use crate::core::Shared;
use crate::options::require_name;
use crate::transport::{Connection, Transport};
use crate::{ClientState, Error, JoinOptions, Options, Room, StateChanges, Updates, UserChannel};

/// A client with a connection to a `GrainWire` gateway. It keeps the connection up: it reconnects by itself until
/// [`close`](Self::close).
///
/// A clone is the same client. The client is also closed when the last of its [`Client`]s, [`Room`]s, [`UserChannel`]s and
/// [`Updates`] is dropped.
#[derive(Clone)]
pub struct Client {
    pub(crate) handle: Handle,
}

/// Keeps the client open. The last one to go closes it.
#[derive(Clone)]
pub(crate) struct Handle(Arc<OpenClient>);

struct OpenClient {
    shared: Arc<Shared>,
}

impl Drop for OpenClient {
    fn drop(&mut self) {
        self.shared.with(|core| core.close(None));
    }
}

impl std::ops::Deref for Handle {
    type Target = Arc<Shared>;

    fn deref(&self) -> &Arc<Shared> {
        &self.0.shared
    }
}

impl Client {
    /// Connects to a gateway at a `ws://` or `wss://` address, such as `wss://example.com/mqtt`.
    ///
    /// The client does its work in tasks on the runtime this is called in, a tokio one with IO and time enabled. Everything
    /// else can be called from anywhere.
    ///
    /// # Errors
    ///
    /// [`Error::Connect`] when the connection cannot be made, and [`Error::InvalidArgument`] for an address or an option the
    /// client does not take.
    ///
    /// # Panics
    ///
    /// Outside a tokio runtime.
    pub async fn connect(address: &str, options: Options) -> Result<Self, Error> {
        let options = options.checked()?;
        let transport = WebSocketTransport::new(address, &options)?;
        Self::connect_with(options, Box::new(transport), Clock::of_the_system()).await
    }

    pub(crate) async fn connect_with(
        options: Options,
        transport: Box<dyn Transport>,
        clock: Clock,
    ) -> Result<Self, Error> {
        // Dropped with the client when this is given up.
        let client = Self::new(options, transport, clock);
        client.handle.start().await?;
        Ok(client)
    }

    pub(crate) fn new(options: Options, transport: Box<dyn Transport>, clock: Clock) -> Self {
        Self { handle: Handle(Arc::new(OpenClient { shared: Shared::new(options, transport, clock) })) }
    }

    /// The MQTT client id.
    #[must_use]
    pub fn id(&self) -> String {
        self.handle.with(|core| core.options.chosen_id().to_owned())
    }

    /// The player id the server took from the credentials.
    #[must_use]
    pub fn player_id(&self) -> String {
        self.handle.with(|core| core.player_id.clone()).unwrap_or_default()
    }

    /// Whether the client has a connection.
    #[must_use]
    pub fn state(&self) -> ClientState {
        self.handle.with(|core| core.state)
    }

    /// The changes of [`state`](Self::state) from now on.
    pub fn state_changes(&self) -> StateChanges {
        StateChanges::new(self.handle.0.shared.clone())
    }

    /// Joins a room of a type (as in `[RoomType("chess")]` on the server) and with an id. It returns the room and its updates
    /// once the room has its first snapshot, which is the first of the updates.
    ///
    /// Joining a room this client is already in gives the same room, and updates of their own to the caller. Calls for the same
    /// room at the same time share one join: it is made with the options of the first.
    ///
    /// The room is left when the last [`Room`] and [`Updates`] of it are dropped, so keep one of them.
    ///
    /// # Errors
    ///
    /// [`Error::Rejected`] when the room refuses, [`Error::Room`] when the room cannot be joined, [`Error::NotConnected`],
    /// [`Error::NotSent`] and [`Error::InvalidArgument`]. After [`Error::OutcomeUnknown`] (no reply arrived in time, or no
    /// snapshot followed it) the player may be a member of the room, and joining again is safe. So it is when the future is
    /// dropped before it is done.
    pub async fn join(&self, room_type: &str, id: &str, options: JoinOptions) -> Result<(Room, Updates), Error> {
        // Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
        require_name("the type of a room", room_type)?;
        require_name("the id of a room", id)?;
        if let Some(error) = options.error {
            return Err(error);
        }
        let key = format!("{room_type}/{id}");
        let (id, reader, answer) = self.handle.with(|core| core.join(key.clone(), options))?;
        let room = Room::new(self.handle.clone(), id, key.into());
        let updates = Updates::new(self.handle.clone(), id, reader);
        if let Some(answer) = answer {
            answer.await.unwrap_or(Err(Error::NotConnected))?;
        }
        Ok((room, updates))
    }

    /// This user's channel: notices the server sends the user outside any room. There is none when the server of the current
    /// connection does not offer one. A channel the app has stays, and goes on with a connection to a server that offers it.
    #[must_use]
    pub fn user(&self) -> Option<UserChannel> {
        let is_offered = self.handle.with(|core| core.user_channel_offered);
        is_offered.then(|| UserChannel::new(self.handle.clone()))
    }

    /// Closes the connection until [`resume`](Self::resume), and tells the server so at once. It is for an app that knows it
    /// will stand still, such as one on a phone that goes to the background.
    ///
    /// The rooms stay, and so does the player's seat for the room's grace period on the server. Requests in flight wait, and
    /// are sent again after `resume` unless their time is up by then. It does nothing when the client is paused or closed
    /// already.
    pub fn pause(&self) {
        self.handle.with(crate::core::Core::pause);
    }

    /// Connects again after [`pause`](Self::pause). Without a pause it checks the connection there is, or tries again at once
    /// when the client is reconnecting: call it when the network has changed. Every room then catches up with what it missed.
    /// It does nothing when the client is closed.
    pub fn resume(&self) {
        self.handle.with(crate::core::Core::resume);
    }

    /// Closes the connection for good. A request that was sent and has no reply yet fails with
    /// [`Error::OutcomeUnknown`], and everything else that waits with [`Error::NotConnected`]. It gives what was sent before a
    /// moment to leave: a second at most.
    pub async fn close(&self) {
        let connection = self.handle.with(|core| {
            let connection = core.connection.clone();
            core.close(None);
            connection
        });
        if let Some(connection) = connection {
            Connection::gone(&*connection).await;
        }
    }
}

impl fmt::Debug for Client {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Client").field("id", &self.id()).field("state", &self.state()).finish_non_exhaustive()
    }
}

/// Waits for the answer to a request. Whoever stops waiting gives the request up: it is not sent again.
pub(crate) struct Answer<'a, T> {
    shared: &'a Shared,
    receiver: oneshot::Receiver<Result<T, Error>>,
    is_there: bool,
}

impl<'a, T> Answer<'a, T> {
    pub(crate) fn new(shared: &'a Shared, receiver: oneshot::Receiver<Result<T, Error>>) -> Self {
        Self { shared, receiver, is_there: false }
    }

    pub(crate) async fn wait(mut self) -> Result<T, Error> {
        let answer = (&mut self.receiver).await;
        self.is_there = true;
        answer.unwrap_or(Err(Error::NotConnected))
    }
}

impl<T> Drop for Answer<'_, T> {
    fn drop(&mut self) {
        if !self.is_there {
            self.receiver.close();
            self.shared.with(crate::core::Core::abandon_given_up);
        }
    }
}
