package grainwire

import "time"

const (
	// How many commands may wait for a reply at the same time, and how many pages of a room's history.
	maxPending = 1000
	// How long a leave waits for its reply.
	leaveTimeout = 5 * time.Second
)

// requestKind says what a request is for.
type requestKind int

const (
	joinRequest requestKind = iota
	syncRequest
	leaveRequest
	commandRequest
)

// outcome is how a request ended: with the reply, whatever its status, or with why there is none.
type outcome struct {
	reply *replyMessage
	err   error
}

// pendingRequest is a request that waits for its reply.
type pendingRequest struct {
	cmd string
	// Counts the requests of the client, so the oldest has the lowest.
	number int
	kind   requestKind
	// The key of the room it is for.
	room       string
	topic      string
	payload    []byte
	deadline   time.Duration
	lastSentAt time.Duration
	// Called once.
	done func(outcome)

	// True once the request was handed to a connection: the server may have it, whatever happened to that connection.
	mayHaveArrived bool
	// The number of the connection the request was last sent on. It is 0 when it was not sent, or when the gateway said that
	// it did nothing with it: it is then to be sent as soon as its room is joined.
	sentOn int
}
