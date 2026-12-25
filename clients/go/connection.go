package grainwire

import (
	"bufio"
	"bytes"
	"context"
	"crypto/tls"
	"errors"
	"fmt"
	"io"
	"net/http"
	"sync"
	"time"

	"github.com/coder/websocket"
	"github.com/eclipse/paho.golang/packets"
)

// This is the only file that names the WebSocket library and the one that writes and reads MQTT's packets.

const (
	// How long the last bytes may take to leave when the connection is closed.
	goodbyeTimeout = time.Second
	// The most bytes that go out in one WebSocket message. MQTT allows a packet to be cut anywhere.
	maxFrame = 32 * 1024
	// A buffer that grew larger than this while the network stood still is not kept.
	maxKeptBuffer = 4 * maxFrame
	// What MQTT's strings and binary data can hold.
	maxString = 65_535
	// The most messages without an acknowledgement that a server takes when it does not say.
	defaultReceiveMaximum = 65_535
	// The most answers to packets of the server that may wait for the network. A server that keeps to MQTT leaves at most
	// 65,535 messages unanswered. One that sends more and reads nothing ends the connection, and does not fill the memory.
	maxUnsentAnswers = 100_000
	// The first reason code that is a refusal.
	firstRefusal = 0x80
)

// mqttConnection speaks MQTT 5 over a WebSocket. One goroutine reads, one writes, and nothing else waits for the network.
type mqttConnection struct {
	request transportRequest
	// Ends the socket, and what waits for it.
	ctx    context.Context
	cancel context.CancelFunc
	// Closed when the connection has ended or was closed. What waits for an answer gets none then.
	ended chan struct{}
	// Closed when nothing arrives any more.
	readAll chan struct{}
	// Closed when the socket is gone too.
	gone chan struct{}
	// The first CONNACK. There is room for it, so that nothing waits with the mutex held.
	answer chan *packets.Connack

	mutex sync.Mutex
	// True once the server has answered the client's first packet.
	isAnswered bool
	// True once the server has accepted the connection.
	isOpen   bool
	isClosed bool
	// The answers to subscribe requests, by packet id, and to pings, oldest first.
	subscribing    map[uint16]chan byte
	pings          []chan struct{}
	keepAlive      time.Duration
	keepAliveTimer *time.Timer
	keepAlivePing  chan struct{}

	// Packets the network has not taken yet, and which of them may come too late. The writer takes all of them at once, and
	// gives the buffers back.
	outgoing    bytes.Buffer
	timed       []timedPacket
	hasOutgoing chan struct{}
	// How many of them answer a packet of the server.
	unsentAnswers int
	// Messages the server has not acknowledged, by packet id, and those that wait because it takes no more of them at the
	// same time.
	unacknowledged map[uint16]struct{}
	receiveMaximum int
	waiting        []waitingMessage
	lastPacketID   uint16
	// What the deadlines count by. It is read with the mutex held.
	now func() time.Duration
}

type waitingMessage struct {
	topic   string
	payload []byte
	qos     int
	// 0 for a message that is never late.
	deadline time.Duration
}

// timedPacket is a message in the outgoing buffer that is left out when its turn comes after its deadline. The server may have
// forgotten its command by then, and would run it again.
type timedPacket struct {
	start, end int
	id         uint16
	deadline   time.Duration
}

func newMQTTConnection(request transportRequest) connection {
	ctx, cancel := context.WithCancel(context.Background())
	return &mqttConnection{
		request:        request,
		ctx:            ctx,
		cancel:         cancel,
		ended:          make(chan struct{}),
		readAll:        make(chan struct{}),
		gone:           make(chan struct{}),
		answer:         make(chan *packets.Connack, 1),
		subscribing:    map[uint16]chan byte{},
		keepAlive:      time.Duration(request.keepAlive) * time.Second,
		hasOutgoing:    make(chan struct{}, 1),
		unacknowledged: map[uint16]struct{}{},
		receiveMaximum: defaultReceiveMaximum,
		now:            newClock(systemClock()),
	}
}

// The client's calls

func (c *mqttConnection) open(username string, password *string) (accepted, error) {
	// A clean start and no session: the server remembers nothing of the client between connections.
	maxPacket := uint32(c.request.maxPacket)
	connect := &packets.Connect{
		ProtocolName: "MQTT", ProtocolVersion: 5, CleanStart: true, KeepAlive: uint16(c.request.keepAlive),
		ClientID: c.request.clientID, UsernameFlag: true, Username: username,
		Properties: &packets.Properties{MaximumPacketSize: &maxPacket},
	}
	if password != nil {
		connect.PasswordFlag, connect.Password = true, []byte(*password)
	}
	// The library would cut them.
	if len(connect.ClientID) > maxString || len(username) > maxString || len(connect.Password) > maxString {
		c.close()
		close(c.gone)
		return accepted{}, &ConnectError{message: "the client id, the user name or the token is too long for MQTT"}
	}

	socket, err := c.dial()
	if err != nil {
		c.end()
		close(c.gone)
		return accepted{}, &ConnectError{message: "the connection could not be made", cause: err}
	}
	c.mutex.Lock()
	c.put(connect)
	c.mutex.Unlock()
	go c.write(socket)
	go c.read(socket)

	select {
	case answer := <-c.answer:
		if answer.ReasonCode >= firstRefusal {
			return accepted{}, refusal("the server refused the connection", answer.ReasonCode, answer.Properties)
		}
		result := accepted{maximumQoS: 2}
		if maximum := answer.Properties.MaximumQOS; maximum != nil {
			result.maximumQoS = int(*maximum)
		}
		for _, property := range answer.Properties.User {
			result.properties = append(result.properties, userProperty{property.Key, property.Value})
		}
		return result, nil
	case <-c.ended:
		return accepted{}, errEnded()
	}
}

func (c *mqttConnection) dial() (*websocket.Conn, error) {
	// A transport of its own: its settings, and no idle connections that outlive the client.
	transport := &http.Transport{Proxy: http.ProxyFromEnvironment, TLSClientConfig: tlsConfig(c.request.tlsConfig)}
	defer transport.CloseIdleConnections()
	socket, _, err := websocket.Dial(c.ctx, c.request.url, &websocket.DialOptions{
		HTTPClient:   &http.Client{Transport: transport},
		Subprotocols: []string{"mqtt"},
	})
	if err != nil {
		return nil, err
	}
	socket.SetReadLimit(-1) // a message can hold many packets, and those have a limit
	return socket, nil
}

func tlsConfig(config *tls.Config) *tls.Config {
	if config == nil {
		return nil
	}
	return config.Clone()
}

func refusal(message string, code byte, properties *packets.Properties) error {
	words := ""
	if properties != nil {
		words = properties.ReasonString
	}
	if words == "" {
		words = refusals[code]
	}
	return &ConnectError{message: message + ": " + describe(fmt.Sprintf("0x%02X", code), words), ReasonCode: int(code)}
}

var refusals = map[byte]string{
	0x81: "malformed packet",
	0x82: "protocol error",
	0x84: "unsupported protocol version",
	0x85: "client identifier not valid",
	0x86: "bad user name or password",
	0x87: "not authorized",
	0x88: "server unavailable",
	0x89: "server busy",
	0x8A: "banned",
	0x95: "packet too large",
	0x97: "quota exceeded",
	0x9F: "connection rate exceeded",
}

func errEnded() error {
	return &ConnectError{message: "the connection ended"}
}

func (c *mqttConnection) subscribe(topic string, qos int) error {
	c.mutex.Lock()
	id := c.nextPacketID()
	answer := make(chan byte, 1)
	c.subscribing[id] = answer
	c.put(&packets.Subscribe{
		PacketID: id, Subscriptions: []packets.SubOptions{{Topic: topic, QoS: byte(qos)}}, Properties: &packets.Properties{},
	})
	c.mutex.Unlock()

	select {
	case code := <-answer:
		if code >= firstRefusal {
			return refusal("the server refused the subscription to the inbox", code, nil)
		}
		return nil
	case <-c.ended:
		return errEnded()
	}
}

func (c *mqttConnection) probe() error {
	c.mutex.Lock()
	answer := c.ping()
	c.mutex.Unlock()
	select {
	case <-answer:
		return nil
	case <-c.ended:
		return errEnded()
	}
}

func (c *mqttConnection) publish(topic string, payload []byte, qos, limit int, patience time.Duration) bool {
	c.mutex.Lock()
	defer c.mutex.Unlock()
	if len(c.unacknowledged)+len(c.waiting) >= limit {
		return false
	}
	message := waitingMessage{topic: topic, payload: payload, qos: qos}
	if patience > 0 {
		message.deadline = c.now() + patience
	}
	switch {
	case c.isClosed: // the client hears of it in a moment
	case len(c.unacknowledged) >= c.receiveMaximum:
		c.waiting = append(c.waiting, message)
	default:
		c.send(message)
	}
	return true
}

func (c *mqttConnection) close() {
	c.mutex.Lock()
	defer c.mutex.Unlock()
	if c.isClosed {
		return
	}
	if !c.isOpen {
		// There is nobody to say goodbye to.
		c.cancel()
	}
	c.put(&packets.Disconnect{Properties: &packets.Properties{}})
	c.endLocked()
	// The writer goes on until everything has left, the DISCONNECT last.
	time.AfterFunc(goodbyeTimeout, c.cancel)
}

func (c *mqttConnection) wait() {
	<-c.gone
}

// The WebSocket

// write sends what waits, until the connection is closed and nothing waits any more. The socket is its own to close.
func (c *mqttConnection) write(socket *websocket.Conn) {
	defer close(c.gone)
	defer c.cancel()
	defer socket.CloseNow()
	var buffer bytes.Buffer
	var timed []timedPacket
	for {
		select {
		case <-c.hasOutgoing:
		case <-c.ctx.Done():
			return
		}
		c.mutex.Lock()
		buffer, c.outgoing = c.outgoing, buffer
		timed, c.timed = c.timed, timed[:0]
		c.unsentAnswers = 0
		isClosed := c.isClosed
		c.mutex.Unlock()

		if !c.writeAll(socket, buffer.Bytes(), timed) {
			return // the reader hears of it too
		}
		if buffer.Cap() > maxKeptBuffer {
			buffer, timed = bytes.Buffer{}, nil
		}
		buffer.Reset()
		if isClosed {
			// The server ends the connection when it has read everything.
			select {
			case <-c.readAll:
			case <-c.ctx.Done():
			}
			return
		}
	}
}

// writeAll sends packets, without the messages whose time is up when it is their turn. It is false when the socket is gone.
func (c *mqttConnection) writeAll(socket *websocket.Conn, data []byte, timed []timedPacket) bool {
	position := 0
	for position < len(data) {
		end := min(position+maxFrame, len(data))
		if len(timed) > 0 && timed[0].start < end {
			position, end, timed = c.leaveOutLate(position, end, timed)
		}
		if position < end && socket.Write(c.ctx, websocket.MessageBinary, data[position:end]) != nil {
			return false
		}
		position = end
	}
	return true
}

// leaveOutLate looks at the messages that begin in the next frame. It returns where the frame begins and ends without the
// late ones, and the messages behind it. A frame ends before a late message, and a message that has begun is sent whole.
func (c *mqttConnection) leaveOutLate(position, end int, timed []timedPacket) (int, int, []timedPacket) {
	c.mutex.Lock()
	defer c.mutex.Unlock()
	now := c.now()
	for len(timed) > 0 && timed[0].start < end {
		packet := timed[0]
		if now >= packet.deadline {
			if packet.start > position {
				return position, packet.start, timed
			}
			// Its id and its place are free again.
			c.acknowledged(packet.id)
			position, end = packet.end, max(packet.end, end)
		}
		timed = timed[1:]
	}
	return position, end, timed
}

// read reads the socket to its end.
func (c *mqttConnection) read(socket *websocket.Conn) {
	defer close(c.readAll)
	reader := bufio.NewReader(&messageReader{ctx: c.ctx, socket: socket})
	reasonCode := 0
	for {
		if err := checkSize(reader, c.request.maxPacket); err != nil {
			break
		}
		packet, err := packets.ReadPacket(reader)
		if err != nil {
			break
		}
		if disconnect, ok := packet.Content.(*packets.Disconnect); ok {
			reasonCode = int(disconnect.ReasonCode)
			break
		}
		if !c.received(packet) {
			break
		}
	}

	c.mutex.Lock()
	wasClosed := c.isClosed
	c.endLocked()
	c.mutex.Unlock()
	if wasClosed {
		return
	}
	c.cancel()
	if c.isOpen { // it does not change any more
		c.request.onClosed(reasonCode)
	}
}

// checkSize fails when the next packet is larger than maxPacket. It takes nothing from the reader: the library makes room for
// a whole packet as soon as it has read how long it is.
func checkSize(reader *bufio.Reader, maxPacket int) error {
	// The length follows the first byte, 7 bits in each of at most 4 bytes, the lowest first.
	length := 0
	for i := 1; i <= 4; i++ {
		start, err := reader.Peek(i + 1)
		if err != nil {
			return err
		}
		length |= int(start[i]&0x7F) << (7 * (i - 1))
		if start[i] < 0x80 {
			if i+1+length > maxPacket {
				return errors.New("the packet is larger than the client accepts")
			}
			return nil
		}
	}
	return errors.New("the length of the packet is not MQTT")
}

// messageReader is what the binary messages of a WebSocket hold, one after the other. A message can hold several packets, or
// a part of one.
type messageReader struct {
	ctx     context.Context
	socket  *websocket.Conn
	current io.Reader
}

func (r *messageReader) Read(p []byte) (int, error) {
	for {
		if r.current == nil {
			kind, message, err := r.socket.Reader(r.ctx)
			if err != nil {
				return 0, err
			}
			if kind != websocket.MessageBinary {
				return 0, errors.New("a text message is not MQTT")
			}
			r.current = message
		}
		n, err := r.current.Read(p)
		if err == io.EOF {
			r.current, err = nil, nil
			if n == 0 {
				continue
			}
		}
		return n, err
	}
}

// answerWith adds an answer to a packet of the server to those the writer sends. The mutex is held.
func (c *mqttConnection) answerWith(packet io.WriterTo) {
	c.unsentAnswers++
	c.put(packet)
}

// put adds a packet to those the writer sends. The mutex is held, as it is for everything below but received.
func (c *mqttConnection) put(packet io.WriterTo) {
	if c.isClosed {
		return
	}
	packet.WriteTo(&c.outgoing) // a buffer takes everything
	select {
	case c.hasOutgoing <- struct{}{}:
	default:
	}
}

// What arrives

// received is false when too many answers wait for the network: the server sends, and does not read.
func (c *mqttConnection) received(packet *packets.ControlPacket) bool {
	if message, ok := packet.Content.(*packets.Publish); ok {
		return c.receivedMessage(message)
	}
	c.mutex.Lock()
	defer c.mutex.Unlock()
	switch content := packet.Content.(type) {
	case *packets.Puback:
		c.acknowledged(content.PacketID)
	case *packets.Pubcomp:
		c.acknowledged(content.PacketID)
	case *packets.Pubrec:
		if content.ReasonCode < firstRefusal {
			c.answerWith(&packets.Pubrel{PacketID: content.PacketID, Properties: &packets.Properties{}})
		} else {
			c.acknowledged(content.PacketID)
		}
	case *packets.Pubrel:
		c.answerWith(&packets.Pubcomp{PacketID: content.PacketID, Properties: &packets.Properties{}})
	case *packets.Pingresp:
		if len(c.pings) > 0 {
			close(c.pings[0])
			c.pings = c.pings[1:]
		}
	case *packets.Suback:
		if answer := c.subscribing[content.PacketID]; answer != nil && len(content.Reasons) > 0 {
			delete(c.subscribing, content.PacketID)
			answer <- content.Reasons[0]
		}
	case *packets.Connack:
		c.connected(content)
	}
	return c.unsentAnswers <= maxUnsentAnswers
}

func (c *mqttConnection) receivedMessage(message *packets.Publish) bool {
	c.mutex.Lock()
	switch message.QoS {
	case 1:
		c.answerWith(&packets.Puback{PacketID: message.PacketID, Properties: &packets.Properties{}})
	case 2:
		c.answerWith(&packets.Pubrec{PacketID: message.PacketID, Properties: &packets.Properties{}})
	}
	isClosed := c.isClosed
	mayGoOn := c.unsentAnswers <= maxUnsentAnswers
	c.mutex.Unlock()
	// At QoS 2 too, and not only once the server has released it: a server sends nothing twice on the same connection.
	if !isClosed {
		c.request.onMessage(message.Payload)
	}
	return mayGoOn
}

func (c *mqttConnection) connected(answer *packets.Connack) {
	if c.isAnswered || c.isClosed {
		return
	}
	c.isAnswered = true
	if answer.ReasonCode < firstRefusal {
		c.isOpen = true
		if maximum := answer.Properties.ReceiveMaximum; maximum != nil {
			c.receiveMaximum = int(*maximum)
		}
		if keepAlive := answer.Properties.ServerKeepAlive; keepAlive != nil {
			c.keepAlive = time.Duration(*keepAlive) * time.Second
		}
		c.stayAliveLater()
	}
	c.answer <- answer
}

func (c *mqttConnection) acknowledged(id uint16) {
	delete(c.unacknowledged, id)
	if len(c.waiting) > 0 && !c.isClosed && len(c.unacknowledged) < c.receiveMaximum {
		next := c.waiting[0]
		c.waiting[0] = waitingMessage{}
		c.waiting = c.waiting[1:]
		c.send(next)
	}
}

func (c *mqttConnection) send(message waitingMessage) {
	id := c.nextPacketID()
	c.unacknowledged[id] = struct{}{}
	start := c.outgoing.Len()
	c.put(&packets.Publish{
		Topic: message.topic, Payload: message.payload, QoS: byte(message.qos), PacketID: id, Properties: &packets.Properties{},
	})
	if message.deadline > 0 {
		c.timed = append(c.timed, timedPacket{start, c.outgoing.Len(), id, message.deadline})
	}
}

func (c *mqttConnection) nextPacketID() uint16 {
	for {
		c.lastPacketID++
		_, isUnacknowledged := c.unacknowledged[c.lastPacketID]
		_, isSubscribing := c.subscribing[c.lastPacketID]
		if c.lastPacketID != 0 && !isUnacknowledged && !isSubscribing {
			return c.lastPacketID
		}
	}
}

// The keep-alive

func (c *mqttConnection) ping() chan struct{} {
	answer := make(chan struct{})
	c.pings = append(c.pings, answer)
	c.put(&packets.Pingreq{})
	return answer
}

// stayAliveLater has the next ping sent well before the server would miss the client. A server that asks for no keep-alive
// gets none.
func (c *mqttConnection) stayAliveLater() {
	if c.keepAlive > 0 && !c.isClosed {
		c.keepAliveTimer = time.AfterFunc(c.keepAlive*3/4, c.stayAlive)
	}
}

// stayAlive sends a ping, and ends the connection when the one before had no answer. It is called without the mutex.
func (c *mqttConnection) stayAlive() {
	c.mutex.Lock()
	defer c.mutex.Unlock()
	if c.keepAlivePing != nil {
		select {
		case <-c.keepAlivePing:
		default:
			c.cancel() // the reader hears of it
			return
		}
	}
	c.keepAlivePing = c.ping()
	c.stayAliveLater()
}

// The end

// end is for a connection that could not be made. It is called without the mutex.
func (c *mqttConnection) end() {
	c.mutex.Lock()
	defer c.mutex.Unlock()
	c.endLocked()
	c.cancel()
}

// endLocked ends the calls that wait.
func (c *mqttConnection) endLocked() {
	if c.isClosed {
		return
	}
	c.isClosed = true
	if c.keepAliveTimer != nil {
		c.keepAliveTimer.Stop()
	}
	close(c.ended)
}
