use std::fmt;
use std::sync::Arc;

use serde::Deserialize;
use serde_json::value::RawValue;

use crate::Error;

/// Whether a client has a connection.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum ClientState {
    /// Requests can be sent.
    Connected,
    /// The connection was lost, and the client is making a new one.
    Reconnecting,
    /// The app called [`Client::pause`](crate::Client::pause): there is no connection until it calls
    /// [`Client::resume`](crate::Client::resume).
    Paused,
    /// The client was closed for good.
    Disconnected,
}

/// Whether a member of a room can be reached.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum PresenceStatus {
    /// The member has a connection.
    Online,
    /// The member lost their connection, and keeps their seat for the room's grace period.
    Reconnecting,
    /// The member is out of the room.
    Left,
}

/// Why a room ended for this client.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum ClosedReason {
    /// The room was closed for everyone.
    Closed,
    /// The room put this player out.
    Kicked,
    /// This player is no longer a member, for example after being away for longer than the grace period.
    Removed,
    /// The room is gone: it had no storage, and the server that held it has stopped.
    Lost,
    /// This client left, with [`Room::leave`](crate::Room::leave). There is no [`Update::Closed`] for it.
    Left,
}

impl fmt::Display for ClosedReason {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::Closed => "closed",
            Self::Kicked => "kicked",
            Self::Removed => "removed",
            Self::Lost => "lost",
            Self::Left => "left",
        })
    }
}

/// Why a room ended for this client, and what the room said about it.
#[derive(Clone, Debug, PartialEq, Eq)]
#[non_exhaustive]
pub struct ClosedInfo {
    /// Why the room ended.
    pub reason: ClosedReason,
    /// The message the room gave, if any.
    pub message: Option<String>,
}

/// A member of a room.
#[derive(Clone, Debug, PartialEq, Eq)]
#[non_exhaustive]
pub struct Member {
    /// The player's id.
    pub player: String,
    /// The role the room gave the player, if any.
    pub role: Option<String>,
    /// Whether the player can be reached.
    pub status: PresenceStatus,
}

/// JSON from the server: the data of an event, the view of a snapshot, or the result of a command. A clone shares it.
#[derive(Clone, Default)]
pub struct Data(Option<Arc<str>>);

impl Data {
    pub(crate) fn new(json: Option<&RawValue>) -> Self {
        // A null means the same as no data.
        Self(json.map(RawValue::get).filter(|json| *json != "null").map(Arc::from))
    }

    /// Reads the data into a type of the app. Where the server sent none it reads a `null`, which is an `Option` or `()`.
    ///
    /// # Errors
    ///
    /// [`Error::Decode`] when the type does not fit.
    pub fn decode<'a, T: Deserialize<'a>>(&'a self) -> Result<T, Error> {
        serde_json::from_str(self.as_str()).map_err(|error| Error::Decode { message: error.to_string() })
    }

    /// The JSON as text; `null` when the server sent none.
    #[must_use]
    pub fn as_str(&self) -> &str {
        self.0.as_deref().unwrap_or("null")
    }

    /// True when the server sent no data.
    #[must_use]
    pub fn is_null(&self) -> bool {
        self.0.is_none()
    }
}

impl fmt::Debug for Data {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

impl PartialEq for Data {
    fn eq(&self, other: &Self) -> bool {
        self.as_str() == other.as_str()
    }
}

/// An event of a room, or a notice for the user.
#[derive(Clone, Debug, PartialEq)]
#[non_exhaustive]
pub struct Event {
    /// The event's name.
    pub name: String,
    /// What the event carries.
    pub data: Data,
    /// The event's position in this player's stream for the room. A replayed event has none: it is not part of the stream.
    pub seq: Option<u64>,
    /// The event's position in the room's history, when the room keeps it (`keep: true` on the server). It is the same for
    /// every member, and it only grows.
    pub history_position: Option<u64>,
    /// True when the event was missed while this client was away and arrives now, before the snapshot that follows it.
    pub replayed: bool,
}

/// The state of a room at one moment. A clone shares the view and the members.
#[derive(Clone, Debug, PartialEq)]
#[non_exhaustive]
pub struct Snapshot {
    /// The room as this player may see it.
    pub view: Data,
    /// The members of the room.
    pub members: Arc<[Member]>,
    /// This player's own membership.
    pub you: Member,
    /// True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed
    /// than one catch-up carries, or the room no longer keeps them. [`Room::history`](crate::Room::history) pages back to
    /// the ones still kept.
    pub history_gap: bool,
}

/// What a room tells the app, in the order things happened. See [`Updates`](crate::Updates).
#[derive(Clone, Debug, PartialEq)]
#[non_exhaustive]
pub enum Update {
    /// An app event: in order, each exactly once.
    Event(Event),
    /// The state is this now: after joining, after a reconnect, and whenever the room had to catch up. It carries the
    /// effects of events that may never have been given to the app.
    Snapshot(Snapshot),
    /// A member joined, dropped ([`PresenceStatus::Reconnecting`]), came back ([`PresenceStatus::Online`]), left
    /// ([`PresenceStatus::Left`]), or changed role.
    Presence(Member),
    /// The room ended for this client: closed, kicked, removed, or lost on the server. Nothing comes after it.
    Closed(ClosedInfo),
}

/// A page of the events a room keeps.
#[derive(Clone, Debug, PartialEq)]
#[non_exhaustive]
pub struct HistoryPage {
    /// The kept events that were sent to this player, oldest first. They have no [`Event::seq`].
    pub events: Vec<Event>,
    /// True when older kept events may still be read with another call.
    pub more: bool,
}
