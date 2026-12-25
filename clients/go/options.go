package grainwire

import (
	"context"
	"crypto/rand"
	"crypto/tls"
	"encoding/hex"
	"fmt"
	"net/url"
	"strings"
	"time"
)

// maxRequestTimeout is well within the 10 minutes a server remembers a command id for. A command that is sent again later than
// that would run a second time.
const maxRequestTimeout = 5 * time.Minute

const (
	// A server refuses a client that takes less.
	leastIncomingMessageBytes = 4096
	// The largest packet there can be in MQTT.
	mostIncomingMessageBytes    = 268_435_460
	defaultIncomingMessageBytes = 1 << 20
)

// Options are the options of [Connect]. A field with its zero value has the default that its comment names.
type Options struct {
	// Token returns the access token. It is called for every attempt to connect, so that each one has a token that is still
	// valid. An error fails the first connection, and makes a later one try again. The context ends when the attempt is given
	// up. Without it the client sends no password.
	Token func(ctx context.Context) (string, error)

	// Username is the MQTT user name: "token" by default. What it means is up to the server's authenticator.
	Username string

	// ClientID is the MQTT client id; a random one by default.
	ClientID string

	// UserChannel adds the handlers of the user channel before the first connection, so that they miss nothing.
	UserChannel func(user *UserChannel)

	// TLSConfig says how a wss:// address is trusted; as the system does by default.
	TLSConfig *tls.Config

	// SyncInterval is how long a room may be silent before it is checked against the server: 15 s by default.
	SyncInterval time.Duration

	// GapWait is how long to wait for a missing event before asking for a snapshot: 250 ms by default.
	GapWait time.Duration

	// RequestTimeout is how long a request waits for a reply before it fails with an [OutcomeUnknownError]: 15 s by default,
	// 5 minutes at most. It is sent again until then, and the server remembers a command for 10 minutes only. The context of a
	// call can end the wait sooner, not later.
	RequestTimeout time.Duration

	// RetryInterval is how often a request without a reply is sent again, with the same command id: 3 s by default.
	RetryInterval time.Duration

	// ReconnectDelay is the wait before the first try to reconnect: 500 ms by default. It doubles with every try, up to
	// MaxReconnectDelay, and starts again once a connection has lasted as long as MaxReconnectDelay, or when the server closed
	// it because its token expired.
	ReconnectDelay time.Duration

	// MaxReconnectDelay is the longest wait between two tries to reconnect: 15 s by default.
	MaxReconnectDelay time.Duration

	// ConnectTimeout is how long one attempt to connect may take, the token included: 10 s by default.
	ConnectTimeout time.Duration

	// CommandQoS is the MQTT quality of service requests are published with: 1, the default, or 2. A level holds inside one
	// connection only: a higher one costs more packets and adds no guarantee across reconnects, which come from command ids
	// and sequence numbers.
	CommandQoS int

	// InboxQoS is the highest MQTT quality of service the server may deliver at: 0, the default, to 2. See CommandQoS.
	InboxQoS int

	// MaxPendingHandlerCalls is how many handler calls may wait for the app: 1,000 by default. Once this many wait, a room
	// skips ahead: it calls no handlers for its events until the app has caught up, and then carries on from a fresh
	// snapshot, as after a reconnect. Events the room keeps are not lost: they are replayed before that snapshot.
	MaxPendingHandlerCalls int

	// MaxIncomingMessageBytes is the largest MQTT packet the client accepts, which bounds the largest snapshot, event or reply:
	// 1 MiB by default, from 4,096 to 268,435,460 bytes. The server is told the limit. A larger packet ends the connection, and
	// the client reconnects as after any other loss. The messages that wait for a slow app have 16 times as many bytes at
	// most, and so have the events of a room that wait for a missing one.
	MaxIncomingMessageBytes int
}

// withDefaults returns a copy of the options that is complete, or says which of them the client does not take.
func (o *Options) withDefaults(address string) (*Options, error) {
	var options Options
	if o != nil {
		options = *o
	}
	if u, err := url.Parse(address); err != nil || (u.Scheme != "ws" && u.Scheme != "wss") || u.Hostname() == "" {
		return nil, fmt.Errorf("grainwire: the address must be a ws:// or wss:// one, not %q", address)
	}
	options.Username = orDefault(options.Username, "token")
	options.ClientID = orDefault(options.ClientID, newID())
	if options.CommandQoS == 0 {
		options.CommandQoS = 1
	}
	if options.MaxPendingHandlerCalls == 0 {
		options.MaxPendingHandlerCalls = 1000
	}
	if options.MaxIncomingMessageBytes == 0 {
		options.MaxIncomingMessageBytes = defaultIncomingMessageBytes
	}

	for _, option := range []struct {
		name     string
		value    *time.Duration
		standard time.Duration
	}{
		{"SyncInterval", &options.SyncInterval, 15 * time.Second},
		{"GapWait", &options.GapWait, 250 * time.Millisecond},
		{"RequestTimeout", &options.RequestTimeout, 15 * time.Second},
		{"RetryInterval", &options.RetryInterval, 3 * time.Second},
		{"ReconnectDelay", &options.ReconnectDelay, 500 * time.Millisecond},
		{"MaxReconnectDelay", &options.MaxReconnectDelay, 15 * time.Second},
		{"ConnectTimeout", &options.ConnectTimeout, 10 * time.Second},
	} {
		if *option.value == 0 {
			*option.value = option.standard
		}
		if *option.value < time.Millisecond {
			return nil, fmt.Errorf("grainwire: %s must be a millisecond or more, not %v", option.name, *option.value)
		}
		// A year stands for any longer wait.
		*option.value = min(*option.value, 365*24*time.Hour)
	}

	switch {
	case options.RequestTimeout > maxRequestTimeout:
		return nil, fmt.Errorf("grainwire: RequestTimeout must be 5 minutes or less, not %v", options.RequestTimeout)
	case options.CommandQoS < 1 || options.CommandQoS > 2:
		return nil, fmt.Errorf("grainwire: CommandQoS must be 1 or 2, not %d", options.CommandQoS)
	case options.InboxQoS < 0 || options.InboxQoS > 2:
		return nil, fmt.Errorf("grainwire: InboxQoS must be 0, 1 or 2, not %d", options.InboxQoS)
	case options.MaxPendingHandlerCalls < 1:
		return nil, fmt.Errorf("grainwire: MaxPendingHandlerCalls must be positive, not %d", options.MaxPendingHandlerCalls)
	case options.MaxIncomingMessageBytes < leastIncomingMessageBytes || options.MaxIncomingMessageBytes > mostIncomingMessageBytes:
		return nil, fmt.Errorf("grainwire: MaxIncomingMessageBytes must be %d to %d, not %d",
			leastIncomingMessageBytes, mostIncomingMessageBytes, options.MaxIncomingMessageBytes)
	}
	return &options, nil
}

// maxWaitingBytes is how many bytes may wait for the app, and in each room for a missing event: a few of the largest
// messages, so that one of them never fills it alone.
func (o *Options) maxWaitingBytes() int64 {
	return 16 * int64(o.MaxIncomingMessageBytes)
}

// newID returns 32 random hexadecimal digits.
func newID() string {
	var id [16]byte
	rand.Read(id[:])
	return hex.EncodeToString(id[:])
}

// requireName checks a room's type or id, or the name of a command. They follow the same rule as in the other clients; the
// server would refuse anything else.
func requireName(kind, name string) error {
	isOther := func(c rune) bool {
		return (c < 'a' || c > 'z') && (c < 'A' || c > 'Z') && (c < '0' || c > '9') && !strings.ContainsRune("_.~-", c)
	}
	if name == "" || len(name) > 128 || strings.ContainsFunc(name, isOther) {
		return fmt.Errorf("grainwire: %s must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-', not %q", kind, name)
	}
	return nil
}
