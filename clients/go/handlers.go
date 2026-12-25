package grainwire

import (
	"slices"
	"sync"
)

// handlerQueue calls the app's handlers one at a time, in the order they were queued, on a goroutine of its own. However
// slow a handler is, the client keeps reading its connection: what waits for the app waits here, where it is counted.
//
// Everything in it is guarded by the client's lock, which is not held while a handler runs.
type handlerQueue struct {
	lock sync.Locker
	// How many calls may wait. The queue does not enforce it: callers ask hasRoom before they queue the calls of a message
	// that may be skipped, and queue the few that must not be lost (a closure, a state change) regardless.
	limit int
	// Called once after hasCaughtUp was false, when the app has worked off enough.
	onCaughtUp func()

	calls     []handlerCall
	isTelling bool
	isRunning bool
}

type handlerCall struct {
	// Becomes true when the app takes its handler away: it is not called any more then, even for what waits already.
	isRemoved *bool
	call      func()
}

// hasRoom says whether the handler calls of one more message may be queued: they fit under the limit, or nothing is waiting
// (so a message with more handlers than the limit is not held back for good).
func (q *handlerQueue) hasRoom(calls int) bool {
	return len(q.calls) == 0 || len(q.calls)+calls <= q.limit
}

// hasCaughtUp is true once the app has worked off at least half of what may wait. When it has not, onCaughtUp tells once it
// has.
func (q *handlerQueue) hasCaughtUp() bool {
	q.isTelling = len(q.calls) > q.limit/2
	return !q.isTelling
}

func (q *handlerQueue) add(call handlerCall) {
	q.calls = append(q.calls, call)
	if !q.isRunning {
		q.isRunning = true
		go q.run()
	}
}

func (q *handlerQueue) run() {
	q.lock.Lock()
	for len(q.calls) > 0 {
		next := q.calls[0]
		q.calls[0] = handlerCall{} // so that nothing holds on to it
		q.calls = q.calls[1:]
		if q.isTelling && len(q.calls) <= q.limit/2 {
			q.isTelling = false
			q.onCaughtUp()
		}
		if *next.isRemoved {
			continue
		}
		q.lock.Unlock()
		next.call()
		q.lock.Lock()
	}
	q.calls = nil
	q.isRunning = false
	q.lock.Unlock()
}

// handlers are the app's handlers of one kind.
type handlers[T any] []*handler[T]

type handler[T any] struct {
	call      func(T)
	isRemoved bool
}

func (h *handlers[T]) add(call func(T)) *handler[T] {
	added := &handler[T]{call: call}
	*h = append(*h, added)
	return added
}

func (h *handlers[T]) remove(removed *handler[T]) {
	removed.isRemoved = true
	// A new slice: the old one may be read further up the stack.
	*h = slices.DeleteFunc(slices.Clone(*h), func(other *handler[T]) bool { return other == removed })
}

// queue queues a call of every handler.
func (h handlers[T]) queue(q *handlerQueue, value T) {
	for _, handler := range h {
		handler.queue(q, value)
	}
}

func (h *handler[T]) queue(q *handlerQueue, value T) {
	q.add(handlerCall{&h.isRemoved, func() { h.call(value) }})
}
