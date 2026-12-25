package grainwire

import (
	"math"
	"slices"
	"time"
)

const (
	maxRetired = 16
	never      = time.Duration(math.MinInt64 / 2)
)

// orderingOptions are the times and limits of an orderingEngine.
type orderingOptions struct {
	// How long to wait for a missing event before asking the server for a snapshot.
	gapWait time.Duration
	// A room that has been silent this long is checked against the server.
	syncInterval time.Duration
	// The least time between two sync requests while the client is still behind.
	syncRetry time.Duration
	// Events held while waiting for a missing one.
	maxBuffered int
	// The most bytes those events may have. One event is held whatever its size.
	maxBufferedBytes int64
}

// orderingAction is what the client does with something that arrived, or because time has passed: give the app an event,
// give it a snapshot, or, when it has neither, ask the server whether the client is where the room is.
type orderingAction struct {
	event    *eventMessage
	snapshot *appliedSnapshot
}

type appliedSnapshot struct {
	*snapshotMessage
	// The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the
	// snapshot.
	replayed []keptEvent
	// True when kept events may have been missed that are not in replayed.
	historyGap bool
	// The client's place in the room's history before this snapshot. A caller that does not give the app the snapshot and
	// its replayed events passes it, plus one, to historyNotGiven.
	place int64
}

// stream names a room's stream of events: the room's incarnation, and the epoch within it.
type stream struct {
	ri, se string
}

type bufferKey struct {
	stream
	seq int64
}

// streamPosition is how far a client has got in a room's stream, as a sync request names it.
type streamPosition struct {
	stream
	seq int64
	// The client's place in the room's history: the position of the last kept event the app was given. Nil when there is
	// nothing to tell the room: the client has seen no kept event and is not asking for a catch-up.
	h *int64
}

// orderingEngine turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app
// may see: a snapshot, then that player's events in order, each exactly once.
//
// It does no I/O and owns no timers: callers pass in the current time and act on the returned actions. That keeps it
// testable against any network behaviour. It is a port of clients/ts/src/ordering.ts, with the rules for a queue of handler
// calls of the .NET client; the traces in docs/protocol-golden/ordering hold all of them to the same rules. One room has
// one engine.
type orderingEngine struct {
	options orderingOptions
	// The stream the client follows; its zero value before the first snapshot.
	stream   stream
	position int64
	retired  []stream
	// Events that are out of place, and their keys in the order they arrived.
	buffer      map[bufferKey]*eventMessage
	bufferOrder []bufferKey
	// How many bytes those events have.
	bufferedBytes int64
	refused       *snapshotMessage

	isWaiting      bool
	waitingSince   time.Duration
	lastSyncAt     time.Duration
	lastActivityAt time.Duration

	// The position of the newest kept event applied, or of the newest snapshot applied, whichever is later. It belongs to
	// the incarnation the client follows.
	history int64
	// The lowest position of a kept event that was applied here but never given to the app, or 0. See historyNotGiven.
	notGivenFrom int64
	// A snapshot that was held back because applying it could have skipped kept events. See receiveSnapshot.
	held *snapshotMessage
}

func newOrderingEngine(options orderingOptions, now time.Duration) *orderingEngine {
	return &orderingEngine{options: options, lastSyncAt: never, lastActivityAt: now, buffer: map[bufferKey]*eventMessage{}}
}

// place is the client's place in the room's history: the position of the last kept event the app was given.
func (e *orderingEngine) place() int64 {
	if e.notGivenFrom == 0 {
		return e.history
	}
	return min(e.notGivenFrom-1, e.history)
}

// current is what the client has processed so far; sent with a sync request.
func (e *orderingEngine) current() streamPosition {
	position := streamPosition{stream: e.stream, seq: e.position}
	// A room that keeps nothing never sees a place: the client then sends what it sent before rooms kept events.
	if place := e.place(); place > 0 || e.held != nil || e.notGivenFrom != 0 {
		position.h = &place
	}
	return position
}

// isReady says whether the client has a snapshot of the room.
func (e *orderingEngine) isReady() bool {
	return e.stream != stream{}
}

// nextTick is the first moment at which tick asks for a sync if nothing arrives before. It is false when it will not ask.
func (e *orderingEngine) nextTick() (time.Duration, bool) {
	var next earliest
	if e.held != nil {
		next.add(e.lastSyncAt + e.options.syncRetry)
	} else if e.isWaiting {
		next.add(max(e.waitingSince+e.options.gapWait, e.lastSyncAt+e.options.syncRetry))
	}
	if e.isReady() {
		next.add(max(e.lastActivityAt, e.lastSyncAt) + e.options.syncInterval)
	}
	return next.moment, next.isSet
}

// historyNotGiven says that the app was not given the kept events from history position start on, although they were applied
// here: the caller dropped their handler calls. The place the client names to the server goes back to just before them, and
// stays there until a snapshot's catch-up has brought them again.
func (e *orderingEngine) historyNotGiven(start int64) {
	if e.notGivenFrom == 0 || start < e.notGivenFrom {
		e.notGivenFrom = start
	}
}

// expectBaseline is for when a snapshot should have arrived (after a successful join) but may have been lost.
func (e *orderingEngine) expectBaseline(now time.Duration) {
	if !e.isReady() {
		e.wait(now)
	}
}

func (e *orderingEngine) receiveSnapshot(snapshot *snapshotMessage, now time.Duration) []orderingAction {
	e.lastActivityAt = now
	e.refused = nil
	if e.isReady() {
		if snapshot.stream == e.stream {
			// An older baseline of the stream we are already following would move the app backwards.
			if snapshot.at < e.position {
				return nil
			}
		} else if slices.Contains(e.retired, snapshot.stream) {
			// A stream the client has left does not come back, so this snapshot was on its way for a long time. Following it
			// would show the app an old state, and events it already has a second time. It is kept for the one case in which
			// the server says otherwise (see confirmResynced).
			e.refused = snapshot
			return nil
		}

		if e.couldHideKeptEvents(snapshot) {
			// Held back, and the room is asked with the place; its answer carries the catch-up (see confirmInSync for the
			// other answer).
			e.held = snapshot
			e.lastSyncAt = now
			return []orderingAction{{}}
		}
	}
	return e.accept(snapshot, now)
}

func (e *orderingEngine) receiveEvent(event *eventMessage, now time.Duration) []orderingAction {
	e.lastActivityAt = now

	// Out of place are: an event before any snapshot, or from another epoch or incarnation, which can only be placed once a
	// snapshot arrives; and one behind a gap, held to give the missing ones a moment to arrive.
	if event.stream == e.stream {
		if event.seq <= e.position {
			return nil
		}
		if event.seq == e.position+1 {
			e.advance(event)
			actions := []orderingAction{{event: event}}
			if len(e.buffer) > 0 {
				actions = e.drain(actions)
			}
			e.updateWaiting(now)
			return actions
		}
	}

	e.hold(event)
	e.wait(now)
	return nil
}

// confirmInSync is for when the server answered a sync with "in-sync": this stream is the current one and nothing up to seq
// is missing. It returns what to apply: nothing, unless a snapshot was held back for the answer to this sync and can be
// applied now.
func (e *orderingEngine) confirmInSync(now time.Duration) []orderingAction {
	e.lastActivityAt = now

	// Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is current.
	// Keeping it would make the client ask for a sync again and again. Later events of this stream were sent after the
	// server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
	e.dropStale()

	// A snapshot was held back because kept events might have been missed. The server says the client has every event sent to
	// it, so none was: the events in between arrived while the sync was on its way. The snapshot's history position is then
	// the client's place, and the snapshot is applied unless it is older than where the client is by now. Not so while the
	// app is owed kept events it was not given (historyNotGiven): "in sync" speaks of what arrived here, not of what reached
	// the app, and applying the snapshot would write the debt off. The held snapshot is dropped, and the caller's next
	// snapshot, asked for with the place, pays it.
	held := e.held
	e.held = nil
	if held != nil && e.notGivenFrom == 0 && held.stream == e.stream {
		if held.at >= e.position {
			return e.accept(held, now)
		}
		e.history = max(e.history, held.h)
	}

	e.updateWaiting(now)
	return nil
}

// confirmResynced is for when the server answered a sync with "resynced": just before, it sent a snapshot of the stream that
// is current, and the reply says which one (at is nil where the reply names none).
//
// If that very snapshot was refused because it belongs to a stream the client had left, the client was wrong about which of
// the two streams is over (it had followed a late snapshot of an epoch it had never seen), and the snapshot is applied after
// all.
func (e *orderingEngine) confirmResynced(current stream, at *int64, now time.Duration) []orderingAction {
	// That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost, and a late
	// snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot the reply names, and a
	// reply that names none (an older server) overrides nothing. Only the last snapshot to arrive is kept.
	refused := e.refused
	if refused == nil || at == nil || refused.stream != current || refused.at != *at {
		return nil
	}
	if e.couldHideKeptEvents(refused) {
		// The sync named no place, since the client has seen no kept event. The next one does, and tick sends it.
		e.held = refused
		e.refused = nil
		return nil
	}
	return e.accept(refused, now)
}

// tick is for when nextTick has come. It returns a sync when the client should check itself against the server.
func (e *orderingEngine) tick(now time.Duration) []orderingAction {
	if next, ok := e.nextTick(); !ok || now < next {
		return nil
	}
	e.lastSyncAt = now
	return []orderingAction{{}}
}

// couldHideKeptEvents is true for a snapshot without a catch-up whose history has moved past the client's place: the room
// did not know that place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the
// very position the client has reached, and the app was given all of it: then every event sent to this player is here
// already.
func (e *orderingEngine) couldHideKeptEvents(snapshot *snapshotMessage) bool {
	if snapshot.ri != e.stream.ri || snapshot.after != nil || snapshot.h <= e.place() {
		return false
	}
	hasEverything := snapshot.stream == e.stream && snapshot.at == e.position
	return !hasEverything || e.notGivenFrom != 0
}

func (e *orderingEngine) advance(event *eventMessage) {
	e.position = event.seq
	e.history = max(e.history, event.h)
}

func (e *orderingEngine) accept(snapshot *snapshotMessage, now time.Duration) []orderingAction {
	// The place belongs to an incarnation: a room created again under the same id starts its history over.
	isKnown := e.stream.ri == snapshot.ri
	var place int64
	if isKnown {
		place = e.place()
	}

	// Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the catch-up when
	// the room says so, or when the catch-up was computed from a later place than the client's.
	applied := &appliedSnapshot{snapshotMessage: snapshot, place: place}
	if snapshot.after != nil {
		for _, kept := range snapshot.missed {
			if kept.H > place {
				applied.replayed = append(applied.replayed, kept)
			}
		}
		applied.historyGap = snapshot.gap || *snapshot.after > place
	}

	// The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way for a long
	// time says nothing of it. Only another incarnation writes it off.
	if e.notGivenFrom != 0 {
		if isKnown && snapshot.h < e.history {
			e.notGivenFrom = max(e.notGivenFrom, snapshot.h+1)
		} else {
			e.notGivenFrom = 0
		}
	}
	if isKnown {
		e.history = max(e.history, snapshot.h)
	} else {
		e.history = snapshot.h
	}
	e.held = nil

	if e.isReady() && e.stream != snapshot.stream {
		// The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its way for as
		// long as it takes a room to restart that often.
		e.retired = append(e.retired, e.stream)
		if len(e.retired) > maxRetired {
			e.retired = slices.Delete(e.retired, 0, 1)
		}
	}
	e.retired = slices.DeleteFunc(e.retired, func(s stream) bool { return s == snapshot.stream })
	e.refused = nil
	e.stream = snapshot.stream
	e.position = snapshot.at
	e.dropStale()

	actions := e.drain([]orderingAction{{snapshot: applied}})
	e.updateWaiting(now)
	if e.notGivenFrom != 0 {
		// Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
		e.lastSyncAt = now
		actions = append(actions, orderingAction{})
	}
	return actions
}

// dropStale keeps only the held events that can still follow in the current stream.
func (e *orderingEngine) dropStale() {
	e.bufferOrder = slices.DeleteFunc(e.bufferOrder, func(key bufferKey) bool {
		isStale := key.stream != e.stream || key.seq <= e.position
		if isStale {
			e.take(key)
		}
		return isStale
	})
}

// take takes one event out of the buffer, and leaves its key.
func (e *orderingEngine) take(key bufferKey) {
	e.bufferedBytes -= int64(e.buffer[key].size)
	delete(e.buffer, key)
}

func (e *orderingEngine) hold(event *eventMessage) {
	key := bufferKey{event.stream, event.seq}
	if _, ok := e.buffer[key]; ok {
		return
	}
	e.buffer[key] = event
	e.bufferOrder = append(e.bufferOrder, key)
	e.bufferedBytes += int64(event.size)
	for len(e.buffer) > e.options.maxBuffered || e.bufferedBytes > e.options.maxBufferedBytes && len(e.buffer) > 1 {
		e.take(e.bufferOrder[0])
		e.bufferOrder = slices.Delete(e.bufferOrder, 0, 1)
	}
}

func (e *orderingEngine) drain(actions []orderingAction) []orderingAction {
	before := len(e.buffer)
	for {
		key := bufferKey{e.stream, e.position + 1}
		event, ok := e.buffer[key]
		if !ok {
			break
		}
		e.take(key)
		e.advance(event)
		actions = append(actions, orderingAction{event: event})
	}
	if len(e.buffer) < before {
		e.bufferOrder = slices.DeleteFunc(e.bufferOrder, func(key bufferKey) bool { return e.buffer[key] == nil })
	}
	return actions
}

func (e *orderingEngine) updateWaiting(now time.Duration) {
	if len(e.buffer) == 0 {
		e.isWaiting = false
	} else {
		e.wait(now)
	}
}

func (e *orderingEngine) wait(now time.Duration) {
	if !e.isWaiting {
		e.isWaiting = true
		e.waitingSince = now
	}
}

// earliest is the first of the moments added to it.
type earliest struct {
	moment time.Duration
	isSet  bool
}

func (e *earliest) add(moment time.Duration) {
	if !e.isSet || moment < e.moment {
		e.moment, e.isSet = moment, true
	}
}
