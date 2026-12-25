package grainwire

import "context"

// UserChannel is this user's channel: notices the server sends the user outside any room (IRoomCommands.SendToUserAsync on
// the server), such as an invite or a message in a chat the user does not have open. Every connection of the user that has
// the channel open gets them, in order, each once. Get it from [Client.User] or in Options.UserChannel; there is nothing to
// join or leave.
//
// The client joins the channel as part of every connection to a server that offers it. Every join catches up: a new client
// gets the notices the server still keeps for the user, and a client that comes back gets those kept since it left, marked as
// replayed, before newer ones. One catch-up carries at most 100 notices; HistoryGap then says so, and [UserChannel.History]
// reads older ones. The channel never closes for the client: if the server loses it, the client joins again.
//
// Its handlers are called as those of a [Room].
type UserChannel struct {
	core *roomCore
}

// On calls the handler for every notice with this name, in order.
func (u *UserChannel) On(name string, handler func(Event)) (remove func()) {
	return u.core.onEvent(name, handler)
}

// OnAny calls the handler for every notice, in order, after the handlers of the notice's name.
func (u *UserChannel) OnAny(handler func(Event)) (remove func()) {
	return addHandler(u.core.client, &u.core.anyHandlers, handler)
}

// OnSnapshot calls the handler each time the client has (re)joined the channel and caught up: after the first join, after a
// reconnect, and whenever it had to catch up. The snapshot has no view. Notices may have been missed before it; when its
// HistoryGap is true, kept notices were, and [UserChannel.History] reads them. If the channel has caught up already, the
// handler is called first with that.
func (u *UserChannel) OnSnapshot(handler func(Snapshot)) (remove func()) {
	return u.core.onSnapshot(handler)
}

// History reads a page of the notices the server kept for this user (keep: true), backwards, oldest first in the page. They
// are returned, not passed to the handlers. See [Room.History]. It waits for the channel's first snapshot: pages without a
// position continue from where it starts. It fails with [ErrNotConnected] also when the server of the current connection does
// not offer the channel.
func (u *UserChannel) History(ctx context.Context, options *HistoryOptions) (HistoryPage, error) {
	if err := u.core.waitUntilReady(ctx); err != nil {
		return HistoryPage{}, err
	}
	return u.core.history(ctx, options)
}

// Sync checks the channel against the server now, instead of waiting for the next automatic check.
func (u *UserChannel) Sync(ctx context.Context) error {
	return u.core.syncNow(ctx)
}
