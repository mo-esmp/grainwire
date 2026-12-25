package grainwire

import (
	"context"
	"fmt"
	"maps"
	"math/rand/v2"
	"slices"
	"sync"
	"time"
)

const (
	// How many of the app's messages a connection takes while the ones before them wait for the network or the server.
	maxUnsent = 1000
	// MQTT 5's "maximum connect time": the reason code the gateway closes a connection with when its token expires.
	tokenExpired = 0xA0
	// In seconds. The longest the gateway allows.
	keepAlive = 60
	// How long the server may take to answer when the connection is checked, and how long an attempt to connect may last
	// before Resume gives it up for a new one.
	checkTimeout = 3 * time.Second
	// Moments the client waits for are rounded up to this, so that things that wait for nearly the same one wake the computer
	// once.
	wakePrecision = 100 * time.Millisecond
)

// core is the state of a client, and everything that changes it. Client is what the app sees of it.
//
// One lock guards all of it, the rooms included. Every method here and in roomCore is called with the lock held, except
// those that say otherwise, and none of them waits. The app's code is never called with the lock held.
type core struct {
	mutex sync.Mutex
	// What is called before the lock is let go. See soon.
	later []func()

	address      string
	options      *Options
	newTransport func(transportRequest) connection
	now          func() time.Duration
	// A number from 0 up to 1, for the spread of the reconnects.
	jitter func() float64

	handlers      handlerQueue
	state         ClientState
	stateHandlers handlers[ClientState]
	playerID      string

	rooms           map[string]*roomCore
	joining         map[string]*joinOperation
	pending         map[string]*pendingRequest
	pendingCommands int
	requestCount    int

	// The user channel. It exists from the start, so that the app can add its handlers before the first connection; it is in
	// rooms from the first connection whose server offers it.
	userRoom           *roomCore
	userChannelOffered bool

	// The connection there is, or that is being made, and the number of the attempt that makes it. What arrives on another
	// is left out.
	connection   connection
	connectionID int
	starting     chan error
	startTimer   *timer
	attempt      *attempt
	attemptCount int
	// The wait before the next attempt; nil when there is none.
	reconnectTimer *timer
	reconnectDelay time.Duration
	// When the current connection was made. Only while the client is connected.
	connectedAt time.Duration
	// The highest QoS the server of the current connection takes.
	serverMaxQoS int
	// The time the server has to answer a check of the connection; nil when there is none under way.
	checkTimer *timer

	// The one timer for everything that waits (requests, rooms), and the moment it is set for.
	wakeTimer *timer
	wakeAt    time.Duration
}

// joinOperation is a join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome.
type joinOperation struct {
	room    *roomCore
	waiters []chan error
	isOver  bool
}

// attempt is an attempt to connect. What it comes to counts only while the client still holds it.
type attempt struct {
	number    int
	startedAt time.Duration
	timer     *timer
	cancel    context.CancelFunc
}

func newCore(address string, options *Options, transport func(transportRequest) connection) *core {
	c := &core{
		address:        address,
		options:        options,
		newTransport:   transport,
		now:            newClock(systemClock()),
		jitter:         rand.Float64,
		state:          Disconnected,
		rooms:          map[string]*roomCore{},
		joining:        map[string]*joinOperation{},
		pending:        map[string]*pendingRequest{},
		reconnectDelay: options.ReconnectDelay,
		serverMaxQoS:   2,
	}
	c.handlers = handlerQueue{
		lock: c, limit: options.MaxPendingHandlerCalls, maxBytes: options.maxWaitingBytes(), onCaughtUp: c.handlersCaughtUp,
	}
	c.userRoom = newRoomCore(c, userChannelKey, nil)
	c.userRoom.isPermanent = true
	return c
}

// Lock and Unlock make the core a sync.Locker.

func (c *core) Lock() {
	c.mutex.Lock()
}

func (c *core) Unlock() {
	for len(c.later) > 0 {
		work := c.later[0]
		c.later = c.later[1:]
		work()
	}
	c.later = nil
	c.mutex.Unlock()
}

// soon runs work before the lock is let go, and not on top of the caller's stack.
func (c *core) soon(work func()) {
	c.later = append(c.later, work)
}

// timer calls back with the client's lock held, and never after it was stopped.
type timer struct {
	timer  *time.Timer
	isOver bool
}

func (c *core) after(wait time.Duration, work func()) *timer {
	t := &timer{}
	t.timer = time.AfterFunc(wait, func() {
		c.Lock()
		defer c.Unlock()
		if !t.isOver {
			t.isOver = true
			work()
		}
	})
	return t
}

func (t *timer) stop() {
	if t != nil {
		t.isOver = true
		t.timer.Stop()
	}
}

func (c *core) isConnected() bool {
	return c.state == Connected
}

// Requests

// request sends a request, and calls done once when it is over; that can be before this returns. A command is held back
// until its room is joined.
func (c *core) request(
	kind requestKind, room, path string, timeout time.Duration, body requestBody, done func(outcome),
) *pendingRequest {
	now := c.now()
	body.Cmd = newID()
	c.requestCount++
	request := &pendingRequest{
		cmd: body.Cmd, number: c.requestCount, kind: kind, room: room, topic: "rooms/" + room + "/" + path,
		payload: body.write(), deadline: now + timeout, lastSentAt: now, done: done,
	}
	if !c.isConnected() && kind != joinRequest {
		done(outcome{err: ErrNotConnected})
		return request
	}
	if kind == commandRequest {
		if c.pendingCommands >= maxPending {
			done(outcome{err: fmt.Errorf("%w: %d requests are waiting for a reply already", ErrNotSent, maxPending)})
			return request
		}
		c.pendingCommands++
	}

	c.pending[request.cmd] = request
	c.wake(request.deadline)
	// A command this connection will never take is not kept waiting: publishing it says so.
	if !c.waitsForRoom(request) || c.neverSent() != nil {
		c.publish(request)
	}
	return request
}

// abandon stops waiting for a request, which may have reached the server. The cause is the error of the context that ended
// the wait, or nil when its time was up.
func (c *core) abandon(request *pendingRequest, cause error) {
	c.finish(request, outcome{err: &OutcomeUnknownError{CommandID: request.cmd, cause: cause}})
}

func (c *core) finish(request *pendingRequest, result outcome) {
	if c.pending[request.cmd] != request {
		return
	}
	delete(c.pending, request.cmd)
	if request.kind == commandRequest {
		c.pendingCommands--
	}
	request.done(result)
}

// allPending returns the requests that wait for a reply, oldest first.
func (c *core) allPending() []*pendingRequest {
	return slices.SortedFunc(maps.Values(c.pending), func(a, b *pendingRequest) int { return a.number - b.number })
}

// pendingOf returns the requests of a kind that wait for a reply, oldest first: those of one room, or all of them when room
// is empty.
func (c *core) pendingOf(kind requestKind, room string) []*pendingRequest {
	return slices.DeleteFunc(c.allPending(), func(request *pendingRequest) bool {
		return request.kind != kind || (room != "" && request.room != room)
	})
}

// send sends a command without waiting for a reply.
func (c *core) send(room *roomCore, path string, body requestBody) error {
	if err := c.neverSent(); err != nil {
		return err
	}

	// The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
	if !room.takesCommands() {
		return ErrNotConnected
	}
	body.Cmd = newID()
	body.NoReply = true
	if !c.handOver("rooms/"+room.key+"/"+path, body.write(), commandRequest, 0) {
		return errQueueIsFull()
	}
	return nil
}

// handOver hands a message to the connection. It is false when too many wait there already. The client's own messages, a
// join say, have as many places again, so that the app cannot take all of them. The connection leaves the message out when its
// turn comes only after patience; 0 stands for any time.
func (c *core) handOver(topic string, payload []byte, kind requestKind, patience time.Duration) bool {
	limit := maxUnsent
	if kind != commandRequest {
		limit = 2 * maxUnsent
	}
	return c.connection == nil || c.connection.publish(topic, payload, c.options.CommandQoS, limit, patience)
}

func errQueueIsFull() error {
	return fmt.Errorf("%w: %d messages are waiting for the connection already", ErrNotSent, maxUnsent)
}

// sendWaitingCommands sends the commands that wait for a reply and were not sent on this connection yet, under their
// original command ids: those of one room, or all of them when room is empty. Commands of a room that is not joined at the
// moment stay back (see waitsForRoom).
func (c *core) sendWaitingCommands(room string) {
	if !c.isConnected() {
		return
	}
	for _, request := range c.pendingOf(commandRequest, room) {
		if request.sentOn != c.connectionID && !c.waitsForRoom(request) {
			c.publish(request)
		}
	}
}

// waitsForRoom is true for a command whose room is not joined on the server just now, as far as the client knows. Sending it
// would only bring back "not-joined"; it is sent once the room is back (see roomCore.joined). A command of a room that has
// closed has no room to wait for and is sent, so that its own reply can still arrive.
func (c *core) waitsForRoom(request *pendingRequest) bool {
	room := c.rooms[request.room]
	return request.kind == commandRequest && room != nil && !room.takesCommands()
}

func (c *core) publish(request *pendingRequest) {
	if !c.isConnected() {
		return // it stays pending and is sent after the reconnect
	}
	now := c.now()

	// Timers can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a command that
	// is sent again long after its time was up could run twice.
	if now >= request.deadline {
		c.abandon(request, nil)
		return
	}
	request.lastSentAt = now
	err := c.neverSent()
	if err == nil {
		c.wake(now + c.options.RetryInterval)
		if c.handOver(request.topic, request.payload, request.kind, request.deadline-now) {
			request.mayHaveArrived = true
			request.sentOn = c.connectionID
			return
		}
		// There may be room when it is tried again. The app's own request does not wait for that.
		if request.kind == commandRequest {
			err = errQueueIsFull()
		}
	}

	// Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller now,
	// instead of sending in vain until the request times out. A request that may have arrived earlier still waits for its
	// reply or its deadline.
	if err != nil && !request.mayHaveArrived {
		c.finish(request, outcome{err: err})
	}
}

// neverSent is the error for a message this connection will never take: the server said in its CONNACK that it takes no
// message at the QoS of CommandQoS. Publishing it all the same would only make the server close the connection.
func (c *core) neverSent() error {
	if c.options.CommandQoS <= c.serverMaxQoS {
		return nil
	}
	return fmt.Errorf("%w: the server does not take messages at MQTT QoS %d, which CommandQoS asks for",
		ErrNotSent, c.options.CommandQoS)
}

// Messages

// receive is called without the lock.
func (c *core) receive(connectionID int, payload []byte) {
	key, message, ok := readMessage(payload)
	if !ok {
		return
	}
	c.Lock()
	defer c.Unlock()
	if c.connection == nil || connectionID != c.connectionID {
		return
	}
	if message.reply != nil {
		c.receiveReply(message.reply)
	} else if room := c.rooms[key]; room != nil {
		room.receive(message)
	}
}

func (c *core) receiveReply(reply *replyMessage) {
	request := c.pending[reply.cmd]
	if request == nil {
		return
	}
	if reply.status == "error" && request.kind == commandRequest {
		// The room could not be reached: the outcome is unknown, so keep the request and let it be sent again.
		if reply.code == "unavailable" {
			return
		}

		// This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send it
		// again. If the join fails for now, the room tries again later and sends its commands once it is back.
		if room := c.rooms[request.room]; reply.code == "not-joined" && room != nil {
			request.sentOn = 0
			room.notJoined()
			return
		}
	}
	c.finish(request, outcome{reply: reply})
}

// Time

// wake makes sure the client looks at what waits at that moment at the latest.
func (c *core) wake(moment time.Duration) {
	if c.state == Paused || (c.state == Disconnected && c.starting == nil) {
		return
	}
	if rest := moment % wakePrecision; rest > 0 {
		moment += wakePrecision - rest
	}
	now := c.now()
	if c.wakeTimer != nil {
		// Timers can stand still while the computer sleeps: one that is overdue says so when it fires, which may be long
		// after. This notices it as soon as the app does something.
		if now-c.wakeAt > suspended {
			c.setWakeTimer(0)
			return
		}
		if c.wakeAt <= moment {
			return
		}
	}
	c.wakeAt = moment
	c.setWakeTimer(max(0, moment-now))
}

func (c *core) setWakeTimer(wait time.Duration) {
	c.wakeTimer.stop()
	c.wakeTimer = c.after(wait, c.awake)
}

func (c *core) stopWakeTimer() {
	c.wakeTimer.stop()
	c.wakeTimer = nil
}

func (c *core) awake() {
	c.wakeTimer = nil
	// A timer can fire a moment early by this clock.
	now := max(c.now(), c.wakeAt)
	if now-c.wakeAt > suspended {
		c.resume()
	}
	c.tick(now)
	if moment, ok := c.nextDeadline(); ok {
		c.wake(max(moment, now+1))
	}
}

// expire ends the requests whose time is up.
func (c *core) expire(now time.Duration) {
	for _, request := range c.allPending() {
		if now >= request.deadline {
			c.abandon(request, nil)
		}
	}
}

func (c *core) tick(now time.Duration) {
	c.expire(now)
	for _, request := range c.allPending() {
		if c.isConnected() && now >= request.lastSentAt+c.options.RetryInterval && !c.waitsForRoom(request) {
			c.publish(request)
		}
	}
	for _, room := range c.allRooms() {
		room.tick(now)
	}
}

func (c *core) nextDeadline() (time.Duration, bool) {
	var next earliest
	for _, request := range c.pending {
		next.add(request.deadline)
		if c.isConnected() && !c.waitsForRoom(request) {
			next.add(request.lastSentAt + c.options.RetryInterval)
		}
	}
	for _, room := range c.rooms {
		room.addDeadlines(&next)
	}
	return next.moment, next.isSet
}

// allRooms returns the rooms there are now; the caller may change them.
func (c *core) allRooms() []*roomCore {
	return slices.Collect(maps.Values(c.rooms))
}

// spread returns a delay with up to 25% more or less, so that many clients do not all return at once.
func (c *core) spread(delay time.Duration) time.Duration {
	return time.Duration(float64(delay) * (0.75 + c.jitter()*0.5))
}

// handlersCaughtUp is for when the app has worked off enough of the handler calls that waited.
func (c *core) handlersCaughtUp() {
	now := c.now()
	for _, room := range c.allRooms() {
		if room.isSkipping {
			room.tick(now)
		}
	}
}

// Joining

// join joins a room, and waits until it has its first snapshot. It is called without the lock, and so is prepare, which adds
// the app's handlers.
//
// Calls for the same room share one join, made with what the first of them gave.
func (c *core) join(ctx context.Context, key string, body requestBody, prepare func(*roomCore)) (*roomCore, error) {
	c.Lock()
	room, operation := c.rooms[key], c.joining[key]
	isFirst := room == nil
	if isFirst {
		if !c.isConnected() {
			c.Unlock()
			return nil, ErrNotConnected
		}
		room = newRoomCore(c, key, body.Data)
		operation = &joinOperation{room: room}
		c.rooms[key] = room
		c.joining[key] = operation
	}
	var waiter chan error
	if operation != nil {
		waiter = make(chan error, 1)
		operation.waiters = append(operation.waiters, waiter)
	}
	c.Unlock()

	prepare(room)
	if operation == nil {
		c.Lock()
		defer c.Unlock()
		if c.state == Disconnected {
			return nil, ErrNotConnected // the app has closed the client meanwhile
		}
		return room, nil
	}
	if isFirst {
		c.Lock()
		if !operation.isOver {
			c.startJoin(operation, body)
		}
		c.Unlock()
	}

	select {
	case err := <-waiter:
		return room, err
	case <-ctx.Done():
		c.Lock()
		defer c.Unlock()
		c.abandonJoin(operation, waiter)
		return room, &OutcomeUnknownError{cause: ctx.Err()}
	}
}

func (c *core) startJoin(operation *joinOperation, body requestBody) {
	room := operation.room

	// A leave of this room must not go out again from here on, whether the app asked for it or it cleans up after an earlier
	// join. The server cannot tell which join a leave belongs to, so a second copy that arrives after this join would end
	// this membership, while the room here believes it is joined. The copy already sent is ahead of this join and does no
	// harm.
	for _, request := range c.pendingOf(leaveRequest, room.key) {
		c.abandon(request, nil)
	}

	var request *pendingRequest
	request = c.request(joinRequest, room.key, "sys/join", c.options.RequestTimeout, body, func(result outcome) {
		if operation.isOver {
			return
		}
		err := result.err
		if err == nil {
			err = result.reply.err()
		}
		if err != nil {
			c.finishJoin(operation, err)
			return
		}
		room.joined()

		// The reply and the snapshot can arrive in either order, and the snapshot can be lost. If it is, the room asks for
		// one with a sync (see orderingEngine.expectBaseline); this waits for whichever arrives.
		room.whenReady(request.cmd, func(err error) { c.finishJoin(operation, err) })
	})
}

func (c *core) finishJoin(operation *joinOperation, err error) {
	if operation.isOver {
		return
	}
	operation.isOver = true
	room := operation.room
	if c.joining[room.key] == operation {
		delete(c.joining, room.key)
	}
	if err != nil {
		if c.rooms[room.key] == room {
			delete(c.rooms, room.key)
		}
		_, isUnknown := err.(*OutcomeUnknownError)
		isUnknown = isUnknown && !room.isClosed()
		room.close(ClosedInfo{Reason: ReasonRemoved}, false)

		// The server may have this connection in the room all the same: the reply was lost, or no snapshot followed it. Stop
		// the room's events from coming here. A gateway that never saw the join answers "left" as well.
		if isUnknown && c.isConnected() {
			c.request(leaveRequest, room.key, "sys/leave", leaveTimeout, requestBody{}, func(outcome) {})
		}
	}
	for _, waiter := range operation.waiters {
		waiter <- err
	}
	operation.waiters = nil
}

// abandonJoin is for one who waited for a join and waits no longer. When nobody else does, the join is given up.
func (c *core) abandonJoin(operation *joinOperation, waiter chan error) {
	operation.waiters = slices.DeleteFunc(operation.waiters, func(other chan error) bool { return other == waiter })
	if len(operation.waiters) == 0 {
		c.finishJoin(operation, &OutcomeUnknownError{})
	}
}

// forget is for a room that has closed.
//
// Commands in flight keep waiting for their own reply: the notice that closed the room can overtake the reply to the very
// command that closed it. Only the room's housekeeping requests are abandoned, and the commands that were still waiting to
// be sent.
func (c *core) forget(room *roomCore) {
	if c.rooms[room.key] == room {
		delete(c.rooms, room.key)
	}
	for _, request := range c.allPending() {
		if request.room != room.key || request.kind == leaveRequest {
			continue
		}
		if request.kind != commandRequest || !request.mayHaveArrived {
			c.finish(request, outcome{err: &RoomClosedError{Reason: room.closedReason}})
		}
	}
}

// What the app asks of the connection

// start makes the first connection. It is called without the lock.
func (c *core) start(ctx context.Context) error {
	started := make(chan error, 1)
	c.Lock()
	c.starting = started
	c.startTimer = c.after(c.options.ConnectTimeout, func() { c.close(errTimedOut()) })
	c.connect()
	c.Unlock()

	select {
	case err := <-started:
		return err
	case <-ctx.Done():
		c.Lock()
		defer c.Unlock()
		c.close(nil)
		return &ConnectError{message: "the connection was not made", cause: ctx.Err()}
	}
}

func (c *core) pause() {
	if c.state != Connected && c.state != Reconnecting {
		return
	}
	c.dropConnection()
	c.stopWakeTimer()
	c.changeTo(Paused)
}

func (c *core) resume() {
	now := c.now()
	// Before anything is sent again: the time of a request may have run out while no timer ran.
	c.expire(now)
	switch c.state {
	case Connected:
		c.checkConnection()
	case Reconnecting, Paused:
		// An attempt that has just begun goes on. An older one may be waiting for a network that is gone.
		if c.attempt != nil && now-c.attempt.startedAt < checkTimeout {
			return
		}
		c.dropConnection()
		c.changeTo(Reconnecting)
		c.connect()
		c.wake(now)
	}
}

// close closes the connection for good. The call that waits for the first connection fails with err.
func (c *core) close(err error) {
	started := c.finishStarting()
	if c.state == Disconnected && started == nil {
		return
	}
	c.dropConnection()
	// First, so that nothing that ends here starts a new wait.
	c.changeTo(Disconnected)
	c.stopWakeTimer()
	for _, request := range c.allPending() {
		// The server may have the command: "not sent" would invite the app to send it again under another id.
		if request.kind == commandRequest && request.mayHaveArrived {
			c.abandon(request, nil)
		} else {
			c.finish(request, outcome{err: ErrNotConnected})
		}
	}
	for _, room := range c.allRooms() {
		room.finishReadyWaiters(ErrNotConnected)
	}
	for _, operation := range slices.Collect(maps.Values(c.joining)) {
		c.finishJoin(operation, ErrNotConnected)
	}
	// The handlers often hold the client. What is queued for them already is still called.
	for _, room := range c.rooms {
		room.removeHandlers()
	}
	c.userRoom.removeHandlers()
	c.stateHandlers = nil
	if started != nil {
		if err == nil {
			err = ErrNotConnected
		}
		started <- err
	}
}

// Making a connection

// connect starts an attempt. Every attempt is a new connection, so nothing of the one before is sent on it.
func (c *core) connect() {
	c.attemptCount++
	number := c.attemptCount
	ctx, cancel := context.WithCancel(context.Background())
	c.attempt = &attempt{
		number:    number,
		startedAt: c.now(),
		timer:     c.after(c.options.ConnectTimeout, func() { c.attemptFailed(number, errTimedOut()) }),
		cancel:    cancel,
	}
	go func() {
		accepted, err := c.establish(ctx, number)
		c.Lock()
		defer c.Unlock()
		if !c.isTrying(number) {
			return
		}
		if err != nil {
			c.attemptFailed(number, err)
		} else {
			c.connected(accepted)
		}
	}()
}

func errTimedOut() error {
	return &ConnectError{message: "timed out while connecting"}
}

// establish gets a token, opens a connection, checks that the server speaks this client's protocol, and subscribes to the
// inbox. It is called without the lock.
//
// The attempt may be given up while it waits. The connection is closed then, which ends the calls here, and it does not
// matter how long the app takes for the token.
func (c *core) establish(ctx context.Context, number int) (accepted, error) {
	var password *string
	if c.options.Token != nil {
		token, err := c.options.Token(ctx)
		if err != nil {
			return accepted{}, &ConnectError{message: "there is no token", cause: err}
		}
		password = &token
	}

	c.Lock()
	if !c.isTrying(number) {
		c.Unlock()
		return accepted{}, ctx.Err()
	}
	connection := c.newTransport(transportRequest{
		url:       c.address,
		clientID:  c.options.ClientID,
		keepAlive: keepAlive,
		tlsConfig: c.options.TLSConfig,
		maxPacket: c.options.MaxIncomingMessageBytes,
		onMessage: func(payload []byte) { c.receive(number, payload) },
		onClosed:  func(reasonCode int) { c.connectionEnded(number, reasonCode) },
	})
	c.connection, c.connectionID = connection, number
	c.Unlock()

	answer, err := connection.open(c.options.Username, password)
	if err != nil {
		return accepted{}, err
	}
	if err := checkProtocol(answer); err != nil {
		return accepted{}, err
	}
	return answer, connection.subscribe(inboxTopic(c.options.ClientID), c.options.InboxQoS)
}

// checkProtocol sees to it that nothing is sent or read in a protocol this client does not know. After a first connection
// the client keeps trying, with its back-off: while servers are being updated, the next one may speak this version. A
// property can come more than once: every value counts, whatever their order.
func checkProtocol(answer accepted) error {
	for _, property := range answer.properties {
		if property.name == protocolProperty && property.value != protocolVersion {
			return &ConnectError{message: fmt.Sprintf(
				"the server speaks version %s of the GrainWire protocol, and this client speaks version %s",
				property.value, protocolVersion)}
		}
	}
	return nil
}

func (c *core) isTrying(number int) bool {
	return c.attempt != nil && c.attempt.number == number
}

func (c *core) connected(answer accepted) {
	c.endAttempt()
	c.playerID, _ = answer.property(playerProperty)
	_, c.userChannelOffered = answer.property(userChannelProperty)
	c.serverMaxQoS = answer.maximumQoS

	// The back-off is not started again here: this connection has not shown yet that it lasts.
	c.connectedAt = c.now()
	// From the first connection that offers it, the channel is one of the rooms the client follows.
	if c.userChannelOffered {
		c.rooms[c.userRoom.key] = c.userRoom
	}
	c.changeTo(Connected)

	// The first connection is ready once the user channel's join is answered, so that a notice sent from then on reaches it.
	// A join the server refuses ends the wait too: the channel tries again with its back-off.
	c.resumeRooms(func() {
		if started := c.finishStarting(); started != nil {
			started <- nil
		}
	})
}

// property returns the first property with that name.
func (a accepted) property(name string) (string, bool) {
	for _, property := range a.properties {
		if property.name == name {
			return property.value, true
		}
	}
	return "", false
}

func (c *core) finishStarting() chan error {
	started := c.starting
	c.starting = nil
	c.startTimer.stop()
	c.startTimer = nil
	return started
}

// resumeRooms joins every room again after a (re)connect. Each sends what has no reply yet once it is back, with the
// original command ids. When all have tried, the commands of rooms that are closed go out too, and done is called.
func (c *core) resumeRooms(done func()) {
	// Joins that were on their way when the last connection ended; the others are made anew here. That of the user channel is
	// given up when this server does not offer one.
	for _, request := range c.pendingOf(joinRequest, "") {
		if !c.userChannelOffered && request.room == c.userRoom.key {
			c.abandon(request, nil)
		} else {
			c.publish(request)
		}
	}

	left := 1
	joined := func() {
		left--
		if left == 0 {
			c.sendWaitingCommands("")
			done()
		}
	}
	for _, room := range c.allRooms() {
		if room.needsRejoin() {
			left++
			room.rejoin(joined)
		}
	}
	joined()
}

func (c *core) endAttempt() {
	if c.attempt != nil {
		c.attempt.timer.stop()
		c.attempt.cancel()
		c.attempt = nil
	}
}

func (c *core) attemptFailed(number int, err error) {
	if !c.isTrying(number) {
		return
	}
	if c.starting != nil {
		c.close(err)
		return
	}

	// Whatever went wrong, an error of the token provider included: another try, a little later.
	delay := c.reconnectDelay
	c.dropConnection()
	c.reconnectDelay = delay
	c.scheduleReconnect()
}

// The end of a connection

// connectionEnded is for a connection that ended without the client asking for it. It is called without the lock.
func (c *core) connectionEnded(number, reasonCode int) {
	c.Lock()
	defer c.Unlock()
	if c.connection == nil || number != c.connectionID {
		return
	}
	err := &ConnectError{message: "the connection ended while connecting", ReasonCode: reasonCode}
	if c.starting != nil {
		c.close(err)
	} else if c.attempt != nil {
		c.attemptFailed(number, err)
	} else {
		c.lostConnection(reasonCode == tokenExpired)
		c.scheduleReconnect()
	}
}

// lostConnection starts the back-off again only when the connection that just ended lasted at least MaxReconnectDelay, or
// when startOver says so: the server closed it because its token expired, a planned end, after which the client reconnects at
// once with a new token. A connection can be made and still be of no use: the server may end it as soon as a room is joined
// again. Were the back-off started again on every connect, such a client would reconnect at the shortest delay for ever.
func (c *core) lostConnection(startOver bool) {
	delay := c.reconnectDelay
	if startOver || c.now()-c.connectedAt >= c.options.MaxReconnectDelay {
		delay = c.options.ReconnectDelay
	}
	c.dropConnection()
	c.reconnectDelay = delay
	c.changeTo(Reconnecting)
}

// dropConnection ends the connection and whatever was going to make a new one, and starts the back-off again.
func (c *core) dropConnection() {
	c.endAttempt()
	c.checkTimer.stop()
	c.checkTimer = nil
	c.reconnectTimer.stop()
	c.reconnectTimer = nil
	c.reconnectDelay = c.options.ReconnectDelay
	if c.connection != nil {
		c.connection.close()
		c.connection = nil
	}
}

func (c *core) scheduleReconnect() {
	if c.state != Reconnecting || c.reconnectTimer != nil {
		return
	}
	wait := c.spread(c.reconnectDelay)
	c.reconnectDelay = min(c.reconnectDelay*2, c.options.MaxReconnectDelay)
	c.reconnectTimer = c.after(wait, func() {
		c.reconnectTimer = nil
		c.connect()
	})
}

func (c *core) changeTo(state ClientState) {
	if state == c.state {
		return
	}
	c.state = state
	if state == Connected {
		c.wake(c.now())
	} else {
		for _, room := range c.rooms {
			room.disconnected()
		}
		// A sync says nothing about the next connection, and must not end one that is made there.
		for _, request := range c.pendingOf(syncRequest, "") {
			c.finish(request, outcome{err: ErrNotConnected})
		}
	}
	c.stateHandlers.queue(&c.handlers, state, 0)
}

// checkConnection compares the rooms with the server, and connects anew when the server does not answer. It is for a
// connection that may have died unnoticed.
func (c *core) checkConnection() {
	if c.checkTimer != nil || c.connection == nil {
		return
	}
	for _, room := range c.allRooms() {
		room.sync(false)
	}

	check := c.after(checkTimeout, func() {
		c.lostConnection(true)
		c.connect()
	})
	c.checkTimer = check
	probe := c.connection.probe
	go func() {
		// When it fails, the connection has ended, and says so itself.
		if probe() != nil {
			return
		}
		c.Lock()
		defer c.Unlock()
		if c.checkTimer == check {
			check.stop()
			c.checkTimer = nil
		}
	}()
}
