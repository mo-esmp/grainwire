package grainwire

import (
	"bytes"
	"context"
	"crypto/tls"
	"encoding/json"
	"fmt"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"
	"github.com/eclipse/paho.golang/packets"
)

// The client's MQTT connection, against the test server and against one that the test scripts: what the other scripted tests
// take for granted.

func connectTo(t *testing.T, url string, options Options) *Client {
	t.Helper()
	options.Username, options.ReconnectDelay = "alice", 100*time.Millisecond
	client, err := Connect(t.Context(), url, &options)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(client.Close)
	return client
}

func createRoom(t *testing.T, client *Client) *Room {
	t.Helper()
	room, err := client.Join(t.Context(), "counter", newID(), &JoinOptions{Create: true})
	if err != nil {
		t.Fatal(err)
	}
	return room
}

func add(t *testing.T, room *Room, value int) (result int) {
	t.Helper()
	if err := room.Request(t.Context(), "add", amount(value), &result); err != nil {
		t.Fatal(err)
	}
	return result
}

// direct is a connection by itself, without a client.
type direct struct {
	connection
	*testing.T
	messages log[map[string]any]
	closings log[int]
}

func newDirect(t *testing.T, url string) (*direct, string) {
	d := &direct{T: t}
	id := "direct-" + newID()
	d.connection = newMQTTConnection(transportRequest{url: url, clientID: id, keepAlive: 60,
		maxPacket: defaultIncomingMessageBytes,
		onMessage: func(payload []byte) {
			var message map[string]any
			if err := json.Unmarshal(payload, &message); err != nil {
				t.Error(err)
			}
			d.messages.add(message)
		},
		onClosed: d.closings.add,
	})
	t.Cleanup(d.connection.close)
	// Ends the calls that wait for an answer, should one never come.
	limit := time.AfterFunc(time.Minute, func() {
		t.Error("the test still uses its connection after a minute")
		d.connection.close()
	})
	t.Cleanup(func() { limit.Stop() })
	return d, id
}

func openDirect(t *testing.T, url string) (*direct, accepted) {
	t.Helper()
	d, id := newDirect(t, url)
	accepted, err := d.open("alice", nil)
	if err == nil {
		err = d.subscribe(inboxTopic(id), 0)
	}
	if err != nil {
		t.Fatal(err)
	}
	return d, accepted
}

func (d *direct) send(path, body string, qos, limit int) bool {
	return d.publish("rooms/counter/"+path, []byte(body), qos, limit, 0)
}

func (d *direct) reply(cmd string) string {
	d.Helper()
	status := ""
	until(d.T, "the reply to "+cmd, func() bool {
		for _, message := range d.messages.all() {
			if message["cmd"] == cmd {
				status, _ = message["status"].(string)
			}
		}
		return status != ""
	})
	return status
}

func Test_a_network_that_went_silent_is_found_by_Resume_and_its_socket_is_closed(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	client := connectTo(t, network.url(), Options{})
	var states log[ClientState]
	client.OnStateChange(states.add)
	room := createRoom(t, client)
	equal(t, "result", add(t, room, 1), 1)

	// On a connection that answers, Resume changes nothing.
	client.Resume()
	time.Sleep(300 * time.Millisecond)
	equal(t, "states", states.count(), 0)

	network.loseConnections()
	client.Resume()
	until(t, "the client finds out and is back", func() bool { return states.count() == 2 })
	equal(t, "states", states.all(), []ClientState{Reconnecting, Connected})
	equal(t, "result", add(t, room, 1), 2)
	until(t, "the old socket is closed", network.hasClosed(1))
	opened, _ := network.counts()
	equal(t, "connections", opened, 2)
}

func Test_the_reason_the_server_gives_for_closing_arrives_once(t *testing.T) {
	t.Parallel()
	d, _ := newDirect(t, liveServer(t).url())
	token := "expires-in-ms:700"
	accepted, err := d.open("alice", &token)
	equal(t, "open", err, nil)
	player, _ := accepted.property(playerProperty)
	equal(t, "player", player, "alice")
	equal(t, "maximum QoS", accepted.maximumQoS, 2)
	until(t, "the server closes", func() bool { return d.closings.count() > 0 })
	d.wait()
	equal(t, "closings", d.closings.all(), []int{0xA0})
	d.close()
	d.close()
}

func Test_a_connection_that_is_cut_says_so_once_and_without_a_reason(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	d, _ := openDirect(t, network.url())
	network.cut()
	until(t, "the connection ends", func() bool { return d.closings.count() > 0 })
	d.wait()
	equal(t, "closings", d.closings.all(), []int{0})
	failsWith[*ConnectError](t, d.probe())
}

func Test_a_connection_that_is_closed_says_nothing_more_also_when_it_was_still_being_made(t *testing.T) {
	t.Parallel()
	open, _ := openDirect(t, liveServer(t).url())
	open.send("x/sys/leave", `{"cmd":"c1"}`, 1, 1000)
	open.close()

	network := newNetwork(t, nil)
	network.standStill()
	slow, _ := newDirect(t, network.url())
	opening := begin(func() (accepted, error) { return slow.open("alice", nil) })
	until(t, "the attempt has begun", func() bool { opened, _ := network.counts(); return opened == 1 })
	slow.close()
	until(t, "the attempt ends", opening.isOver)
	failsWith[*ConnectError](t, opening.failed(t))
	network.goOn()
	until(t, "the socket is closed", network.hasClosed(1))
	open.wait()
	slow.wait()
	equal(t, "what they said", open.messages.count()+open.closings.count()+slow.messages.count()+slow.closings.count(), 0)
}

func Test_closing_sends_what_waits_and_tells_the_server(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	d, _ := openDirect(t, network.url())
	for i := range 3 {
		d.send("x/sys/leave", fmt.Sprintf(`{"cmd":"c%d"}`, i), 1, 1000)
	}
	d.close()
	d.wait()
	until(t, "the socket is closed", network.hasClosed(1))
	sent := ""
	for _, frame := range network.frames() {
		if frame.first == 0x82 {
			sent += frame.payload
		}
	}
	for i := range 3 {
		check(t, fmt.Sprintf("c%d was sent", i), strings.Contains(sent, fmt.Sprintf(`"c%d"`, i)))
	}
	check(t, "the last packet is MQTT's goodbye", strings.HasSuffix(sent, "\xe0\x02\x00\x00"))
}

func Test_closing_takes_a_second_and_no_more_with_a_network_that_takes_nothing(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	d, _ := openDirect(t, network.url())
	network.standStill()
	d.send("x/sys/leave", `{"cmd":"c","pad":"`+strings.Repeat("x", 20_000_000)+`"}`, 1, 1000)
	started := time.Now()
	d.close()
	check(t, "closing does not wait", time.Since(started) < 500*time.Millisecond)
	d.wait()
	took := time.Since(started)
	check(t, fmt.Sprintf("it took %v", took), took > 900*time.Millisecond && took < 3*time.Second)
	equal(t, "closings", d.closings.count(), 0)
}

func Test_a_server_that_is_not_there_or_speaks_something_else_is_a_connect_error(t *testing.T) {
	t.Parallel()
	for _, url := range []string{
		"ws://127.0.0.1:1/mqtt", fmt.Sprintf("ws://127.0.0.1:%d/health", liveServer(t).port), "ws://no-such-host.invalid/mqtt",
	} {
		_, err := Connect(t.Context(), url, nil)
		equal(t, "reason code", failsWith[*ConnectError](t, err).ReasonCode, 0)
	}
}

func Test_the_query_of_the_address_reaches_the_server(t *testing.T) {
	t.Parallel()
	// Asked for in the address, as a client of a later protocol version would.
	_, accepted := openDirect(t, liveServer(t).url()+"?gw-format=msgpack")
	format, _ := accepted.property("gw-format")
	equal(t, "format", format, "msgpack")
}

func Test_a_subscription_the_server_refuses_fails(t *testing.T) {
	t.Parallel()
	d, _ := newDirect(t, liveServer(t).url())
	_, err := d.open("alice", nil)
	equal(t, "open", err, nil)
	code := failsWith[*ConnectError](t, d.subscribe(inboxTopic("somebody-else"), 0)).ReasonCode
	check(t, fmt.Sprintf("0x%X is a refusal", code), code >= 0x80)
}

func Test_what_does_not_fit_into_a_packet_is_refused_and_not_cut(t *testing.T) {
	t.Parallel()
	url := liveServer(t).url()
	large := strings.Repeat("x", 65_536)
	_, err := Connect(t.Context(), url, &Options{Token: func(context.Context) (string, error) { return large, nil }})
	check(t, "the error says so", strings.Contains(failsWith[*ConnectError](t, err).Error(), "too long"))
	_, err = Connect(t.Context(), url, &Options{Username: large})
	failsWith[*ConnectError](t, err)
}

func Test_a_ping_of_the_server_is_answered_and_the_connection_goes_on(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	room := createRoom(t, connectTo(t, network.url(), Options{}))
	network.toClient("\x89\x04ping")
	until(t, "the answer", func() bool {
		for _, frame := range network.frames() {
			if frame.first == 0x8A && frame.payload == "ping" {
				return true
			}
		}
		return false
	})
	equal(t, "result", add(t, room, 1), 1)
	opened, _ := network.counts()
	equal(t, "connections", opened, 1)
}

func Test_C36_a_leave_and_the_join_right_behind_it_reach_the_server_in_that_order(t *testing.T) {
	for _, qos := range []int{1, 2} {
		t.Run(fmt.Sprintf("QoS %d", qos), func(t *testing.T) {
			t.Parallel()
			d, _ := openDirect(t, liveServer(t).url())
			id := newID()
			d.send(id+"/sys/join", `{"cmd":"join0","create":true}`, qos, 1000)
			equal(t, "join0", d.reply("join0"), "ok")
			for i := 1; i <= 50; i++ {
				d.send(id+"/sys/leave", fmt.Sprintf(`{"cmd":"leave%d"}`, i), qos, 1000)
				d.send(id+"/sys/join", fmt.Sprintf(`{"cmd":"join%d"}`, i), qos, 1000)
				equal(t, "join", d.reply(fmt.Sprintf("join%d", i)), "ok")
				d.send(id+"/cmd/add", fmt.Sprintf(`{"cmd":"add%d","d":{"amount":1}}`, i), qos, 1000)
				equal(t, "add", d.reply(fmt.Sprintf("add%d", i)), "ok")
			}
		})
	}
}

func Test_a_connection_that_stands_still_takes_so_many_messages_and_no_more_and_sends_all_it_took(t *testing.T) {
	for _, qos := range []int{1, 2} {
		t.Run(fmt.Sprintf("QoS %d", qos), func(t *testing.T) {
			t.Parallel()
			network := newNetwork(t, nil)
			d, _ := openDirect(t, network.url())
			network.standStill()
			large := `{"cmd":"c","pad":"` + strings.Repeat("x", 30_000) + `"}`
			taken := 0
			for d.send("x/sys/leave", large, qos, 100) {
				taken++
			}
			equal(t, "taken", taken, 100)
			time.Sleep(300 * time.Millisecond)
			check(t, "it takes no more", !d.send("x/sys/leave", large, qos, 100))
			// Those with a higher limit still have places.
			check(t, "it takes one with a higher limit", d.send("x/sys/leave", large, qos, 200))

			// It takes one with a limit of 1 only when nothing of the others waits any more.
			network.goOn()
			until(t, "every message to leave", func() bool { return d.send("x/sys/leave", `{"cmd":"last"}`, qos, 1) })
			equal(t, "probe", d.probe(), nil)
			d.reply("last")
			equal(t, "closings", d.closings.count(), 0)
			opened, _ := network.counts()
			equal(t, "connections", opened, 1)
		})
	}
}

func Test_an_app_that_sends_faster_than_the_network_is_told_so(t *testing.T) {
	t.Parallel()
	network := newNetwork(t, nil)
	client := connectTo(t, network.url(), Options{})
	room := createRoom(t, client)
	network.standStill()
	sent := 0
	for ; sent < 5000; sent++ {
		// Not one that comes back to this client: the server closes a connection for which too much waits.
		if err := room.Send("say-to-others", say(strings.Repeat("x", 10_000))); err != nil {
			failsAs(t, err, ErrNotSent)
			break
		}
	}
	equal(t, "sent", sent, 1000)
	// The client's own messages, the answer to Resume say, still have places.
	client.Resume()
	network.goOn()
	time.Sleep(time.Second)
	equal(t, "state", client.State(), Connected)
	opened, _ := network.counts()
	equal(t, "connections", opened, 1)
}

func Test_messages_are_sent_in_order_and_large_ones_arrive_whole(t *testing.T) {
	t.Parallel()
	room := createRoom(t, connectTo(t, liveServer(t).url(), Options{}))
	var said log[string]
	room.On("said", func(e Event) { said.add(textOf(e)) })
	var want []string
	for i := range 500 {
		want = append(want, fmt.Sprint(i))
		equal(t, "send", room.Send("say", say(want[i])), nil)
		// The server drops commands of a client that has too many under way.
		if i%20 == 0 {
			equal(t, "request", room.Request(t.Context(), "typing", nil, nil), nil)
		}
	}
	until(t, "every message", func() bool { return said.count() == 500 })
	equal(t, "said", said.all(), want)

	large := strings.Repeat("abcdefgh", 5000)
	equal(t, "request", room.Request(t.Context(), "say", say(large), nil), nil)
	until(t, "the large one", func() bool { return said.count() == 501 })
	check(t, "it is whole", said.last() == large)
}

func Test_connects_over_TLS_to_a_host_whose_certificate_is_trusted(t *testing.T) {
	t.Parallel()
	certificate, trusted := newCertificate(t)
	network := newNetwork(t, certificate)
	local := fmt.Sprintf("wss://localhost:%d/mqtt", network.port())
	room := createRoom(t, connectTo(t, local, Options{TLSConfig: trusted}))
	equal(t, "result", add(t, room, 2), 2)
	var said log[string]
	room.On("said", func(e Event) { said.add(textOf(e)) })
	// More than one TLS record.
	large := strings.Repeat("0123456789", 5000)
	equal(t, "request", room.Request(t.Context(), "say", say(large), nil), nil)
	until(t, "the large one", func() bool { return said.count() == 1 })
	check(t, "it is whole", said.last() == large)

	// Not one that nobody it trusts has signed, nor one that is for another host.
	other := fmt.Sprintf("wss://127.0.0.1:%d/mqtt", network.port())
	for url, config := range map[string]*tls.Config{local: nil, other: trusted} {
		_, err := Connect(t.Context(), url, &Options{TLSConfig: config})
		check(t, url, strings.Contains(failsWith[*ConnectError](t, err).Error(), "certificate"))
	}
}

// A server that the test scripts

// scriptedDirect connects to a server that does what the script says. The script is over when the test is.
func scriptedDirect(t *testing.T, script func(server *mqttServer)) *direct {
	t.Helper()
	done := make(chan struct{})
	url := scriptedServer(t, func(server *mqttServer) {
		defer close(done)
		script(server)
	})
	d, _ := newDirect(t, url)
	t.Cleanup(func() {
		select {
		case <-done:
		case <-time.After(scriptPatience + 5*time.Second):
			t.Error("the server's script does not end")
		}
	})
	return d
}

func (d *direct) mustOpen() {
	d.Helper()
	if _, err := d.open("alice", nil); err != nil {
		d.Fatal(err)
	}
}

func publishAll(d *direct, qos, limit int, payloads ...string) (taken []bool) {
	for _, payload := range payloads {
		taken = append(taken, d.publish("t", []byte(payload), qos, limit, 0))
	}
	return taken
}

func short(value uint16) *uint16 {
	return &value
}

func Test_the_first_packet_names_the_client_and_asks_for_no_session(t *testing.T) {
	t.Parallel()
	var connect *packets.Connect
	d := scriptedDirect(t, func(server *mqttServer) {
		connect = expect[packets.Connect](server)
		server.send(&packets.Connack{Properties: &packets.Properties{}})
	})
	token := ""
	_, err := d.open("alice", &token)
	equal(t, "open", err, nil)
	check(t, "a clean start", connect.CleanStart && connect.Properties.SessionExpiryInterval == nil)
	equal(t, "keep-alive", connect.KeepAlive, uint16(60))
	// An empty token is one too.
	check(t, "user and password", connect.Username == "alice" && connect.PasswordFlag && len(connect.Password) == 0)
}

func Test_a_refusal_says_why(t *testing.T) {
	t.Parallel()
	for reason, want := range map[string]string{"why": "why (0x87)", "": "not authorized (0x87)"} {
		d := scriptedDirect(t, func(server *mqttServer) {
			expect[packets.Connect](server)
			server.send(&packets.Connack{ReasonCode: 0x87, Properties: &packets.Properties{ReasonString: reason}})
		})
		_, err := d.open("alice", nil)
		refused := failsWith[*ConnectError](t, err)
		equal(t, "reason code", refused.ReasonCode, 0x87)
		check(t, refused.Error(), strings.HasSuffix(refused.Error(), want))
		equal(t, "closings", d.closings.count(), 0)
	}
}

func Test_a_server_that_refuses_more_than_once_keeps_nobody_waiting(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		expect[packets.Connect](server)
		// All in one message: they are read one right after the other.
		server.write(strings.Repeat("\x20\x03\x00\x87\x00", 1000))
		server.untilClosed()
	})
	_, err := d.open("alice", nil)
	equal(t, "reason code", failsWith[*ConnectError](t, err).ReasonCode, 0x87)
	closed := make(chan struct{})
	go func() {
		defer close(closed)
		d.close()
	}()
	select {
	case <-closed:
	case <-time.After(10 * time.Second):
		t.Fatal("the connection cannot be closed")
	}
	equal(t, "closings", d.closings.count(), 0)
}

func Test_what_is_not_MQTT_ends_the_connection(t *testing.T) {
	const message = "\x30\x05\x00\x01a\x00x"
	for name, sent := range map[string]string{
		"a text": "", "a packet of no kind": "\x00\x00", "a length without an end": "\x30\xff\xff\xff\xff\x01",
		"a packet cut short": "\x30\x02\x00\x09", "an acknowledgement without an id": "\x40\x00",
		"an unknown property": "\x30\x06\x00\x01a\x02\x7f\x00",
	} {
		t.Run(name, func(t *testing.T) {
			t.Parallel()
			for _, isOpen := range []bool{true, false} {
				d := scriptedDirect(t, func(server *mqttServer) {
					if isOpen {
						server.accept(packets.Properties{})
					}
					if sent == "" {
						server.socket.Write(t.Context(), websocket.MessageText, []byte(message))
					}
					server.write(sent + message)
					server.untilClosed()
				})
				if isOpen {
					d.mustOpen()
					until(t, "the end", func() bool { return d.closings.count() == 1 })
				} else {
					_, err := d.open("alice", nil)
					failsWith[*ConnectError](t, err)
				}
				d.wait()
				if isOpen {
					equal(t, "closings", d.closings.all(), []int{0})
				} else {
					equal(t, "closings", d.closings.count(), 0)
				}
				equal(t, "messages", d.messages.count(), 0)
			}
		})
	}
}

func Test_C42_a_packet_larger_than_the_client_accepts_ends_the_connection_before_it_is_read(t *testing.T) {
	t.Parallel()
	const limit = 5000
	// 3 bytes before the topic, 3 for it, and 1 for the properties.
	largest := "\x30" + "\x85\x27" + "\x00\x01a\x00" + `{"cmd":"` + strings.Repeat("x", limit-3-4-10) + `"}`
	equal(t, "the size of the largest packet", len(largest), limit)
	for name, tooLarge := range map[string]string{
		"by one byte": "\x30\x86\x27", "as large as there can be": "\x30\xff\xff\xff\x7f", "a CONNACK": "\x20\x86\x27",
	} {
		t.Run(name, func(t *testing.T) {
			t.Parallel()
			d := scriptedDirect(t, func(server *mqttServer) {
				server.accept(packets.Properties{})
				server.write(largest)
				// Its first bytes alone: the client does not wait for the rest.
				server.write(tooLarge)
				server.untilClosed()
			})
			d.connection.(*mqttConnection).request.maxPacket = limit
			d.mustOpen()
			until(t, "the end", func() bool { return d.closings.count() == 1 })
			equal(t, "closings", d.closings.all(), []int{0})
			equal(t, "messages", d.messages.count(), 1)
		})
	}
}

func Test_an_app_can_have_the_client_accept_more(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		// Its length takes all 4 bytes there are for one.
		body := `{"cmd":"` + strings.Repeat("x", 3<<20) + `"}`
		server.send(&packets.Publish{Topic: "t", Payload: []byte(body), Properties: &packets.Properties{}})
		server.untilClosed()
	})
	d.connection.(*mqttConnection).request.maxPacket = mostIncomingMessageBytes
	d.mustOpen()
	until(t, "the message", func() bool { return d.messages.count() == 1 })
	d.close()
}

func Test_C42_the_server_is_told_the_largest_packet_the_client_accepts(t *testing.T) {
	t.Parallel()
	var told log[uint32]
	url := scriptedServer(t, func(server *mqttServer) {
		if maximum := expect[packets.Connect](server).Properties.MaximumPacketSize; maximum != nil {
			told.add(*maximum)
		}
		server.send(&packets.Connack{ReasonCode: 0x87, Properties: &packets.Properties{}})
	})
	for _, limit := range []int{0, 4096, 268_435_460} {
		_, err := Connect(t.Context(), url, &Options{MaxIncomingMessageBytes: limit})
		failsWith[*ConnectError](t, err)
	}
	equal(t, "told", told.all(), []uint32{1_048_576, 4096, 268_435_460})
}

func Test_packets_are_found_however_they_are_cut_into_messages(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		var data bytes.Buffer
		for i := range 3 {
			body := fmt.Sprintf(`{"cmd":"%d%s"}`, i, strings.Repeat("x", 200))
			(&packets.Publish{Topic: "t", Payload: []byte(body), Properties: &packets.Properties{}}).WriteTo(&data)
		}
		all := data.String()
		server.write(all)
		for i := range all {
			server.write(all[i : i+1])
		}
		server.write("")
		for ; all != ""; all = all[min(len(all), 150):] {
			server.write(all[:min(len(all), 150)])
		}
	})
	d.mustOpen()
	until(t, "every message", func() bool { return d.messages.count() == 9 })
	for i, message := range d.messages.all() {
		check(t, fmt.Sprint("message ", i), strings.HasPrefix(message["cmd"].(string), fmt.Sprint(i%3)))
	}
}

func Test_no_more_messages_are_on_their_way_than_the_server_allows(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{ReceiveMaximum: short(2)})
		first, second := expect[packets.Publish](server), expect[packets.Publish](server)
		equal(t, "the first two", string(first.Payload)+string(second.Payload), "ab")
		// The probe went out before the third.
		expect[packets.Pingreq](server)
		server.send(&packets.Puback{PacketID: first.PacketID, Properties: &packets.Properties{}})
		equal(t, "the third", string(expect[packets.Publish](server).Payload), "c")
		server.send(&packets.Pingresp{})
		expect[packets.Pingreq](server)
		server.send(&packets.Pingresp{})
	})
	d.mustOpen()
	equal(t, "taken", publishAll(d, 1, 4, "a", "b", "c", "d", "e"), []bool{true, true, true, true, false})
	equal(t, "probe", d.probe(), nil)
	equal(t, "probe", d.probe(), nil)
}

// An id has 16 bits, and 0 is none.
func Test_a_message_gets_an_id_that_is_free_also_after_the_last_one(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		for _, id := range []uint16{1, 65_535, 2, 3} {
			equal(t, "id", expect[packets.Publish](server).PacketID, id)
		}
	})
	d.mustOpen()
	publishAll(d, 1, 1000, "a")
	connection := d.connection.(*mqttConnection)
	connection.mutex.Lock()
	connection.lastPacketID = 65_534
	connection.mutex.Unlock()
	publishAll(d, 1, 1000, "b", "c", "d")
}

func Test_C35_a_message_whose_time_is_up_before_the_server_takes_another_one_is_not_sent(t *testing.T) {
	t.Parallel()
	timeIsUp, done := make(chan struct{}), make(chan struct{})
	d := scriptedDirect(t, func(server *mqttServer) {
		defer close(done)
		server.accept(packets.Properties{ReceiveMaximum: short(1)})
		first := expect[packets.Publish](server)
		<-timeIsUp
		server.send(&packets.Puback{PacketID: first.PacketID, Properties: &packets.Properties{}})
		equal(t, "the next", string(expect[packets.Publish](server).Payload), "d")
	})
	d.mustOpen()
	publishAll(d, 1, 1000, "a")
	d.publish("t", []byte("b"), 1, 1000, 20*time.Millisecond)
	d.publish("t", []byte("c"), 1, 1000, 20*time.Millisecond)
	d.publish("t", []byte("d"), 1, 1000, time.Minute)
	time.Sleep(50 * time.Millisecond)
	close(timeIsUp)
	<-done
}

func Test_C35_a_message_whose_time_is_up_before_the_network_takes_it_is_not_sent(t *testing.T) {
	t.Parallel()
	const large = 20_000_000 // more than the buffers on the way hold
	timeIsUp, done := make(chan struct{}), make(chan struct{})
	d := scriptedDirect(t, func(server *mqttServer) {
		defer close(done)
		server.accept(packets.Properties{ReceiveMaximum: short(6)})
		<-timeIsUp
		equal(t, "the large one", len(expect[packets.Publish](server).Payload), large)
		// Those that were late have left their places to these.
		for _, payload := range []string{"b", "d", "f", "g", "h"} {
			equal(t, "the next", string(expect[packets.Publish](server).Payload), payload)
		}
	})
	d.mustOpen()
	d.publish("t", make([]byte, large), 1, 1000, 0)
	time.Sleep(50 * time.Millisecond) // it is on its way
	for _, message := range []struct {
		payload  string
		patience time.Duration
	}{
		{"b", time.Minute}, {"c", 20 * time.Millisecond}, {"d", 0}, {"e", 20 * time.Millisecond},
		{"f", 0}, {"g", time.Minute}, {"h", 0},
	} {
		check(t, "it was taken", d.publish("t", []byte(message.payload), 1, 8, message.patience))
	}
	check(t, "there is no place left", !d.publish("t", nil, 1, 8, 0))
	time.Sleep(50 * time.Millisecond)
	close(timeIsUp)
	<-done
	// Six wait for their acknowledgement: the places of the late ones are free.
	check(t, "there are two places", d.publish("t", nil, 1, 7, 0))
}

func Test_a_message_at_QoS_2_is_over_when_the_server_has_completed_or_refused_it(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{ReceiveMaximum: short(1)})
		first := expect[packets.Publish](server)
		equal(t, "the first", string(first.Payload), "a")
		expect[packets.Pingreq](server)
		server.send(&packets.Pubrec{PacketID: first.PacketID, Properties: &packets.Properties{}})
		equal(t, "id", expect[packets.Pubrel](server).PacketID, first.PacketID)
		server.send(&packets.Pingresp{})
		// Received, and not yet completed.
		expect[packets.Pingreq](server)
		server.send(&packets.Pubcomp{PacketID: first.PacketID, Properties: &packets.Properties{}})
		second := expect[packets.Publish](server)
		equal(t, "the second", string(second.Payload), "b")
		server.send(&packets.Pubrec{PacketID: second.PacketID, ReasonCode: 0x87, Properties: &packets.Properties{}})
		equal(t, "the third", string(expect[packets.Publish](server).Payload), "c")
		server.send(&packets.Pingresp{})
	})
	d.mustOpen()
	publishAll(d, 2, 1000, "a", "b", "c")
	equal(t, "probe", d.probe(), nil)
	equal(t, "probe", d.probe(), nil)
}

func Test_messages_are_acknowledged_and_given_once(t *testing.T) {
	t.Parallel()
	acknowledged := make(chan struct{})
	d := scriptedDirect(t, func(server *mqttServer) {
		defer close(acknowledged)
		server.accept(packets.Properties{})
		for qos := range 3 {
			server.send(&packets.Publish{
				Topic: "t", QoS: byte(qos), PacketID: 7, Payload: fmt.Appendf(nil, `{"qos":%d}`, qos), Properties: &packets.Properties{},
			})
		}
		equal(t, "id", expect[packets.Puback](server).PacketID, uint16(7))
		equal(t, "id", expect[packets.Pubrec](server).PacketID, uint16(7))
		server.send(&packets.Pubrel{PacketID: 7, Properties: &packets.Properties{}})
		equal(t, "id", expect[packets.Pubcomp](server).PacketID, uint16(7))
	})
	d.mustOpen()
	<-acknowledged
	equal(t, "messages", d.messages.all(), []map[string]any{{"qos": 0.0}, {"qos": 1.0}, {"qos": 2.0}})
}

func Test_a_server_that_sends_and_does_not_read_the_answers_loses_the_connection(t *testing.T) {
	t.Parallel()
	const pubrel = "\x62\x02\x00\x07"
	readAll, isStuck, more, over := make(chan struct{}), make(chan struct{}), make(chan struct{}), make(chan struct{})
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		// The answers that a server has read count no more.
		server.write(strings.Repeat(pubrel, 20_000))
		for range 20_000 {
			expect[packets.Pubcomp](server)
		}
		close(readAll)
		<-isStuck
		server.write(strings.Repeat(pubrel, 90_000) + "\x30\x06\x00\x01a\x00{}")
		<-more
		server.write(strings.Repeat(pubrel, 20_000))
		<-over
	})
	d.mustOpen()
	<-readAll
	d.publish("t", make([]byte, 20_000_000), 0, 1000, 0) // more than the buffers on the way hold
	time.Sleep(50 * time.Millisecond)                    // it is on its way
	close(isStuck)
	until(t, "the message behind the first ones", func() bool { return d.messages.count() == 1 })
	equal(t, "closings", d.closings.count(), 0)
	close(more)
	until(t, "the end", func() bool { return d.closings.count() == 1 })
	close(over)
	equal(t, "closings", d.closings.all(), []int{0})
}

func Test_an_answer_that_nobody_asked_for_changes_nothing(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		server.send(&packets.Pingresp{})
		server.send(&packets.Puback{PacketID: 9, Properties: &packets.Properties{}})
		server.send(&packets.Suback{PacketID: 9, Reasons: []byte{0}, Properties: &packets.Properties{}})
		server.send(&packets.Connack{Properties: &packets.Properties{}})
		expect[packets.Pingreq](server)
		server.send(&packets.Pingresp{})
		server.untilClosed()
	})
	d.mustOpen()
	equal(t, "probe", d.probe(), nil)
	equal(t, "closings", d.closings.count(), 0)
	d.close()
}

func Test_the_keep_alive_is_the_servers_and_finds_a_server_that_does_not_answer(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{ServerKeepAlive: short(1)})
		for range 2 {
			expect[packets.Pingreq](server)
			server.send(&packets.Pingresp{})
		}
		expect[packets.Pingreq](server)
		server.untilClosed()
	})
	d.mustOpen()
	started := time.Now()
	until(t, "the end", func() bool { return d.closings.count() > 0 })
	equal(t, "closings", d.closings.all(), []int{0})
	took := time.Since(started)
	check(t, fmt.Sprintf("four pings of 0.75 s, not %v", took), took > 2900*time.Millisecond && took < 4*time.Second)
}

func Test_a_server_that_wants_no_keep_alive_gets_none(t *testing.T) {
	t.Parallel()
	d := scriptedDirect(t, func(server *mqttServer) { server.accept(packets.Properties{ServerKeepAlive: short(0)}) })
	d.mustOpen()
	check(t, "there is no timer", d.connection.(*mqttConnection).keepAliveTimer == nil)
}

func Test_closing_waits_until_the_network_has_taken_what_was_sent(t *testing.T) {
	t.Parallel()
	const size = 8_000_000
	d := scriptedDirect(t, func(server *mqttServer) {
		server.accept(packets.Properties{})
		time.Sleep(100 * time.Millisecond)
		equal(t, "size", len(expect[packets.Publish](server).Payload), size) // more than the buffers on the way hold
		expect[packets.Disconnect](server)
	})
	d.mustOpen()
	d.publish("t", make([]byte, size), 1, 1000, 0)
	d.close()
	d.wait()
}
