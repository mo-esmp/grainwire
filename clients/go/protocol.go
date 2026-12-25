package grainwire

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
)

// The messages on the wire. See docs/protocol.md.

const (
	// The CONNACK user property that names the version of the protocol the server speaks. A server that sends no such
	// property speaks version 1 too: the property came after the first servers.
	protocolProperty = "gw-protocol"
	// The version of the protocol this client speaks.
	protocolVersion = "1"
	// The CONNACK user property with the player id the server took from the credentials.
	playerProperty = "gw-player"
	// The CONNACK user property with which the server offers a user channel.
	userChannelProperty = "gw-user-channel"
	// The user channel's room, as a client names it.
	userChannelKey = "$user/me"
	// The type of a sequenced event that tells of a member's presence.
	presenceEvent = "$presence"
)

// inboxTopic is the topic the server sends everything for a client to.
func inboxTopic(clientID string) string {
	return "clients/" + clientID + "/inbox"
}

// message is a message the server sent: one of its fields is set.
type message struct {
	event    *eventMessage
	snapshot *snapshotMessage
	reply    *replyMessage
	closed   *ClosedInfo
}

// eventMessage is a sequenced event: an app event, or $presence.
type eventMessage struct {
	stream
	name string
	seq  int64
	// The event's position in the room's history, or 0 when the room does not keep it.
	h    int64
	data json.RawMessage
	// How many bytes the message has.
	size int
}

// keptEvent is a kept event as it is sent again: in the catch-up of a snapshot, or in a page of history.
type keptEvent struct {
	T string          `json:"t"`
	H int64           `json:"h"`
	D json.RawMessage `json:"d"`
}

// snapshotMessage is the state of a room as this player may see it, and where their events go on from.
type snapshotMessage struct {
	stream
	at      int64
	you     Member
	members []Member
	// The position of the room's newest kept event when the snapshot was made, or 0 when the room has kept none.
	h int64
	// The history position the catch-up was computed from: the one this client sent. Nil when there is no catch-up.
	after *int64
	// The kept events sent to this player after that position, oldest first.
	missed []keptEvent
	// True when kept events between after and the first of missed may exist and are not in this snapshot.
	gap  bool
	view json.RawMessage
	// How many bytes the message has.
	size int
}

// replyMessage is the answer to a request.
type replyMessage struct {
	cmd    string
	status string
	code   string
	reason string
	// With at: which snapshot the server sent just before this reply.
	stream
	at   *int64
	data json.RawMessage
	// A page of kept events, oldest first, when the request asked for one.
	events []keptEvent
	// With events: the history position to ask before for the page that precedes this one, or 0 when there is none.
	next int64
}

// err is the error this reply stands for; nil when the request succeeded.
func (r *replyMessage) err() error {
	switch r.status {
	case "ok":
		return nil
	case "rejected":
		return &RejectedError{Code: orDefault(r.code, "rejected"), Reason: r.reason}
	default:
		return &RoomError{Code: orDefault(r.code, "error"), Reason: r.reason}
	}
}

// inboxMessage has every field a message of the server can have.
type inboxMessage struct {
	T    string          `json:"t"`
	Room string          `json:"room"`
	RI   string          `json:"ri"`
	SE   string          `json:"se"`
	Seq  *int64          `json:"seq"`
	At   *int64          `json:"at"`
	H    int64           `json:"h"`
	D    json.RawMessage `json:"d"`

	You     wireMember   `json:"you"`
	Members []wireMember `json:"members"`
	After   *int64       `json:"after"`
	Missed  []keptEvent  `json:"missed"`
	Gap     bool         `json:"gap"`

	Cmd    string      `json:"cmd"`
	Status string      `json:"status"`
	Code   string      `json:"code"`
	Reason string      `json:"reason"`
	Events []keptEvent `json:"events"`
	Next   int64       `json:"next"`
}

type wireMember struct {
	Player string `json:"player"`
	Role   string `json:"role"`
	Status string `json:"status"`
}

// readMessage reads a message from the server, and the key ("type/id") of the room it is about. It is false for one that is
// not JSON or lacks what every message of its type has: a client drops such a message, and the ordering rules make up for it
// if it mattered.
func readMessage(payload []byte) (string, message, bool) {
	var m inboxMessage
	if !unmarshal(payload, &m) || m.T == "" || m.Room == "" {
		return "", message{}, false
	}
	at := stream{m.RI, m.SE}
	switch m.T {
	case "$reply":
		return m.Room, message{reply: &replyMessage{
			cmd: m.Cmd, status: m.Status, code: m.Code, reason: m.Reason, stream: at, at: m.At, data: present(m.D),
			events: keptEvents(m.Events), next: m.Next,
		}}, true
	case "$closed":
		return m.Room, message{closed: readClosed(m.D)}, true
	case "$snapshot":
		you, ok := m.You.member()
		if !ok || m.RI == "" || m.SE == "" || m.At == nil {
			return "", message{}, false
		}
		members := make([]Member, 0, len(m.Members))
		for _, wire := range m.Members {
			if member, ok := wire.member(); ok {
				members = append(members, member)
			}
		}
		return m.Room, message{snapshot: &snapshotMessage{
			stream: at, at: *m.At, you: you, members: members, h: m.H, after: m.After, missed: keptEvents(m.Missed),
			gap: m.Gap, view: present(m.D), size: len(payload),
		}}, true
	default:
		if m.RI == "" || m.SE == "" || m.Seq == nil {
			return "", message{}, false
		}
		return m.Room, message{event: &eventMessage{
			stream: at, name: m.T, seq: *m.Seq, h: m.H, data: present(m.D), size: len(payload),
		}}, true
	}
}

// unmarshal reads JSON, and passes over a field that is of another type than expected.
func unmarshal(data []byte, v any) bool {
	err := json.Unmarshal(data, v)
	_, isOfAnotherType := errors.AsType[*json.UnmarshalTypeError](err)
	return err == nil || isOfAnotherType
}

// member is what a $presence event or a snapshot says of a member. It is false when it names no player.
func (m wireMember) member() (Member, bool) {
	status := PresenceStatus(m.Status)
	if status != StatusReconnecting && status != StatusLeft {
		status = StatusOnline
	}
	return Member{Player: m.Player, Role: m.Role, Status: status}, m.Player != ""
}

func readMember(data json.RawMessage) (Member, bool) {
	var m wireMember
	if data == nil || !unmarshal(data, &m) {
		return Member{}, false
	}
	return m.member()
}

func readClosed(data json.RawMessage) *ClosedInfo {
	var d struct {
		Reason  ClosedReason `json:"reason"`
		Message string       `json:"message"`
	}
	if data != nil {
		unmarshal(data, &d)
	}
	switch d.Reason {
	case ReasonKicked, ReasonRemoved, ReasonLost:
	default:
		d.Reason = ReasonClosed
	}
	return &ClosedInfo{Reason: d.Reason, Message: d.Message}
}

// keptEvents returns the kept events of a message, without the entries that have no name or no history position.
func keptEvents(events []keptEvent) []keptEvent {
	kept := events[:0]
	for _, event := range events {
		if event.T != "" && event.H != 0 {
			event.D = present(event.D)
			kept = append(kept, event)
		}
	}
	return kept
}

// present is nil for a JSON null, which means the same as no data.
func present(data json.RawMessage) json.RawMessage {
	if len(data) == 0 || bytes.Equal(data, []byte("null")) {
		return nil
	}
	return data
}

// requestBody is the body of a request. A field with its zero value is left out.
type requestBody struct {
	Cmd     string          `json:"cmd"`
	NoReply bool            `json:"noreply,omitempty"`
	RI      string          `json:"ri,omitempty"`
	SE      string          `json:"se,omitempty"`
	Seq     *int64          `json:"seq,omitempty"`
	H       *int64          `json:"h,omitempty"`
	Create  *bool           `json:"create,omitempty"`
	Options json.RawMessage `json:"options,omitempty"`
	Data    json.RawMessage `json:"data,omitempty"`
	Before  int64           `json:"before,omitempty"`
	Limit   int             `json:"limit,omitempty"`
	D       json.RawMessage `json:"d,omitempty"`
}

func (b *requestBody) write() []byte {
	payload, err := json.Marshal(b)
	if err != nil {
		panic(err) // the app's data went through encode, and the rest is numbers and text
	}
	return payload
}

// encode returns the app's data as JSON, or nil for none. What JSON cannot hold is refused here, before anything is sent.
func encode(name string, value any) (json.RawMessage, error) {
	if value == nil {
		return nil, nil
	}
	data, err := json.Marshal(value)
	if err != nil {
		return nil, fmt.Errorf("grainwire: %s cannot be written as JSON: %w", name, err)
	}
	return present(data), nil
}

func orDefault(text, other string) string {
	if text == "" {
		return other
	}
	return text
}
