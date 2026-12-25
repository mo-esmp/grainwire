package grainwire

import (
	"errors"
	"fmt"
)

// ErrNotConnected means that a request was not sent because there is no connection right now, or, for [Room.Send], because
// the room has not been joined again yet after a reconnect.
var ErrNotConnected = errors.New("grainwire: not connected")

// ErrNotSent means that a request was not sent, and that sending it again at once would not help: the server takes no message
// at the MQTT quality of service that Options.CommandQoS asks for, too many requests are waiting for their reply already, or
// too many messages wait for a slow connection. Nothing changed. The error that wraps it says which.
var ErrNotSent = errors.New("grainwire: not sent")

// RejectedError means that the room refused the request. Nothing changed.
type RejectedError struct {
	// Code is the room's code for the refusal: "rejected", or one of the app's own.
	Code string
	// Reason is the room's words for it, when it gave any.
	Reason string
}

func (e *RejectedError) Error() string {
	return "grainwire: rejected: " + describe(e.Code, e.Reason)
}

// RoomError means that the request could not be processed. Nothing changed.
type RoomError struct {
	// Code says what went wrong, such as "room-not-found" or "handler-error".
	Code string
	// Reason says more about it, when the server gave any.
	Reason string
}

func (e *RoomError) Error() string {
	return "grainwire: " + describe(e.Code, e.Reason)
}

// OutcomeUnknownError means that no reply arrived in time, or before the caller's context ended or the client was closed. The
// command may or may not have been applied: this is not a rejection. The room's next snapshot or events will show what
// happened.
//
// When it was the context that ended, it wraps the context's error.
type OutcomeUnknownError struct {
	// CommandID is the id of the command. The server's logs name it.
	CommandID string

	cause error
}

func (e *OutcomeUnknownError) Error() string {
	if e.cause != nil {
		return fmt.Sprintf("grainwire: the outcome of the request is unknown: %v", e.cause)
	}
	return "grainwire: the outcome of the request is unknown: no reply arrived"
}

// Unwrap returns the error of the context that ended the wait, if one did.
func (e *OutcomeUnknownError) Unwrap() error {
	return e.cause
}

// RoomClosedError means that the room is closed for this client.
type RoomClosedError struct {
	// Reason is why it closed.
	Reason ClosedReason
}

func (e *RoomClosedError) Error() string {
	return fmt.Sprintf("grainwire: the room is closed (%s)", e.Reason)
}

// ConnectError means that the connection could not be made: the server refused it, did not answer, or speaks another version
// of the protocol.
type ConnectError struct {
	// ReasonCode is the MQTT reason code of a refusal by the server; 0 when it was not the server that refused.
	ReasonCode int

	message string
	cause   error
}

func (e *ConnectError) Error() string {
	if e.cause != nil {
		return fmt.Sprintf("grainwire: %s: %v", e.message, e.cause)
	}
	return "grainwire: " + e.message
}

// Unwrap returns what went wrong on this side, if anything did.
func (e *ConnectError) Unwrap() error {
	return e.cause
}

func describe(code, reason string) string {
	if reason == "" {
		return code
	}
	return fmt.Sprintf("%s (%s)", reason, code)
}
