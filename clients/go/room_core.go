package grainwire

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"slices"
	"time"
)

const (
	// How long a sync waits for its answer.
	syncTimeout = 5 * time.Second
	// The least time between two syncs while the room is behind.
	syncRetry = 2 * time.Second
	// How long a room that skipped events waits for its snapshot before it asks again.
	snapshotRetry = 2 * time.Second
	// The most events a page of history can have.
	maxPage = 100
)

// roomCore is a room this client has joined, or is joining. Room and UserChannel are what the app sees of it. The client's
// lock guards it: see core.
type roomCore struct {
	// What the app sees of it, unless it is the user channel.
	room     *Room
	client   *core
	key      string
	joinData json.RawMessage
	// True for the user channel: a room that never ends for the client. Whatever takes it away on the server, the client
	// joins it again, and the server creates it anew if it has to.
	isPermanent bool
	engine      *orderingEngine

	// What the app sees of the room. The slices are replaced, not changed: the app may have them.
	view    json.RawMessage
	members []Member
	you     Member
	// The least the members take in a message.
	membersSize int
	// Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too.
	historyGap bool
	// Why the room ended for this client; empty while it has not.
	closedReason ClosedReason

	eventHandlers    map[string]*handlers[Event]
	anyHandlers      handlers[Event]
	snapshotHandlers handlers[Snapshot]
	presenceHandlers handlers[Member]
	closedHandlers   handlers[ClosedInfo]

	// True while this connection is joined to the room on the server, as far as the client knows.
	isAttached bool
	// A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next.
	isAccepted bool
	joinedOnce bool
	// The user channel was taken away on the server: its place is no use in the channel that replaces it.
	placeLost    bool
	readyWaiters []*readyWaiter

	// The rejoin that is under way: what to call when it is over.
	isRejoining   bool
	rejoinWaiters []func()
	rejoinDelay   time.Duration
	// When a join that failed is tried again, if it is.
	willRejoin   bool
	nextRejoinAt time.Duration

	// Closed when the sync that is under way is over; nil when there is none.
	syncing chan struct{}
	// The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a join).
	// The sync goes out as soon as the join is over.
	syncOnceJoined bool

	// True while the app's handlers are too far behind for this room's calls to be queued. The room asks for a snapshot once
	// they have caught up.
	isSkipping      bool
	hasAskedAfresh  bool
	snapshotAskedAt time.Duration

	// Where history continues without a position: the page ends before this history position. It is the oldest kept event the
	// app has been given in the incarnation named beside it.
	pageBefore      int64
	pageIncarnation string
	// Counts the times a snapshot set pageBefore anew. A page asked for before such a reset does not move it afterwards.
	pageResets int
	// The calls that page without a position, the one that is under way first. They take turns, so that each reads pageBefore
	// after the one before has moved it: two at once would ask for the same page.
	pages []func()
}

type readyWaiter struct {
	deadline  time.Duration
	commandID string
	// Called with nil once the first snapshot has been processed, or with why there is none.
	done func(error)
}

func newRoomCore(client *core, key string, joinData json.RawMessage) *roomCore {
	r := &roomCore{
		client:   client,
		key:      key,
		joinData: joinData,
		engine: newOrderingEngine(orderingOptions{
			gapWait: client.options.GapWait, syncInterval: client.options.SyncInterval, syncRetry: syncRetry, maxBuffered: 2000,
			maxBufferedBytes: client.options.maxWaitingBytes(),
		}, client.now()),
		eventHandlers: map[string]*handlers[Event]{},
		rejoinDelay:   client.options.ReconnectDelay,
	}
	r.room = &Room{r}
	return r
}

func (r *roomCore) isClosed() bool {
	return r.closedReason != ""
}

// takesCommands is true when the server takes a command from this connection now, as far as the client knows. A handler that
// is given the snapshot of a join can send at once: the snapshot comes before the reply.
func (r *roomCore) takesCommands() bool {
	return r.isAttached || r.isAccepted
}

// needsRejoin is true once the server has accepted a join, also while the first snapshot is still on its way. The user
// channel is joined on every connection.
func (r *roomCore) needsRejoin() bool {
	return !r.isClosed() && !r.isAttached && (r.joinedOnce || r.isPermanent)
}

// What the app calls. These methods are called without the lock, and wait.

func (r *roomCore) request(ctx context.Context, name string, data any) (json.RawMessage, error) {
	encoded, err := encodeCommand(ctx, name, data)
	if err != nil {
		return nil, err
	}
	r.client.Lock()
	if err := r.requireOpen(); err != nil {
		r.client.Unlock()
		return nil, err
	}
	over := make(chan outcome, 1)
	request := r.client.request(commandRequest, r.key, "cmd/"+name, r.client.options.RequestTimeout,
		requestBody{RI: r.engine.stream.ri, D: encoded}, func(result outcome) {
			result.err = r.errorOf(result)
			over <- result
		})
	r.client.Unlock()

	var result outcome
	select {
	case result = <-over:
	case <-ctx.Done():
		r.client.Lock()
		r.client.abandon(request, ctx.Err())
		r.client.Unlock()
		result = <-over // the reply, when it came first
	}
	if result.err != nil {
		return nil, result.err
	}
	return result.reply.data, nil
}

func (r *roomCore) send(name string, data any) error {
	encoded, err := encodeCommand(context.Background(), name, data)
	if err != nil {
		return err
	}
	r.client.Lock()
	defer r.client.Unlock()
	if err := r.requireOpen(); err != nil {
		return err
	}
	return r.client.send(r, "cmd/"+name, requestBody{RI: r.engine.stream.ri, D: encoded})
}

func encodeCommand(ctx context.Context, name string, data any) (json.RawMessage, error) {
	if err := requireName("the name of a command", name); err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	return encode("the data of "+name, data)
}

func (r *roomCore) syncNow(ctx context.Context) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	r.client.Lock()
	if err := r.requireOpen(); err != nil {
		r.client.Unlock()
		return err
	}
	over := r.sync(false)
	r.client.Unlock()
	return wait(ctx, over)
}

func (r *roomCore) leave(ctx context.Context) error {
	r.client.Lock()
	wasOpen := !r.isClosed()
	r.close(ClosedInfo{Reason: ReasonLeft}, false)
	if !wasOpen || !r.client.isConnected() {
		r.client.Unlock()
		return nil
	}
	over := make(chan struct{})
	// Whatever the outcome: the connection may be gone, and the seat goes with the grace period then.
	r.client.request(leaveRequest, r.key, "sys/leave", leaveTimeout, requestBody{}, func(outcome) { close(over) })
	r.client.Unlock()
	return wait(ctx, over)
}

func wait(ctx context.Context, over <-chan struct{}) error {
	select {
	case <-over:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

// waitUntilReady waits for the user channel's first snapshot: pages without a position continue from where it starts. Where
// the server offers no channel, none would come.
func (r *roomCore) waitUntilReady(ctx context.Context) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	r.client.Lock()
	if !r.client.isConnected() || !r.client.userChannelOffered {
		r.client.Unlock()
		return ErrNotConnected
	}
	over := make(chan error, 1)
	waiter := r.whenReady("", func(err error) { over <- err })
	r.client.Unlock()
	select {
	case err := <-over:
		return err
	case <-ctx.Done():
		// Without this, calls that were given up would pile up here until the snapshot arrives.
		r.client.Lock()
		defer r.client.Unlock()
		r.readyWaiters = slices.DeleteFunc(r.readyWaiters, func(other *readyWaiter) bool { return other == waiter })
		return ctx.Err()
	}
}

func (r *roomCore) history(ctx context.Context, options *HistoryOptions) (HistoryPage, error) {
	var asked HistoryOptions
	if options != nil {
		asked = *options
	}
	if asked.Limit < 0 || asked.Limit > maxPage {
		return HistoryPage{}, fmt.Errorf("grainwire: Limit must be 1 to %d, not %d", maxPage, asked.Limit)
	}
	if asked.Before < 0 {
		return HistoryPage{}, fmt.Errorf("grainwire: Before must be positive, not %d", asked.Before)
	}
	if err := ctx.Err(); err != nil {
		return HistoryPage{}, err
	}

	r.client.Lock()
	if err := r.requireOpen(); err != nil {
		r.client.Unlock()
		return HistoryPage{}, err
	}
	call := &historyCall{asked: asked, result: make(chan historyResult, 1)}
	switch {
	case asked.Before != 0:
		// A page from a position the app names depends on no other page.
		r.readPage(call, func() {})
	case len(r.pages) >= maxPending:
		r.client.Unlock()
		return HistoryPage{}, fmt.Errorf("%w: %d pages are waiting already", ErrNotSent, maxPending)
	default:
		// Pages without a position follow one another, so the calls take turns: each starts when the one before it is over,
		// whatever its outcome.
		r.pages = append(r.pages, func() { r.startPage(call) })
		if len(r.pages) == 1 {
			r.pages[0]()
		}
	}
	r.client.Unlock()

	select {
	case result := <-call.result:
		return result.page, result.err
	case <-ctx.Done():
		r.client.Lock()
		defer r.client.Unlock()
		call.isGivenUp = true
		if call.request != nil {
			r.client.abandon(call.request, ctx.Err())
		}
		return HistoryPage{}, ctx.Err()
	}
}

// historyCall is a call of the app that waits for a page.
type historyCall struct {
	asked HistoryOptions
	// Nil until it is the call's turn.
	request   *pendingRequest
	isGivenUp bool
	result    chan historyResult
}

type historyResult struct {
	page HistoryPage
	err  error
}

// startPage is for a call whose turn it is.
func (r *roomCore) startPage(call *historyCall) {
	if call.isGivenUp {
		r.nextPage()
	} else if err := r.requireOpen(); err != nil {
		call.result <- historyResult{err: err}
		r.nextPage()
	} else {
		r.readPage(call, r.nextPage)
	}
}

func (r *roomCore) nextPage() {
	r.pages = r.pages[1:]
	if len(r.pages) > 0 {
		// Not called from here: when a thousand pages fail one after the other, each would start the next on top of its own
		// stack.
		r.client.soon(r.pages[0])
	}
}

func (r *roomCore) readPage(call *historyCall, over func()) {
	// Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
	ri := r.engine.stream.ri
	before := call.asked.Before
	continues := before == 0 && ri != "" && r.pageIncarnation == ri
	if continues {
		before = r.pageBefore
	}
	resets := r.pageResets

	call.request = r.client.request(commandRequest, r.key, "sys/history", r.client.options.RequestTimeout,
		requestBody{RI: ri, Before: before, Limit: call.asked.Limit}, func(result outcome) {
			if err := r.errorOf(result); err != nil {
				call.result <- historyResult{err: err}
				over()
				return
			}
			reply := result.reply
			page := HistoryPage{Events: make([]Event, len(reply.events)), More: reply.next != 0}
			for i, kept := range reply.events {
				page.Events[i] = Event{Name: kept.T, Data: kept.D, HistoryPosition: kept.H}
			}
			// A snapshot that set the starting point anew while this page was on its way wins: the page is returned, and does
			// not move where the next ones continue.
			if continues && r.pageResets == resets {
				if reply.next != 0 {
					r.pageBefore = reply.next
				} else if len(reply.events) > 0 {
					r.pageBefore = reply.events[0].H
				}
			}
			call.result <- historyResult{page: page}
			over()
		})
}

// errorOf is the error a command ended with, if any. Some also mean that the room is gone.
func (r *roomCore) errorOf(result outcome) error {
	if result.err != nil {
		return result.err
	}
	if result.reply.status == "error" {
		switch result.reply.code {
		case "room-not-found", "stale-room":
			r.close(ClosedInfo{Reason: ReasonLost}, true)
		case "not-member":
			r.close(ClosedInfo{Reason: ReasonRemoved}, true)
		}
	}
	return result.reply.err()
}

func (r *roomCore) requireOpen() error {
	if r.isClosed() {
		return &RoomClosedError{Reason: r.closedReason}
	}
	if !r.client.isConnected() {
		return ErrNotConnected
	}
	return nil
}

// Handlers

// addHandler adds a handler, without the lock, and returns what takes it away again.
func addHandler[T any](c *core, handlers *handlers[T], call func(T)) (remove func()) {
	c.Lock()
	defer c.Unlock()
	added := handlers.add(call)
	return func() {
		c.Lock()
		defer c.Unlock()
		handlers.remove(added)
	}
}

func (r *roomCore) onEvent(name string, call func(Event)) (remove func()) {
	r.client.Lock()
	named := r.eventHandlers[name]
	if named == nil {
		named = new(handlers[Event])
		r.eventHandlers[name] = named
	}
	r.client.Unlock()
	return addHandler(r.client, named, call)
}

// onSnapshot adds a handler. A room that has a snapshot already calls it with that one first.
func (r *roomCore) onSnapshot(call func(Snapshot)) (remove func()) {
	r.client.Lock()
	defer r.client.Unlock()
	added := r.snapshotHandlers.add(call)
	if r.engine.isReady() && !r.isClosed() {
		added.queue(&r.client.handlers, r.snapshot(), 0)
	}
	return func() {
		r.client.Lock()
		defer r.client.Unlock()
		r.snapshotHandlers.remove(added)
	}
}

func (r *roomCore) snapshot() Snapshot {
	return Snapshot{View: r.view, Members: r.members, You: r.you, HistoryGap: r.historyGap}
}

// removeHandlers lets go of the app's handlers once nothing is left to call them for. They often hold the room itself.
func (r *roomCore) removeHandlers() {
	for _, named := range r.eventHandlers {
		*named = nil
	}
	r.anyHandlers = nil
	r.snapshotHandlers = nil
	r.presenceHandlers = nil
	r.closedHandlers = nil
}

// Joining

// joined is for when the server has accepted a join.
func (r *roomCore) joined() {
	client := r.client
	r.isAttached = true
	r.placeLost = false
	r.joinedOnce = true
	r.rejoinDelay = client.options.ReconnectDelay
	r.willRejoin = false
	r.engine.expectBaseline(client.now())
	r.watchEngine()
	// What waited for the room goes out now, under its original command ids.
	client.sendWaitingCommands(r.key)
	if r.syncOnceJoined {
		r.syncOnceJoined = false
		r.sync(false)
	}
}

// whenReady calls done once the first snapshot has been processed: with nil, with a RoomClosedError when the room closes
// first, or with an OutcomeUnknownError when no snapshot arrives within the request timeout. It returns what waits for that, or
// nil when done was called already.
func (r *roomCore) whenReady(commandID string, done func(error)) *readyWaiter {
	switch {
	case r.engine.isReady():
		done(nil)
	case r.isClosed():
		done(&RoomClosedError{Reason: r.closedReason})
	default:
		deadline := r.client.now() + r.client.options.RequestTimeout
		waiter := &readyWaiter{deadline, commandID, done}
		r.readyWaiters = append(r.readyWaiters, waiter)
		r.client.wake(deadline)
		return waiter
	}
	return nil
}

func (r *roomCore) finishReadyWaiters(err error) {
	waiters := r.readyWaiters
	r.readyWaiters = nil
	for _, waiter := range waiters {
		waiter.done(err)
	}
}

// Joining again

func (r *roomCore) disconnected() {
	r.detach()
	r.willRejoin = false     // the reconnect joins again
	r.syncOnceJoined = false // and that join names the place
}

func (r *roomCore) detach() {
	r.isAttached = false
	r.isAccepted = false
}

// rejoin joins again after a reconnect, and calls done when that attempt is over, whatever its outcome. The server keeps the
// seat and sends a fresh snapshot.
func (r *roomCore) rejoin(done func()) {
	// A server that does not offer the user channel would refuse its join: the channel waits for one that does.
	if r.isClosed() || (r.isPermanent && !r.client.userChannelOffered) {
		call(done)
		return
	}
	r.rejoinWaiters = append(r.rejoinWaiters, done)
	if r.isRejoining {
		return
	}
	r.isRejoining = true

	// The room is told where this client is in its history, so that the snapshot of the join carries the kept events it
	// missed. A client that has seen no kept event names no place.
	create := false
	body := requestBody{Create: &create, Data: r.joinData}
	position := r.engine.current()
	if position.h != nil {
		body.RI, body.H = position.ri, position.h
	}
	if r.isPermanent {
		// The user channel always names a place, so that it gets every notice kept while it was away. Without one (a new
		// client, or a channel that was taken away) it is 0: everything the channel still keeps.
		if r.placeLost {
			position = streamPosition{}
		}
		body.RI, body.H = position.ri, position.h
		if body.H == nil {
			body.H = new(int64)
		}
	}

	r.client.request(joinRequest, r.key, "sys/join", r.client.options.RequestTimeout, body, func(result outcome) {
		r.rejoinAnswered(result)
		waiters := r.rejoinWaiters
		r.rejoinWaiters = nil
		r.isRejoining = false
		for _, waiter := range waiters {
			call(waiter)
		}
	})
}

func call(done func()) {
	if done != nil {
		done()
	}
}

func (r *roomCore) rejoinAnswered(result outcome) {
	switch reply := result.reply; {
	case errors.Is(result.err, ErrNotSent):
		// This connection will never take the join: its QoS is more than the server accepts. Another try on it could not
		// succeed, and each one would make a new request only to fail it. The room stays as it is, and the next connection,
		// whose server may accept more, joins again.
	case result.err != nil:
		// No reply in time. If the connection is gone, the reconnect joins again; if it is up, the room tries again later.
		r.rejoinLater()
	case reply.status == "ok":
		r.joined()
	case reply.code == "room-not-found":
		r.close(ClosedInfo{Reason: ReasonLost}, true)
	case reply.status == "rejected" || reply.code == "not-member":
		r.close(ClosedInfo{Reason: ReasonRemoved, Message: reply.reason}, true)
	default:
		// "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
		r.rejoinLater()
	}
}

// rejoinLater schedules another join, a little later each time.
func (r *roomCore) rejoinLater() {
	if r.isClosed() || r.isAttached || !r.client.isConnected() {
		return
	}
	r.willRejoin = true
	r.nextRejoinAt = r.client.now() + r.client.spread(r.rejoinDelay)
	r.rejoinDelay = min(r.rejoinDelay*2, r.client.options.MaxReconnectDelay)
	r.client.wake(r.nextRejoinAt)
}

// notJoined is for when the gateway answered a command with "not-joined": it does not know this connection is in the room.
// The room joins again, unless a join is already waiting for its next try. Its commands are sent again once it is back.
func (r *roomCore) notJoined() {
	// Detached, so that a join which fails for a passing reason is tried again (see rejoinLater).
	r.detach()
	if !r.willRejoin {
		r.rejoin(nil)
	}
}

// The end of a room

func (r *roomCore) close(info ClosedInfo, notify bool) {
	if r.isClosed() {
		return
	}
	r.detach()
	if r.isPermanent {
		// Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates it anew.
		// Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new one's kept
		// notices from the start.
		r.placeLost = true
		r.rejoinLater()
		return
	}

	r.closedReason = info.Reason
	r.client.forget(r)
	r.finishReadyWaiters(&RoomClosedError{Reason: info.Reason})
	if notify {
		r.closedHandlers.queue(&r.client.handlers, info, 0)
	}
	r.removeHandlers()
}

// What arrives

func (r *roomCore) receive(message message) {
	now := r.client.now()
	switch {
	case message.event != nil:
		r.apply(r.engine.receiveEvent(message.event, now))
	case message.snapshot != nil:
		if r.client.isConnected() {
			r.isAccepted = true
		}
		r.apply(r.engine.receiveSnapshot(message.snapshot, now))
	default:
		r.close(*message.closed, true)
	}
}

func (r *roomCore) apply(actions []orderingAction) {
	for _, action := range actions {
		switch {
		case action.event != nil:
			r.give(action.event)
		case action.snapshot != nil:
			r.show(action.snapshot)
		case r.isAttached:
			// The engine wants the room asked now. If a sync is already on its way, it asks again on a later tick.
			r.sync(false)
		default:
			// In the middle of a join the gateway would refuse a sync, so it waits for the join to end.
			r.syncOnceJoined = true
		}
	}
	r.watchEngine()
}

// watchEngine is for when the engine may want to be asked sooner than before.
func (r *roomCore) watchEngine() {
	if moment, ok := r.engine.nextTick(); ok && r.isAttached {
		r.client.wake(moment)
	}
}

func (r *roomCore) show(applied *appliedSnapshot) {
	r.view = applied.view
	r.members = applied.members
	r.membersSize = 0
	for _, member := range r.members {
		r.membersSize += sizeOf(member)
	}
	r.you = applied.you
	r.historyGap = applied.historyGap
	r.finishReadyWaiters(nil)

	// Pages of history asked for without a position end before what the app has been given: after a first snapshot, a new
	// incarnation or a gap, that is where this snapshot's events begin.
	if r.pageIncarnation != applied.ri || applied.historyGap {
		r.pageResets++
		r.pageIncarnation = applied.ri
		r.pageBefore = applied.h + 1
		if len(applied.replayed) > 0 {
			r.pageBefore = applied.replayed[0].H
		}
	}

	// The kept events the app missed come first, then the state as it is now. They are queued together or not at all.
	queue := &r.client.handlers
	calls := len(r.snapshotHandlers)
	for _, kept := range applied.replayed {
		calls += r.handlerCount(kept.T)
	}
	r.isSkipping = !queue.hasRoom(max(calls, 1), applied.size)
	if r.isSkipping {
		// Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and told of no gap
		// leaves no debt: naming an older place for it would replay events the client never missed.
		if len(applied.replayed) > 0 || applied.historyGap {
			r.engine.historyNotGiven(applied.place + 1)
		}
		r.startSkipping()
		return
	}

	r.hasAskedAfresh = false
	share := shareOf(applied.size, calls)
	for _, kept := range applied.replayed {
		r.queue(Event{Name: kept.T, Data: kept.D, HistoryPosition: kept.H, Replayed: true}, share)
	}
	r.snapshotHandlers.queue(queue, r.snapshot(), share)
}

func (r *roomCore) give(event *eventMessage) {
	if event.name == presenceEvent {
		member, ok := readMember(event.data)
		if !ok {
			return
		}
		r.keep(member)
		if calls := len(r.presenceHandlers); r.canCallHandlers(calls, event.size) {
			r.presenceHandlers.queue(&r.client.handlers, member, shareOf(event.size, calls))
		}
	} else if event.name[0] != '$' {
		if calls := r.handlerCount(event.name); r.canCallHandlers(calls, event.size) {
			r.queue(Event{Name: event.name, Data: event.data, Seq: event.seq, HistoryPosition: event.h}, shareOf(event.size, calls))
		} else if event.h != 0 {
			// The app does not get this event, and is owed it, because the room keeps it: the engine then names a place before
			// it, and the snapshot the room carries on from replays it.
			r.engine.historyNotGiven(event.h)
		}
	}
}

// keep takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the largest
// message the client accepts is none that a room can have: the member is left out of it then, until a snapshot has them.
func (r *roomCore) keep(changed Member) {
	others := make([]Member, 0, len(r.members)+1)
	for _, other := range r.members {
		if other.Player != changed.Player {
			others = append(others, other)
		} else {
			r.membersSize -= sizeOf(other)
		}
	}
	size := sizeOf(changed)
	if changed.Status != StatusLeft && r.membersSize+size <= r.client.options.MaxIncomingMessageBytes {
		others = append(others, changed)
		r.membersSize += size
	}
	r.members = others
	if r.you.Player == changed.Player {
		r.you = changed
	}
}

// sizeOf is the least a member takes in a message: 20 bytes and the texts, in any format.
func sizeOf(member Member) int {
	return 20 + len(member.Player) + len(member.Role)
}

// Calling the app's handlers

func (r *roomCore) handlersOf(event string) handlers[Event] {
	if named := r.eventHandlers[event]; named != nil {
		return *named
	}
	return nil
}

func (r *roomCore) handlerCount(event string) int {
	return len(r.handlersOf(event)) + len(r.anyHandlers)
}

// queue queues the calls of an event's handlers. The share is what each counts for in the queue.
func (r *roomCore) queue(event Event, share int) {
	r.handlersOf(event.Name).queue(&r.client.handlers, event, share)
	r.anyHandlers.queue(&r.client.handlers, event, share)
}

// canCallHandlers says whether the handler calls of one event, of size bytes, may be queued. When the app's handlers are so
// far behind that they may not, the room starts skipping: it keeps following its stream, so its members and its view stay
// current, but calls no handlers until a snapshot can be handed to the app. What the app sees is what it sees after a
// reconnect: events, then a snapshot that carries the effects of the events it missed, then the events after it.
func (r *roomCore) canCallHandlers(calls, size int) bool {
	if r.isSkipping {
		return false
	}
	if calls == 0 || r.client.handlers.hasRoom(calls, size) {
		return true
	}
	r.isSkipping = true
	r.startSkipping()
	return false
}

// startSkipping makes sure that tick is called once the app has caught up.
func (r *roomCore) startSkipping() {
	if r.hasAskedAfresh {
		r.client.wake(r.snapshotAskedAt + snapshotRetry)
	} else if r.client.handlers.hasCaughtUp() {
		r.client.wake(r.client.now())
	}
}

// Time

func (r *roomCore) tick(now time.Duration) {
	var late []*readyWaiter
	r.readyWaiters = slices.DeleteFunc(r.readyWaiters, func(waiter *readyWaiter) bool {
		isLate := now >= waiter.deadline
		if isLate {
			late = append(late, waiter)
		}
		return isLate
	})
	for _, waiter := range late {
		waiter.done(&OutcomeUnknownError{CommandID: waiter.commandID})
	}

	if r.isClosed() || !r.client.isConnected() {
		return
	}
	if r.isAttached {
		// The app has caught up with what was queued: get the state as it is now, and carry on from there.
		// Until then, the queue of handler calls says when that is.
		mayAsk := r.syncing == nil && (!r.hasAskedAfresh || now >= r.snapshotAskedAt+snapshotRetry)
		if r.isSkipping && mayAsk {
			r.hasAskedAfresh = r.client.handlers.hasCaughtUp()
			if r.hasAskedAfresh {
				r.snapshotAskedAt = now
				r.client.wake(now + snapshotRetry)
				r.sync(true)
			}
		}
		r.apply(r.engine.tick(now))
	} else if r.willRejoin && now >= r.nextRejoinAt {
		// A join that failed for a passing reason is tried again while the connection stays up. Without this the room would
		// stay detached, and silently stale, until the connection happened to drop.
		r.willRejoin = false
		r.rejoin(nil)
	}
}

// addDeadlines adds the moments at which tick has something to do next, if nothing arrives before.
func (r *roomCore) addDeadlines(next *earliest) {
	for _, waiter := range r.readyWaiters {
		next.add(waiter.deadline)
	}
	if r.isClosed() || !r.client.isConnected() {
		return
	}
	if r.isAttached {
		if moment, ok := r.engine.nextTick(); ok {
			next.add(moment)
		}
		// Before the first try, the queue of handler calls says when the app has caught up. A sync says when it is over.
		if r.isSkipping && r.hasAskedAfresh && r.syncing == nil {
			next.add(r.snapshotAskedAt + snapshotRetry)
		}
	} else if r.willRejoin {
		next.add(r.nextRejoinAt)
	}
}

// Syncing

// sync asks the server whether the client is where the room is; for a snapshot even when the client has every event, when
// fresh says so. The channel it returns is closed when the sync is over, whatever its outcome. All who ask while one is under
// way share it.
func (r *roomCore) sync(fresh bool) <-chan struct{} {
	over := make(chan struct{})
	if r.isClosed() || !r.isAttached {
		close(over)
		return over
	}
	if r.syncing != nil {
		return r.syncing
	}
	r.syncing = over

	position := r.engine.current()
	if !r.engine.isReady() || fresh {
		position.seq = -1
	}
	body := requestBody{RI: position.ri, SE: position.se, Seq: &position.seq, H: position.h}
	r.client.request(syncRequest, r.key, "sys/sync", syncTimeout, body, func(result outcome) {
		// Without a reply, the engine asks again.
		if result.reply != nil {
			r.syncAnswered(result.reply)
		}
		r.syncing = nil
		close(over)
		// It may have to ask again (see addDeadlines).
		if r.isSkipping {
			r.startSkipping()
		}
	})
	return over
}

func (r *roomCore) syncAnswered(reply *replyMessage) {
	now := r.client.now()
	switch {
	case reply.status == "ok" && reply.code == "in-sync":
		r.apply(r.engine.confirmInSync(now))
	case reply.status == "ok" && reply.code == "resynced":
		r.apply(r.engine.confirmResynced(reply.stream, reply.at, now))
	case reply.code == "room-not-found":
		r.close(ClosedInfo{Reason: ReasonLost}, true)
	case reply.code == "not-member":
		r.close(ClosedInfo{Reason: ReasonRemoved}, true)
	case reply.code == "not-joined":
		r.detach()
		r.rejoin(nil)
	}
}
