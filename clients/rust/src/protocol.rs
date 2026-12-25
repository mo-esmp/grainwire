//! The messages on the wire. See docs/protocol.md.

use std::borrow::Cow;
use std::sync::Arc;

use bytes::Bytes;
use serde::{Deserialize, Serialize};
use serde_json::value::{RawValue, to_raw_value};

use crate::{ClosedInfo, ClosedReason, Data, Error, Event, Member, PresenceStatus};

/// The CONNACK user property that names the version of the protocol the server speaks. A server that sends no such property
/// speaks version 1 too: the property came after the first servers.
pub(crate) const PROTOCOL_PROPERTY: &str = "gw-protocol";
/// The version of the protocol this client speaks.
pub(crate) const PROTOCOL_VERSION: &str = "1";
/// The CONNACK user property with the player id the server took from the credentials.
pub(crate) const PLAYER_PROPERTY: &str = "gw-player";
/// The CONNACK user property with which the server offers a user channel.
pub(crate) const USER_CHANNEL_PROPERTY: &str = "gw-user-channel";
/// The user channel's room, as a client names it.
pub(crate) const USER_CHANNEL_KEY: &str = "$user/me";
/// The type of a sequenced event that tells of a member's presence.
pub(crate) const PRESENCE_EVENT: &str = "$presence";

/// The topic the server sends everything for a client to.
pub(crate) fn inbox_topic(client_id: &str) -> String {
    format!("clients/{client_id}/inbox")
}

/// One stream of events: an epoch of an incarnation of a room.
#[derive(Clone, Debug, Default, PartialEq, Eq, Hash)]
pub(crate) struct Stream {
    pub(crate) ri: String,
    pub(crate) se: String,
}

/// A message the server sent.
#[derive(Debug)]
pub(crate) enum Message {
    Event(EventMessage),
    Snapshot(SnapshotMessage),
    Reply(ReplyMessage),
    Closed(ClosedInfo),
}

/// A sequenced event: an app event, or `$presence`.
#[derive(Clone, Debug, PartialEq)]
pub(crate) struct EventMessage {
    pub(crate) stream: Stream,
    pub(crate) name: String,
    pub(crate) seq: u64,
    /// The event's position in the room's history, or 0 when the room does not keep it.
    pub(crate) h: u64,
    pub(crate) data: Data,
    /// How many bytes the message has.
    pub(crate) size: usize,
}

/// A kept event as it is sent again: in the catch-up of a snapshot, or in a page of history.
#[derive(Clone, Debug, PartialEq)]
pub(crate) struct KeptEvent {
    pub(crate) name: String,
    pub(crate) h: u64,
    pub(crate) data: Data,
}

impl KeptEvent {
    pub(crate) fn into_event(self, replayed: bool) -> Event {
        Event { name: self.name, data: self.data, seq: None, history_position: Some(self.h), replayed }
    }
}

/// The state of a room as this player may see it, and where their events go on from.
#[derive(Debug)]
pub(crate) struct SnapshotMessage {
    pub(crate) stream: Stream,
    pub(crate) at: u64,
    pub(crate) you: Member,
    pub(crate) members: Arc<[Member]>,
    /// The position of the room's newest kept event when the snapshot was made, or 0 when the room has kept none.
    pub(crate) h: u64,
    /// The history position the catch-up was computed from: the one this client sent. None when there is no catch-up.
    pub(crate) after: Option<u64>,
    /// The kept events sent to this player after that position, oldest first.
    pub(crate) missed: Vec<KeptEvent>,
    /// True when kept events between `after` and the first of `missed` may exist and are not in this snapshot.
    pub(crate) gap: bool,
    pub(crate) view: Data,
    /// How many bytes the message has.
    pub(crate) size: usize,
}

/// The answer to a request.
#[derive(Debug)]
pub(crate) struct ReplyMessage {
    pub(crate) cmd: String,
    pub(crate) status: Status,
    pub(crate) code: Option<String>,
    pub(crate) reason: Option<String>,
    /// With `at`: which snapshot the server sent just before this reply.
    pub(crate) stream: Stream,
    pub(crate) at: Option<u64>,
    pub(crate) data: Data,
    /// A page of kept events, oldest first, when the request asked for one.
    pub(crate) events: Vec<KeptEvent>,
    /// With `events`: the history position to ask before for the page that precedes this one, or 0 when there is none.
    pub(crate) next: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Status {
    Ok,
    Rejected,
    Error,
}

impl ReplyMessage {
    pub(crate) fn code(&self) -> &str {
        self.code.as_deref().unwrap_or_default()
    }

    /// The error this reply stands for, if the request did not succeed.
    pub(crate) fn error(&self) -> Option<Error> {
        let code = |other: &str| self.code.clone().unwrap_or_else(|| other.to_owned());
        match self.status {
            Status::Ok => None,
            Status::Rejected => Some(Error::Rejected { code: code("rejected"), reason: self.reason.clone() }),
            Status::Error => Some(Error::Room { code: code("error"), reason: self.reason.clone() }),
        }
    }
}

/// Every field a message of the server can have.
#[derive(Deserialize)]
struct InboxMessage<'a> {
    #[serde(borrow)]
    t: Cow<'a, str>,
    #[serde(borrow)]
    room: Cow<'a, str>,
    ri: Option<String>,
    se: Option<String>,
    seq: Option<u64>,
    at: Option<u64>,
    h: Option<u64>,
    #[serde(borrow)]
    d: Option<&'a RawValue>,

    #[serde(borrow)]
    you: Option<&'a RawValue>,
    #[serde(borrow)]
    members: Option<Vec<&'a RawValue>>,
    after: Option<u64>,
    #[serde(borrow)]
    missed: Option<Vec<&'a RawValue>>,
    gap: Option<bool>,

    cmd: Option<String>,
    status: Option<String>,
    code: Option<String>,
    reason: Option<String>,
    #[serde(borrow)]
    events: Option<Vec<&'a RawValue>>,
    next: Option<u64>,
}

/// Reads a message from the server, and the key (`type/id`) of the room it is about. There is none for one that is not JSON
/// or lacks what every message of its type has: a client drops such a message, and the ordering rules make up for it if it
/// mattered.
pub(crate) fn read_message(payload: &[u8]) -> Option<(String, Message)> {
    let m: InboxMessage<'_> = serde_json::from_slice(payload).ok()?;
    if m.t.is_empty() || m.room.is_empty() {
        return None;
    }
    let stream = match (m.ri, m.se) {
        (Some(ri), Some(se)) if !ri.is_empty() && !se.is_empty() => Some(Stream { ri, se }),
        _ => None,
    };
    let message = match &*m.t {
        "$reply" => Message::Reply(ReplyMessage {
            cmd: m.cmd?,
            status: match m.status.as_deref() {
                Some("ok") => Status::Ok,
                Some("rejected") => Status::Rejected,
                _ => Status::Error,
            },
            code: m.code.filter(|code| !code.is_empty()),
            reason: m.reason,
            stream: stream.unwrap_or_default(),
            at: m.at,
            data: Data::new(m.d),
            events: kept_events(m.events),
            next: m.next.unwrap_or_default(),
        }),
        "$closed" => Message::Closed(read_closed(m.d)),
        "$snapshot" => Message::Snapshot(SnapshotMessage {
            stream: stream?,
            at: m.at?,
            you: read_member(m.you?.get())?,
            members: m.members.unwrap_or_default().iter().filter_map(|member| read_member(member.get())).collect(),
            h: m.h.unwrap_or_default(),
            after: m.after,
            missed: kept_events(m.missed),
            gap: m.gap.unwrap_or_default(),
            view: Data::new(m.d),
            size: payload.len(),
        }),
        _ => Message::Event(EventMessage {
            stream: stream?,
            name: m.t.into_owned(),
            seq: m.seq?,
            h: m.h.unwrap_or_default(),
            data: Data::new(m.d),
            size: payload.len(),
        }),
    };
    Some((m.room.into_owned(), message))
}

/// What a `$presence` event or a snapshot says of a member. There is none when it names no player.
pub(crate) fn read_member(json: &str) -> Option<Member> {
    #[derive(Deserialize)]
    struct Wire {
        player: String,
        role: Option<String>,
        status: Option<String>,
    }
    let wire: Wire = serde_json::from_str(json).ok()?;
    let status = match wire.status.as_deref() {
        Some("reconnecting") => PresenceStatus::Reconnecting,
        Some("left") => PresenceStatus::Left,
        _ => PresenceStatus::Online,
    };
    (!wire.player.is_empty()).then_some(Member { player: wire.player, role: wire.role, status })
}

fn read_closed(json: Option<&RawValue>) -> ClosedInfo {
    #[derive(Default, Deserialize)]
    struct Wire {
        reason: Option<String>,
        message: Option<String>,
    }
    let wire: Wire = json.and_then(|json| serde_json::from_str(json.get()).ok()).unwrap_or_default();
    let reason = match wire.reason.as_deref() {
        Some("kicked") => ClosedReason::Kicked,
        Some("removed") => ClosedReason::Removed,
        Some("lost") => ClosedReason::Lost,
        _ => ClosedReason::Closed,
    };
    ClosedInfo { reason, message: wire.message }
}

/// The kept events of a message, without the entries that have no name or no history position.
fn kept_events(entries: Option<Vec<&RawValue>>) -> Vec<KeptEvent> {
    #[derive(Deserialize)]
    struct Wire<'a> {
        t: String,
        h: u64,
        #[serde(borrow)]
        d: Option<&'a RawValue>,
    }
    let read = |entry: &RawValue| {
        let wire: Wire<'_> = serde_json::from_str(entry.get()).ok()?;
        let is_whole = !wire.t.is_empty() && wire.h != 0;
        is_whole.then(|| KeptEvent { name: wire.t, h: wire.h, data: Data::new(wire.d) })
    };
    entries.unwrap_or_default().into_iter().filter_map(read).collect()
}

/// The body of a request. A field that is none is left out.
#[derive(Default, Serialize)]
pub(crate) struct RequestBody<'a> {
    pub(crate) cmd: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) noreply: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) ri: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) se: Option<String>,
    /// -1 asks for a snapshot, whatever the client has.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) seq: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) h: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) create: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) options: Option<&'a RawValue>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) data: Option<&'a RawValue>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) before: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) limit: Option<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) d: Option<&'a RawValue>,
}

impl RequestBody<'_> {
    pub(crate) fn write(&self) -> Bytes {
        // It cannot fail: the app's data is JSON already, and the rest is numbers and text.
        serde_json::to_vec(self).unwrap_or_default().into()
    }
}

/// The app's data as JSON, or none for a `null`. What JSON cannot hold is refused here, before anything is sent.
pub(crate) fn encode<T: Serialize + ?Sized>(what: &str, value: &T) -> Result<Option<Box<RawValue>>, Error> {
    let json = to_raw_value(value)
        .map_err(|error| Error::InvalidArgument { message: format!("{what} cannot be written as JSON: {error}") })?;
    Ok((json.get() != "null").then_some(json))
}
