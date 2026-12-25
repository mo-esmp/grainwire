package grainwire

import "encoding/json"

// ClientState says whether a client has a connection.
type ClientState string

const (
	// Connected means that requests can be sent.
	Connected ClientState = "connected"
	// Reconnecting means that the connection was lost, and the client is making a new one.
	Reconnecting ClientState = "reconnecting"
	// Paused means that the app called [Client.Pause]: there is no connection until it calls [Client.Resume].
	Paused ClientState = "paused"
	// Disconnected means that the client was closed for good.
	Disconnected ClientState = "disconnected"
)

// PresenceStatus says whether a member of a room can be reached.
type PresenceStatus string

const (
	// StatusOnline is a member who has a connection.
	StatusOnline PresenceStatus = "online"
	// StatusReconnecting is a member who lost their connection, and keeps their seat for the room's grace period.
	StatusReconnecting PresenceStatus = "reconnecting"
	// StatusLeft is a member who is out of the room.
	StatusLeft PresenceStatus = "left"
)

// ClosedReason says why a room ended for this client.
type ClosedReason string

const (
	// ReasonClosed means that the room was closed for everyone.
	ReasonClosed ClosedReason = "closed"
	// ReasonKicked means that the room put this player out.
	ReasonKicked ClosedReason = "kicked"
	// ReasonRemoved means that this player is no longer a member, for example after being away for longer than the grace
	// period.
	ReasonRemoved ClosedReason = "removed"
	// ReasonLost means that the room is gone: it had no storage, and the server that held it has stopped.
	ReasonLost ClosedReason = "lost"
	// ReasonLeft means that this client left, with [Room.Leave]. The handlers of [Room.OnClosed] are not called for it.
	ReasonLeft ClosedReason = "left"
)

// Member is a member of a room.
type Member struct {
	// Player is the player's id.
	Player string
	// Role is the role the room gave the player; empty when it gave none.
	Role string
	// Status says whether the player can be reached.
	Status PresenceStatus
}

// Event is an event of a room, or a notice for the user, as a handler gets it.
type Event struct {
	// Name is the event's name.
	Name string
	// Data is the event's payload, as JSON; nil when it has none. All handlers share it: do not change it.
	Data json.RawMessage
	// Seq is the event's position in this player's stream for the room. It is 0 for a replayed event, which is not part of
	// the stream.
	Seq int64
	// HistoryPosition is the event's position in the room's history when the room keeps it (keep: true on the server), and 0
	// for others. It is the same for every member, and it only grows.
	HistoryPosition int64
	// Replayed is true when the event was missed while this client was away and arrives now, before the snapshot that follows
	// it.
	Replayed bool
}

// Decode reads the event's data into v, as [json.Unmarshal] does. An event without data leaves v as it is.
func (e Event) Decode(v any) error {
	return decode(e.Data, v)
}

// Snapshot is the state of a room at one moment.
type Snapshot struct {
	// View is the room as this player may see it, as JSON; nil when the room shows nothing. All handlers share it: do not
	// change it.
	View json.RawMessage
	// Members are the members of the room. All handlers share them: do not change them.
	Members []Member
	// You is this player's own membership.
	You Member
	// HistoryGap is true when events the room keeps may have been missed and were not replayed before this snapshot: more
	// were missed than one catch-up carries, or the room no longer keeps them. [Room.History] pages back to the ones still
	// kept.
	HistoryGap bool
}

// Decode reads the view into v, as [json.Unmarshal] does. A room that shows nothing leaves v as it is.
func (s Snapshot) Decode(v any) error {
	return decode(s.View, v)
}

// HistoryPage is a page of the events a room keeps.
type HistoryPage struct {
	// Events are the kept events that were sent to this player, oldest first. Their Seq is 0.
	Events []Event
	// More is true when older kept events may still be read with another call.
	More bool
}

// ClosedInfo says why a room ended for this client, and what the room said about it.
type ClosedInfo struct {
	// Reason is why the room ended.
	Reason ClosedReason
	// Message is the message the room gave, if any.
	Message string
}

func decode(data json.RawMessage, v any) error {
	if data == nil {
		return nil
	}
	return json.Unmarshal(data, v)
}
