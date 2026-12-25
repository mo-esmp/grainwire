package grainwire

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"reflect"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"
)

// A gateway the test scripts, in time that the test controls (testing/synctest).

const (
	testRoom = "counter/r1" // the room of most tests here

	joinedReply      = `"status":"ok","code":"joined"`
	inSyncReply      = `"status":"ok","code":"in-sync"`
	resyncedReply    = `"status":"ok","code":"resynced"`
	unavailableReply = `"status":"error","code":"unavailable"`
	notJoinedReply   = `"status":"error","code":"not-joined"`
	noRoomReply      = `"status":"error","code":"room-not-found"`
)

func okReply(data string) string {
	return `"status":"ok","d":` + data
}

// snapshot is a snapshot of the test room. The extra fields count more than those before them.
func snapshotOf(se string, at, value int, extra ...string) string {
	return fmt.Sprintf(`{"t":"$snapshot","room":%q,"ri":"i1","se":%q,"at":%d,"d":{"value":%d},"members":[],`+
		`"you":{"player":"alice","status":"online"}%s}`, testRoom, se, at, value, more(extra))
}

func changed(se string, seq, value int, extra ...string) string {
	return fmt.Sprintf(`{"t":"changed","room":%q,"ri":"i1","se":%q,"seq":%d,"d":{"value":%d}%s}`,
		testRoom, se, seq, value, more(extra))
}

// sized is a message that has so many bytes, with something in it that the client ignores.
func sized(message string, size int) string {
	const start, end = `,"pad":"`, `"}`
	message = strings.TrimSuffix(message, "}")
	return message + start + strings.Repeat("x", size-len(message)-len(start)-len(end)) + end
}

func more(extra []string) string {
	if len(extra) == 0 {
		return ""
	}
	return "," + strings.Join(extra, ",")
}

// missed is a snapshot's catch-up: the history position and the value of each event.
func missed(events ...[2]int) string {
	entries := make([]string, len(events))
	for i, event := range events {
		entries[i] = fmt.Sprintf(`{"t":"changed","h":%d,"d":{"value":%d}}`, event[0], event[1])
	}
	return `"missed":[` + strings.Join(entries, ",") + `]`
}

// published is what the client has published.
type published struct {
	topic string
	body  map[string]any
	qos   int
	at    time.Duration
	// How long it may wait for the network; 0 stands for any time.
	patience time.Duration
}

func (p published) cmd() string {
	return p.body["cmd"].(string)
}

func (p published) room() string {
	parts := strings.Split(p.topic, "/")
	return parts[1] + "/" + parts[2]
}

// scriptedConnection is a connection the client asked for. The test decides what comes of it.
type scriptedConnection struct {
	gateway *scriptedGateway
	request transportRequest
	// When the client asked for it.
	at         time.Duration
	opened     chan opening
	closed     chan struct{}
	isClosed   bool
	subscribed []string
	probes     int
	username   string
	password   *string
}

type opening struct {
	accepted accepted
	err      error
}

type acceptance struct {
	userChannel bool
	// The server names each of them as its protocol version, in a property of its own.
	versions []string
	// 2 when it is 0.
	maximumQoS int
}

func (c *scriptedConnection) accept(with acceptance) {
	answer := accepted{properties: []userProperty{{playerProperty, "alice"}}, maximumQoS: 2}
	for _, version := range with.versions {
		answer.properties = append(answer.properties, userProperty{protocolProperty, version})
	}
	if with.userChannel {
		answer.properties = append(answer.properties, userProperty{userChannelProperty, "1"})
	}
	if with.maximumQoS != 0 {
		answer.maximumQoS = with.maximumQoS
	}
	c.opened <- opening{accepted: answer}
	synctest.Wait()
}

func (c *scriptedConnection) refuse(reasonCode int) {
	c.opened <- opening{err: &ConnectError{message: "refused", ReasonCode: reasonCode}}
	synctest.Wait()
}

// end ends the connection, as the server's DISCONNECT says when it has a reason code.
func (c *scriptedConnection) end(reasonCode int) {
	c.request.onClosed(reasonCode)
	synctest.Wait()
}

func (c *scriptedConnection) open(username string, password *string) (accepted, error) {
	c.username, c.password = username, password
	select {
	case result := <-c.opened:
		return result.accepted, result.err
	case <-c.closed:
		return accepted{}, errors.New("closed")
	}
}

func (c *scriptedConnection) subscribe(topic string, qos int) error {
	c.subscribed = append(c.subscribed, fmt.Sprintf("%s at QoS %d", topic, qos))
	return nil
}

func (c *scriptedConnection) publish(topic string, payload []byte, qos, limit int, patience time.Duration) bool {
	if c.gateway.unsent >= limit {
		return false
	}
	var body map[string]any
	if err := json.Unmarshal(payload, &body); err != nil {
		panic(err)
	}
	c.gateway.published = append(c.gateway.published, published{topic, body, qos, c.gateway.now(), patience})
	return true
}

func (c *scriptedConnection) probe() error {
	c.probes++
	if c.gateway.answersProbes {
		return nil
	}
	<-c.closed
	return errors.New("closed")
}

func (c *scriptedConnection) close() {
	if !c.isClosed {
		c.isClosed = true
		close(c.closed)
	}
}

func (c *scriptedConnection) wait() {}

// scriptedGateway records what the client does, and the test decides what comes back.
type scriptedGateway struct {
	*testing.T
	// Held for a moment by the test and by every timer of the client, so that the race detector sees that they take turns.
	turns         sync.Mutex
	started       time.Time
	connections   []*scriptedConnection
	published     []published
	answersProbes bool
	// How many messages wait for the network.
	unsent int
	// How long the computer has slept: the client's clock goes on then, and its timers do not.
	asleep time.Duration
	// How often the client has looked at its clock.
	looks atomic.Int32
}

// scripted runs a test against a gateway of its own.
func scripted(t *testing.T, test func(g *scriptedGateway)) {
	t.Helper()
	synctest.Test(t, func(t *testing.T) {
		test(&scriptedGateway{T: t, started: time.Now(), answersProbes: true})
	})
}

// now is what the client's clock says.
func (g *scriptedGateway) now() time.Duration {
	g.turns.Lock()
	defer g.turns.Unlock()
	return time.Since(g.started) + g.asleep
}

func (g *scriptedGateway) connection() *scriptedConnection {
	g.Helper()
	if len(g.connections) == 0 {
		g.Fatal("the client asked for no connection")
	}
	return g.connections[len(g.connections)-1]
}

// Clients

// connecting starts to connect. The random spread of the back-off is in its middle: every wait is exactly the delay.
func (g *scriptedGateway) connecting(ctx context.Context, options Options) *task[*Client] {
	g.Helper()
	options.ClientID = "c1"
	complete, err := options.withDefaults("ws://gateway.test/mqtt")
	if err != nil {
		g.Fatal(err)
	}
	core := newCore("ws://gateway.test/mqtt", complete, func(request transportRequest) connection {
		c := &scriptedConnection{
			gateway: g, request: request, at: g.now(), opened: make(chan opening, 1), closed: make(chan struct{}),
		}
		g.connections = append(g.connections, c)
		return c
	})
	core.now = func() time.Duration {
		g.looks.Add(1)
		return g.now()
	}
	core.jitter = func() float64 { return 0.5 }
	client := newClient(core)
	g.Cleanup(func() {
		client.Close()
		synctest.Wait()
		if core.wakeTimer != nil || core.startTimer != nil || core.reconnectTimer != nil || core.checkTimer != nil ||
			core.attempt != nil {
			g.Error("a closed client leaves a timer behind")
		}
	})
	return start(func() (*Client, error) { return client, client.start(ctx) })
}

func (g *scriptedGateway) connected(options Options, with acceptance) *Client {
	g.Helper()
	connecting := g.connecting(g.Context(), options)
	g.connection().accept(with)
	return connecting.succeeded(g)
}

// joined returns a client that has joined the room and has its first snapshot.
func (g *scriptedGateway) joined(options Options, first ...string) (*Client, *Room) {
	g.Helper()
	client := g.connected(options, acceptance{})
	return client, g.join(client, first...)
}

func (g *scriptedGateway) join(client *Client, first ...string) *Room {
	g.Helper()
	joins := len(g.sent("sys/join"))
	joining := g.joining(client, "r1", nil)
	if len(first) == 0 {
		first = []string{snapshotOf("e1", 0, 0)}
	}
	g.deliver(first...)
	g.reply(g.untilSent("sys/join", joins+1), joinedReply)
	return joining.succeeded(g)
}

func (g *scriptedGateway) joining(client *Client, id string, options *JoinOptions) *task[*Room] {
	return start(func() (*Room, error) { return client.Join(g.Context(), "counter", id, options) })
}

func (g *scriptedGateway) requesting(room *Room, name string, data any) *task[int] {
	return start(func() (result int, err error) {
		err = room.Request(g.Context(), name, data, &result)
		return result, err
	})
}

func (g *scriptedGateway) syncing(room *Room) *task[struct{}] {
	return start(func() (struct{}, error) { return struct{}{}, room.Sync(g.Context()) })
}

// reconnected drops the connection and accepts the next one. The client then joins its rooms again.
func (g *scriptedGateway) reconnected(with acceptance) {
	g.Helper()
	before := len(g.connections)
	g.connection().end(0)
	g.wait(time.Second)
	equal(g, "connections within a second", len(g.connections), before+1)
	g.connection().accept(with)
}

// Messages

// sent returns what the client has published to topics ending in the path, oldest first.
func (g *scriptedGateway) sent(path string) []published {
	return slices.DeleteFunc(slices.Clone(g.published), func(p published) bool {
		return !strings.HasSuffix(p.topic, "/"+path)
	})
}

// untilSent lets time pass until the client has published so many messages to the path, and returns the last of them.
func (g *scriptedGateway) untilSent(path string, count int) published {
	g.Helper()
	for started := g.now(); len(g.sent(path)) < count; g.wait(10 * time.Millisecond) {
		if g.now()-started > 20*time.Second {
			g.Fatalf("the client does not publish %s number %d within 20 s", path, count)
		}
	}
	return g.sent(path)[count-1]
}

func (g *scriptedGateway) deliver(messages ...string) {
	g.Helper()
	for _, message := range messages {
		if !json.Valid([]byte(message)) {
			g.Fatalf("not JSON: %s", message)
		}
		g.connection().request.onMessage([]byte(message))
	}
	synctest.Wait()
}

func (g *scriptedGateway) reply(to published, answer string) {
	g.Helper()
	g.deliver(fmt.Sprintf(`{"t":"$reply","room":%q,"cmd":%q,%s}`, to.room(), to.cmd(), answer))
}

func (g *scriptedGateway) wait(duration time.Duration) {
	g.now()
	time.Sleep(duration)
	synctest.Wait()
}

// sleep has the computer sleep: the clock goes on, the timers do not.
func (g *scriptedGateway) sleep(duration time.Duration) {
	g.asleep += duration
}

// expectBody checks what the client wrote, beside the command id.
func (g *scriptedGateway) expectBody(p published, want string) {
	g.Helper()
	var body map[string]any
	if err := json.Unmarshal([]byte(want), &body); err != nil {
		g.Fatal(err)
	}
	body["cmd"] = p.cmd()
	equal(g, p.topic, p.body, body)
}

// task is a call of the app that runs beside the test.
type task[T any] struct {
	over  chan struct{}
	value T
	err   error
}

// start lets the app make a call, and the client do what it does at once.
func start[T any](call func() (T, error)) *task[T] {
	t := begin(call)
	synctest.Wait()
	return t
}

// begin is start for a test in real time.
func begin[T any](call func() (T, error)) *task[T] {
	t := &task[T]{over: make(chan struct{})}
	go func() {
		t.value, t.err = call()
		close(t.over)
	}()
	return t
}

func (t *task[T]) isOver() bool {
	select {
	case <-t.over:
		return true
	default:
		return false
	}
}

func (t *task[T]) succeeded(g testing.TB) T {
	g.Helper()
	if !t.isOver() {
		g.Fatal("the call is not over")
	}
	if t.err != nil {
		g.Fatalf("the call failed: %v", t.err)
	}
	return t.value
}

func (t *task[T]) failed(g testing.TB) error {
	g.Helper()
	if !t.isOver() {
		g.Fatal("the call is not over")
	}
	if t.err == nil {
		g.Fatal("the call did not fail")
	}
	return t.err
}

// Checks

func equal(t testing.TB, what string, got, want any) {
	t.Helper()
	if !reflect.DeepEqual(got, want) {
		t.Errorf("%s:\n got %+v\nwant %+v", what, got, want)
	}
}

func check(t testing.TB, what string, isTrue bool) {
	t.Helper()
	if !isTrue {
		t.Errorf("not so: %s", what)
	}
}

func failsWith[E error](t testing.TB, err error) E {
	t.Helper()
	found, ok := errors.AsType[E](err)
	if !ok {
		t.Fatalf("the error is %T %v, not %T", err, err, found)
	}
	return found
}

func failsAs(t testing.TB, err, want error) {
	t.Helper()
	if !errors.Is(err, want) {
		t.Errorf("the error is %v, not %v", err, want)
	}
}

// watch records what a room shows the app: "S5" is a snapshot with value 5, "E6#2" an event with sequence number 2, "E6h9r" a
// replayed one at history position 9, and "S5!" a snapshot that tells of a gap.
func watch(room *Room) *[]string {
	seen := observe(room)
	synctest.Wait()
	return seen
}

// observe is watch for a handler that adds the room's handlers, where the test cannot wait.
func observe(room *Room) *[]string {
	seen := new([]string)
	room.OnSnapshot(func(s Snapshot) {
		gap := ""
		if s.HistoryGap {
			gap = "!"
		}
		*seen = append(*seen, fmt.Sprintf("S%d%s", valueOf(s.View), gap))
	})
	room.On("changed", func(e Event) {
		line := fmt.Sprintf("E%d", valueOf(e.Data))
		if !e.Replayed {
			line += fmt.Sprintf("#%d", e.Seq)
		}
		if e.HistoryPosition != 0 {
			line += fmt.Sprintf("h%d", e.HistoryPosition)
		}
		if e.Replayed {
			line += "r"
		}
		*seen = append(*seen, line)
	})
	return seen
}

func valueOf(data json.RawMessage) int {
	var d struct{ Value int }
	if err := json.Unmarshal(data, &d); err != nil {
		panic(err)
	}
	return d.Value
}

func watchClosed(room *Room) *[]ClosedInfo {
	closed := new([]ClosedInfo)
	room.OnClosed(func(info ClosedInfo) { *closed = append(*closed, info) })
	return closed
}
