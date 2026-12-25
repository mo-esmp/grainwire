package grainwire

import (
	"crypto/tls"
	"time"
)

// accepted is what the server said when it accepted a connection.
type accepted struct {
	// The user properties, in the server's order. One can come more than once.
	properties []userProperty
	// The highest QoS the server takes.
	maximumQoS int
}

type userProperty struct {
	name, value string
}

// transportRequest is what a connection is made with.
type transportRequest struct {
	url      string
	clientID string
	// In seconds.
	keepAlive int
	tlsConfig *tls.Config
	// The largest packet to accept, in bytes. A larger one ends the connection.
	maxPacket int
	// Called for one message after the other.
	onMessage func(payload []byte)
	// Called once when an open connection ends and the client did not close it, with the reason code of the server's
	// DISCONNECT, or 0 if it sent none.
	onClosed func(reasonCode int)
}

// connection is one connection to the server, used once. It is what the client needs of a transport: see mqttConnection for
// the one there is. A connection never calls back from within a call of the client.
type connection interface {
	// open waits until the server has accepted the connection. It fails when that cannot be, and when close is called.
	// Without a password none is sent.
	open(username string, password *string) (accepted, error)

	// subscribe waits until the server has answered. It fails when the server refused, and when the connection ends.
	subscribe(topic string, qos int) error

	// publish sends a message without waiting. It is false, and the message is not sent, when limit messages wait for the
	// network or for the server's acknowledgement already. A message with a patience is left out when it takes longer than
	// that until its turn comes; 0 stands for any time.
	publish(topic string, payload []byte, qos, limit int, patience time.Duration) bool

	// probe waits until the server has answered. It fails when the connection ends.
	probe() error

	// close tells the server, and ends the connection or the attempt to make one. It does not wait, and can be called more
	// than once.
	close()

	// wait returns once a connection that was closed is gone. What was sent before has a moment to leave.
	wait()
}
