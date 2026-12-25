package grainwire

import (
	"context"
	"fmt"
	"slices"
	"strings"
)

// Room is a room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the
// room catches up through a fresh snapshot.
//
// The functions that its On methods return take the handler away again: it is not called any more from then on.
type Room struct {
	core *roomCore
}

// Type returns the room's type, as in [RoomType("chess")] on the server.
func (r *Room) Type() string {
	roomType, _, _ := strings.Cut(r.core.key, "/")
	return roomType
}

// ID returns the room's id among the rooms of its type.
func (r *Room) ID() string {
	_, id, _ := strings.Cut(r.core.key, "/")
	return id
}

// String returns the room's type and id: "type/id".
func (r *Room) String() string {
	return r.core.key
}

// Snapshot returns the state of the room as the client has it. The members and this player's own membership are kept up to
// date from presence events. The view is that of the latest snapshot: events are not applied to it, which is the app's job.
func (r *Room) Snapshot() Snapshot {
	r.core.client.Lock()
	defer r.core.client.Unlock()
	return r.core.snapshot()
}

// Members returns the members of the room.
func (r *Room) Members() []Member {
	return slices.Clone(r.Snapshot().Members)
}

// You returns this player's own membership.
func (r *Room) You() Member {
	return r.Snapshot().You
}

// ClosedReason says why the room ended for this client. It is empty while it has not.
func (r *Room) ClosedReason() ClosedReason {
	r.core.client.Lock()
	defer r.core.client.Unlock()
	return r.core.closedReason
}

// On calls the handler for every app event with this name, in order.
func (r *Room) On(name string, handler func(Event)) (remove func()) {
	return r.core.onEvent(name, handler)
}

// OnAny calls the handler for every app event, in order, after the handlers of the event's name.
func (r *Room) OnAny(handler func(Event)) (remove func()) {
	return addHandler(r.core.client, &r.core.anyHandlers, handler)
}

// OnSnapshot calls the handler with every snapshot: after joining, after a reconnect, and whenever the room had to catch up.
// If the room has a snapshot already, the handler is called with it first.
//
// Treat a snapshot as "this is the state now": it carries the effects of events that may never have been given to a handler.
func (r *Room) OnSnapshot(handler func(Snapshot)) (remove func()) {
	return r.core.onSnapshot(handler)
}

// OnPresence calls the handler when a member joins, drops ([StatusReconnecting]), comes back ([StatusOnline]), leaves
// ([StatusLeft]), or changes role.
func (r *Room) OnPresence(handler func(Member)) (remove func()) {
	return addHandler(r.core.client, &r.core.presenceHandlers, handler)
}

// OnClosed calls the handler once when the room ends for this client: closed, kicked, removed, or lost on the server.
func (r *Room) OnClosed(handler func(ClosedInfo)) (remove func()) {
	return addHandler(r.core.client, &r.core.closedHandlers, handler)
}

// Request sends a command, and returns once it has committed. What its handler on the server returned is read into result, as
// [json.Unmarshal] does; the result may be nil when it does not matter, and stays as it is when the handler returned nothing.
// The data is anything [json.Marshal] writes, or nil for none.
//
// The command is sent again with the same command id until its reply arrives, so it cannot run twice. It fails with a
// [RejectedError] when the room refused it, and with a [RoomError] when it could not be processed. After an
// [OutcomeUnknownError] (no reply arrived in Options.RequestTimeout, or before the context ended or the client was closed)
// it may still be applied. It was not sent after [ErrNotConnected], [ErrNotSent] and a [RoomClosedError].
func (r *Room) Request(ctx context.Context, name string, data, result any) error {
	reply, err := r.core.request(ctx, name, data)
	if err != nil || result == nil {
		return err
	}
	if err := decode(reply, result); err != nil {
		return fmt.Errorf("grainwire: %s was done, but its result cannot be read: %w", name, err)
	}
	return nil
}

// Send sends a command without waiting for a reply.
//
// It fails with [ErrNotConnected] when there is no connection, or when there is a new one and the room has not been joined
// again on it yet. That can be so while the client's state is [Connected], also in a handler of the state; a [Room.Request]
// waits for the room instead. It fails with [ErrNotSent] when 1,000 messages wait for a slow connection already, or when the
// server does not take it, and with a [RoomClosedError] when the room has ended.
func (r *Room) Send(name string, data any) error {
	return r.core.send(name, data)
}

// HistoryOptions are the options of [Room.History].
type HistoryOptions struct {
	// Limit is the most events to return, 1 to 100. The server returns 50 when it is 0, and fewer when their payloads are
	// large.
	Limit int
	// Before asks for the page that ends before this history position. When it is 0, the pages follow one another.
	Before int64
}

// History reads a page of the events the room keeps (keep: true on the server), backwards. A page holds the kept events that
// were sent to this player, oldest first; they are returned, not passed to the event handlers. The options may be nil.
//
// Without a position the pages follow one another: the first call returns the kept events just before the ones this room has
// given the app since it joined, and each further call the page before that, so nothing is returned twice. After a snapshot
// with HistoryGap the calls start again just before the events that were replayed with it.
//
// It fails with the errors of [Room.Request], and with the context's error when that ended first.
func (r *Room) History(ctx context.Context, options *HistoryOptions) (HistoryPage, error) {
	return r.core.history(ctx, options)
}

// Sync checks this room against the server now, instead of waiting for the next automatic check.
func (r *Room) Sync(ctx context.Context) error {
	return r.core.syncNow(ctx)
}

// Leave stops following the room on this connection. The player stays a member until the server's grace period ends. The
// room is over for this client at once; the context ends only the wait for the server's answer.
func (r *Room) Leave(ctx context.Context) error {
	return r.core.leave(ctx)
}
