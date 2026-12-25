// Package grainwire is the Go client for GrainWire: real-time rooms over MQTT, with each room's state owned by an Orleans
// grain on the server.
//
// [Connect] makes a [Client], which joins rooms with [Client.Join]. A [Room] gives the app its events in order, each exactly
// once, and catches up through a fresh snapshot after a reconnect or a lost message.
//
// # Handlers
//
// The app's handlers are called one at a time, in the order things happened, on a goroutine of the client. They may call
// everything here. Meanwhile the client goes on reading its connection, so a handler can wait for a request of its own; it
// only holds up the handlers after it. When too many calls wait (Options.MaxPendingHandlerCalls), a room skips ahead: it
// calls no handlers until the app has caught up, and then carries on from a fresh snapshot. A panic in a handler is not
// recovered.
//
// Everything here can be used from any goroutine.
package grainwire

import "context"

// Client is a client with a connection to a GrainWire gateway. It keeps the connection up: it reconnects by itself until
// [Client.Close]. Get one with [Connect].
type Client struct {
	core *core
	user *UserChannel
}

// Connect connects to a gateway at a ws:// or wss:// address, such as wss://example.com/mqtt. The options may be nil. It
// fails with a [ConnectError] when the connection cannot be made. The context is for this call only: it does not end the
// client.
func Connect(ctx context.Context, address string, options *Options) (*Client, error) {
	return connect(ctx, address, options, newMQTTConnection)
}

func connect(
	ctx context.Context, address string, options *Options, transport func(transportRequest) connection,
) (*Client, error) {
	complete, err := options.withDefaults(address)
	if err != nil {
		return nil, err
	}
	client := newClient(newCore(address, complete, transport))
	if err := client.start(ctx); err != nil {
		return nil, err
	}
	return client, nil
}

func newClient(core *core) *Client {
	return &Client{core: core, user: &UserChannel{core: core.userRoom}}
}

func (c *Client) start(ctx context.Context) error {
	if addHandlers := c.core.options.UserChannel; addHandlers != nil {
		addHandlers(c.user)
	}
	return c.core.start(ctx)
}

// ID returns the MQTT client id.
func (c *Client) ID() string {
	return c.core.options.ClientID
}

// State says whether the client has a connection.
func (c *Client) State() ClientState {
	c.core.Lock()
	defer c.core.Unlock()
	return c.core.state
}

// PlayerID returns the player id the server took from the credentials.
func (c *Client) PlayerID() string {
	c.core.Lock()
	defer c.core.Unlock()
	return c.core.playerID
}

// User returns this user's channel: notices the server sends the user outside any room. It is nil when the server of the
// current connection does not offer one; the channel and its handlers stay, and come back with a connection to a server that
// offers it. The client joins it as part of every such connection. Handlers added here miss the notices of the first join;
// add them in Options.UserChannel to get those too.
func (c *Client) User() *UserChannel {
	c.core.Lock()
	defer c.core.Unlock()
	if !c.core.userChannelOffered {
		return nil
	}
	return c.user
}

// OnStateChange calls the handler whenever [Client.State] changes. The function it returns takes the handler away again.
func (c *Client) OnStateChange(handler func(ClientState)) (remove func()) {
	return addHandler(c.core, &c.core.stateHandlers, handler)
}

// JoinOptions are the options of [Client.Join].
type JoinOptions struct {
	// Create creates the room when it does not exist.
	Create bool
	// Settings are the room's settings, used only when the room is created: anything [json.Marshal] writes.
	Settings any
	// Data is what the app sends with the join, such as a role or an invite code: anything [json.Marshal] writes. It is sent
	// again when the client joins again after a reconnect.
	Data any
	// Handlers adds the room's handlers before the join is sent, so that they miss nothing. Handlers that are added later, to
	// the room that Join returns, miss the events that arrive in between.
	Handlers func(room *Room)
}

// Join joins a room of a type (as in [RoomType("chess")] on the server) and with an id. The options may be nil. It returns
// once the first snapshot has been processed, so the room has its view and members. Joining a room this client is already in
// returns the same room. Calls for the same room at the same time share one join: it is made with the options of the first.
//
// It fails with a [RejectedError] when the room refuses, with a [RoomError] when the room cannot be joined, with
// [ErrNotConnected], and with [ErrNotSent]. After an [OutcomeUnknownError] (no reply arrived in time, no snapshot followed
// it, or the context ended) the player may be a member of the room, and joining again is safe.
func (c *Client) Join(ctx context.Context, roomType, id string, options *JoinOptions) (*Room, error) {
	// Checked first, so that a name the server would refuse, such as the user channel's, never finds a room here.
	if err := requireName("the type of a room", roomType); err != nil {
		return nil, err
	}
	if err := requireName("the id of a room", id); err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	var given JoinOptions
	if options != nil {
		given = *options
	}
	settings, err := encode("JoinOptions.Settings", given.Settings)
	if err != nil {
		return nil, err
	}
	data, err := encode("JoinOptions.Data", given.Data)
	if err != nil {
		return nil, err
	}

	body := requestBody{Create: &given.Create, Options: settings, Data: data}
	core, err := c.core.join(ctx, roomType+"/"+id, body, func(core *roomCore) {
		if given.Handlers != nil {
			given.Handlers(core.room)
		}
	})
	if err != nil {
		return nil, err
	}
	return core.room, nil
}

// Pause closes the connection until [Client.Resume], and tells the server so at once. It is for a program that knows it will
// stand still. The rooms stay, and so does the player's seat for the room's grace period on the server. Requests in flight
// wait, and are sent again after Resume unless their time is up by then. It does nothing when the client is paused or closed
// already.
func (c *Client) Pause() {
	c.core.Lock()
	defer c.core.Unlock()
	c.core.pause()
}

// Resume connects again after [Client.Pause]. Without a pause it checks the connection there is, or tries again at once when
// the client is reconnecting: call it when the network has changed. Every room then catches up with what it missed. It does
// nothing when the client is closed.
func (c *Client) Resume() {
	c.core.Lock()
	defer c.core.Unlock()
	c.core.resume()
}

// Close closes the connection for good. A request that was sent and has no reply yet fails with an [OutcomeUnknownError], and
// everything else that waits with [ErrNotConnected]. It gives what was sent before a moment to leave: a second at most.
func (c *Client) Close() {
	c.core.Lock()
	connection := c.core.connection
	c.core.close(nil)
	c.core.Unlock()
	if connection != nil {
		connection.wait()
	}
}
