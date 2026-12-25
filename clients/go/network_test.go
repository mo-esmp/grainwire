package grainwire

import (
	"bytes"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/binary"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"
	"github.com/eclipse/paho.golang/packets"
)

// network lies between the client and the test server, and can go silent, stand still, be cut or speak TLS.
type network struct {
	*testing.T
	server   int
	listener net.Listener

	mutex   sync.Mutex
	changed *sync.Cond
	// Connections made so far, and how many of them the client has closed.
	opened, closed int
	// Those up to this number pass nothing on.
	silent int
	stands bool
	sides  []net.Conn
	// What the client sent on the newest connection.
	sent bytes.Buffer
}

func newNetwork(t *testing.T, certificate *tls.Certificate) *network {
	t.Helper()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	if certificate != nil {
		listener = tls.NewListener(listener, &tls.Config{Certificates: []tls.Certificate{*certificate}})
	}
	n := &network{T: t, server: liveServer(t).port, listener: listener}
	n.changed = sync.NewCond(&n.mutex)
	var running sync.WaitGroup
	running.Go(func() {
		for {
			client, err := listener.Accept()
			if err != nil {
				return
			}
			server, err := net.Dial("tcp", fmt.Sprintf("127.0.0.1:%d", n.server))
			if err != nil {
				client.Close()
				continue
			}
			n.mutex.Lock()
			n.opened++
			number := n.opened
			n.sent.Reset()
			n.sides = append(n.sides, client, server)
			n.mutex.Unlock()
			running.Go(func() {
				n.pass(number, client, server, true)
				n.change(func() { n.closed++ })
			})
			running.Go(func() { n.pass(number, server, client, false) })
		}
	})
	t.Cleanup(func() {
		listener.Close()
		n.goOn()
		n.cut()
		running.Wait()
	})
	return n
}

func (n *network) pass(number int, from, to net.Conn, isOfClient bool) {
	defer to.Close()
	buffer := make([]byte, 65536)
	for {
		size, err := from.Read(buffer)
		if err != nil {
			return
		}
		n.mutex.Lock()
		for n.stands {
			n.changed.Wait()
		}
		isSilent := number <= n.silent
		if isOfClient && number == n.opened && !isSilent {
			n.sent.Write(buffer[:size])
		}
		n.mutex.Unlock()
		if !isSilent {
			to.Write(buffer[:size])
		}
	}
}

func (n *network) change(change func()) {
	n.mutex.Lock()
	defer n.mutex.Unlock()
	change()
	n.changed.Broadcast()
}

func (n *network) port() int {
	return n.listener.Addr().(*net.TCPAddr).Port
}

func (n *network) url() string {
	return fmt.Sprintf("ws://127.0.0.1:%d/mqtt", n.port())
}

func (n *network) counts() (opened, closed int) {
	n.mutex.Lock()
	defer n.mutex.Unlock()
	return n.opened, n.closed
}

func (n *network) hasClosed(count int) func() bool {
	return func() bool {
		_, closed := n.counts()
		return closed == count
	}
}

// loseConnections has the connections that are there pass nothing on any more, and nobody is told. New ones work.
func (n *network) loseConnections() {
	n.change(func() { n.silent = n.opened })
}

// cut ends every connection, and nobody says why.
func (n *network) cut() {
	n.mutex.Lock()
	defer n.mutex.Unlock()
	for _, side := range n.sides {
		side.Close()
	}
}

// standStill has nothing pass until goOn. What the client sends fills the buffers on the way.
func (n *network) standStill() {
	n.change(func() { n.stands = true })
}

func (n *network) goOn() {
	n.change(func() { n.stands = false })
}

// toClient puts something into what the server sends on the newest connection.
func (n *network) toClient(data string) {
	n.mutex.Lock()
	defer n.mutex.Unlock()
	if _, err := n.sides[len(n.sides)-2].Write([]byte(data)); err != nil {
		n.Error(err)
	}
}

type frame struct {
	first   byte
	payload string
}

// frames returns the WebSocket frames that the client sent on the newest connection.
func (n *network) frames() (frames []frame) {
	n.mutex.Lock()
	defer n.mutex.Unlock()
	_, data, _ := bytes.Cut(n.sent.Bytes(), []byte("\r\n\r\n"))
	for len(data) > 0 {
		if data[1]&128 == 0 {
			n.Fatal("a client masks what it sends")
		}
		start, size := 2, int(data[1]&127)
		switch size {
		case 126:
			start, size = 4, int(binary.BigEndian.Uint16(data[2:]))
		case 127:
			start, size = 10, int(binary.BigEndian.Uint64(data[2:]))
		}
		mask, payload := data[start:start+4], bytes.Clone(data[start+4:start+4+size])
		for i := range payload {
			payload[i] ^= mask[i%4]
		}
		frames = append(frames, frame{data[0], string(payload)})
		data = data[start+4+size:]
	}
	return frames
}

// newCertificate returns a certificate for the host name localhost that nobody has signed, and what a client trusts it with.
func newCertificate(t *testing.T) (*tls.Certificate, *tls.Config) {
	t.Helper()
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	template := &x509.Certificate{
		SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "localhost"}, DNSNames: []string{"localhost"},
		NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour),
	}
	der, err := x509.CreateCertificate(rand.Reader, template, template, key.Public(), key)
	if err != nil {
		t.Fatal(err)
	}
	certificate, err := x509.ParseCertificate(der)
	if err != nil {
		t.Fatal(err)
	}
	trusted := x509.NewCertPool()
	trusted.AddCert(certificate)
	return &tls.Certificate{Certificate: [][]byte{der}, PrivateKey: key}, &tls.Config{RootCAs: trusted}
}

// scriptPatience is how long a scripted server waits for a packet of the client.
const scriptPatience = 10 * time.Second

// mqttServer is a server that the test scripts, packet by packet.
type mqttServer struct {
	*testing.T
	socket *websocket.Conn
	stream net.Conn
}

// scriptedServer serves every connection that is made to it, one test function for each.
func scriptedServer(t *testing.T, serve func(server *mqttServer)) string {
	t.Helper()
	server := httptest.NewServer(http.HandlerFunc(func(response http.ResponseWriter, request *http.Request) {
		socket, err := websocket.Accept(response, request, &websocket.AcceptOptions{Subprotocols: []string{"mqtt"}})
		if err != nil {
			t.Error(err)
			return
		}
		defer socket.CloseNow()
		serve(&mqttServer{t, socket, websocket.NetConn(request.Context(), socket, websocket.MessageBinary)})
	}))
	t.Cleanup(server.Close)
	return "ws" + strings.TrimPrefix(server.URL, "http") + "/mqtt"
}

// next returns the packet the client sends next, and nil when the connection ends first. A client that sends nothing for too
// long fails the test, and its connection is ended, so that nothing in the test goes on waiting for the server.
func (s *mqttServer) next() *packets.ControlPacket {
	s.Helper()
	deadline := time.Now().Add(scriptPatience)
	s.stream.SetReadDeadline(deadline)
	packet, err := packets.ReadPacket(s.stream)
	if err != nil {
		if !time.Now().Before(deadline) {
			s.Errorf("the client sent nothing the server could read within %v", scriptPatience)
		}
		return nil
	}
	return packet
}

// expect returns what the next packet holds, which must be one of this kind.
func expect[P any](s *mqttServer) *P {
	s.Helper()
	packet := s.next()
	if packet == nil {
		s.Errorf("the client ended the connection before it sent a %T", new(P))
		return new(P)
	}
	content, ok := any(packet.Content).(*P)
	if !ok {
		s.Errorf("the client sent a %T, not a %T", packet.Content, new(P))
		return new(P)
	}
	return content
}

func (s *mqttServer) send(packet io.WriterTo) {
	var data bytes.Buffer
	packet.WriteTo(&data)
	s.write(data.String())
}

func (s *mqttServer) write(data string) {
	s.stream.SetWriteDeadline(time.Now().Add(scriptPatience))
	s.stream.Write([]byte(data)) // a client that is gone already is what some tests are about
}

// accept answers the client's first packet.
func (s *mqttServer) accept(properties packets.Properties) {
	s.Helper()
	expect[packets.Connect](s)
	s.send(&packets.Connack{Properties: &properties})
}

func (s *mqttServer) untilClosed() {
	s.Helper()
	for s.next() != nil {
	}
}
