package grainwire

import (
	"context"
	"errors"
	"runtime"
	"strings"
	"testing"
	"testing/synctest"
	"time"
	"weak"
)

// Making a connection and keeping one, against a gateway the test scripts.

func Test_a_first_connection_that_is_refused_fails_with_the_reason_of_the_server(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().refuse(0x87)
		equal(g, "reason code", failsWith[*ConnectError](g, connecting.failed(g)).ReasonCode, 0x87)
		g.wait(time.Minute)
		equal(g, "connections", len(g.connections), 1)
	})
}

func Test_a_first_connection_that_takes_too_long_fails_and_is_not_tried_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{ConnectTimeout: 2 * time.Second})
		g.wait(1900 * time.Millisecond)
		check(g, "it waits", !connecting.isOver())
		g.wait(100 * time.Millisecond)
		failsWith[*ConnectError](g, connecting.failed(g))
		check(g, "the client closed the connection", g.connection().isClosed)
		g.wait(time.Minute)
		equal(g, "connections", len(g.connections), 1)
	})
}

func Test_a_first_connection_waits_for_its_token_no_longer_than_for_the_rest(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		var isEnded bool
		connecting := g.connecting(g.Context(), Options{
			ConnectTimeout: 2 * time.Second,
			Token: func(ctx context.Context) (string, error) {
				<-ctx.Done()
				isEnded = true
				time.Sleep(time.Second)
				return "late", nil
			},
		})
		g.wait(2 * time.Second)
		failsWith[*ConnectError](g, connecting.failed(g))
		check(g, "the token's context ended", isEnded)
		g.wait(2 * time.Second)
		equal(g, "connections", len(g.connections), 0)
	})
}

func Test_a_first_connection_fails_with_the_error_of_the_token_provider(t *testing.T) {
	signedOut := errors.New("signed out")
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{
			Token: func(context.Context) (string, error) { return "", signedOut },
		})
		err := connecting.failed(g)
		failsAs(g, err, signedOut)
		failsWith[*ConnectError](g, err)
		equal(g, "connections", len(g.connections), 0)
	})
}

func Test_a_first_connection_that_ends_the_moment_it_is_made_fails(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().end(0x8B)
		equal(g, "reason code", failsWith[*ConnectError](g, connecting.failed(g)).ReasonCode, 0x8B)
		check(g, "the client closed the connection", g.connection().isClosed)
	})
}

func Test_a_first_connection_is_given_up_when_its_context_ends(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		ctx, cancel := context.WithCancel(g.Context())
		connecting := g.connecting(ctx, Options{})
		cancel()
		synctest.Wait()
		failsAs(g, connecting.failed(g), context.Canceled)
		check(g, "the client closed the connection", g.connection().isClosed)
		g.wait(time.Minute)
		equal(g, "connections", len(g.connections), 1)
	})
}

func Test_the_context_of_connect_does_not_end_the_client(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		ctx, cancel := context.WithCancel(g.Context())
		connecting := g.connecting(ctx, Options{})
		g.connection().accept(acceptance{})
		client := connecting.succeeded(g)
		cancel()
		g.wait(time.Minute)
		equal(g, "state", client.State(), Connected)
		check(g, "the connection is open", !g.connection().isClosed)
	})
}

// The protocol version

func Test_C25_the_client_goes_on_with_a_server_that_names_its_version_or_none(t *testing.T) {
	for _, versions := range [][]string{nil, {"1"}, {"1", "1"}} {
		t.Run(strings.Join(versions, " and "), func(t *testing.T) {
			scripted(t, func(g *scriptedGateway) {
				client := g.connected(Options{}, acceptance{versions: versions})
				equal(g, "state", client.State(), Connected)
				equal(g, "player", client.PlayerID(), "alice")
				equal(g, "id", client.ID(), "c1")
				equal(g, "subscribed", g.connection().subscribed, []string{"clients/c1/inbox at QoS 0"})
			})
		})
	}
}

func Test_C26_a_first_connection_to_a_server_of_another_version_fails_and_names_both_versions(t *testing.T) {
	for _, versions := range [][]string{{"2"}, {"1", "2"}, {"2", "1"}} {
		t.Run(strings.Join(versions, " and "), func(t *testing.T) {
			scripted(t, func(g *scriptedGateway) {
				connecting := g.connecting(g.Context(), Options{})
				g.connection().accept(acceptance{versions: versions})
				err := failsWith[*ConnectError](g, connecting.failed(g))
				equal(g, "reason code", err.ReasonCode, 0)
				equal(g, "error", err.Error(),
					"grainwire: the server speaks version 2 of the GrainWire protocol, and this client speaks version 1")
				equal(g, "subscribed", g.connection().subscribed, []string(nil))
				check(g, "the client closed the connection", g.connection().isClosed)
				g.wait(time.Minute)
				equal(g, "connections", len(g.connections), 1)
			})
		})
	}
}

func Test_C27_the_client_keeps_trying_after_a_reconnect_until_a_server_speaks_its_version(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		g.connection().end(0)

		// Servers are being updated: the next few connections reach one that speaks version 2 only.
		for _, wait := range []time.Duration{500 * time.Millisecond, time.Second, 2 * time.Second} {
			endedAt := g.now()
			g.wait(wait)
			equal(g, "the wait", g.connection().at-endedAt, wait)
			g.connection().accept(acceptance{versions: []string{"2"}})
			check(g, "the client closed the connection", g.connection().isClosed)
			equal(g, "subscribed", g.connection().subscribed, []string(nil))
			equal(g, "state", client.State(), Reconnecting)
		}

		equal(g, "joins", len(g.sent("sys/join")), 1)
		g.wait(4 * time.Second)
		g.connection().accept(acceptance{versions: []string{"1"}})
		equal(g, "state", client.State(), Connected)
		g.untilSent("sys/join", 2)
	})
}

// The reconnect back-off

var fastBackOff = Options{ReconnectDelay: 100 * time.Millisecond, MaxReconnectDelay: 2 * time.Second}

// waitAfterEnd ends the connection, and returns how long the client waits before it tries again.
func waitAfterEnd(g *scriptedGateway, reasonCode int) int {
	g.Helper()
	attempts := len(g.connections)
	endedAt := g.now()
	g.connection().end(reasonCode)
	for len(g.connections) == attempts {
		if g.now()-endedAt > time.Minute {
			g.Fatal("the client does not try to reconnect within a minute")
		}
		g.wait(25 * time.Millisecond)
	}
	return int((g.connection().at - endedAt).Milliseconds())
}

func Test_C28_the_back_off_is_kept_when_every_connection_ends_soon_after_it_was_made(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.connected(fastBackOff, acceptance{})
		var waits []int
		for range 6 {
			waits = append(waits, waitAfterEnd(g, 0))
			g.connection().accept(acceptance{})
		}
		equal(g, "waits", waits, []int{100, 200, 400, 800, 1600, 2000})
	})
}

func Test_C28_the_back_off_starts_again_once_a_connection_has_lasted_as_long_as_the_longest_wait(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.connected(fastBackOff, acceptance{})
		equal(g, "first", waitAfterEnd(g, 0), 100)
		g.connection().accept(acceptance{})
		equal(g, "second", waitAfterEnd(g, 0), 200)
		g.connection().accept(acceptance{})
		g.wait(2 * time.Second)
		equal(g, "after a connection that lasted", waitAfterEnd(g, 0), 100)
	})
}

func Test_the_back_off_starts_again_with_a_new_token_when_the_token_expired(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		tokens := 0
		options := fastBackOff
		options.Token = func(context.Context) (string, error) {
			tokens++
			return "t" + string(rune('0'+tokens)), nil
		}
		g.connected(options, acceptance{})
		equal(g, "first", waitAfterEnd(g, 0), 100)
		g.connection().accept(acceptance{})
		equal(g, "second", waitAfterEnd(g, 0), 200)
		g.connection().accept(acceptance{})
		equal(g, "after an expired token", waitAfterEnd(g, 0xA0), 100)
		equal(g, "user name and token", g.connection().username+" "+*g.connection().password, "token t4")

		// Closed for another reason, it goes on where it was.
		g.connection().accept(acceptance{})
		equal(g, "after another reason", waitAfterEnd(g, 0x8B), 200)
	})
}

func Test_the_back_off_goes_on_while_the_server_cannot_be_reached_or_there_is_no_token(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		tokens := 0
		options := fastBackOff
		options.Token = func(context.Context) (string, error) {
			tokens++
			if tokens == 4 {
				return "", errors.New("no token")
			}
			return "t", nil
		}
		g.connected(options, acceptance{})
		g.wait(5 * time.Second)

		// The first wait is short, because the connection had lasted. No attempt after it connects.
		equal(g, "first", waitAfterEnd(g, 0), 100)
		// The attempt after 400 ms has no token, so it opens no connection: 400 and 800 make one wait of 1,200.
		for _, wait := range []time.Duration{200, 1200, 1600, 2000} {
			failedAt := g.now()
			g.connection().refuse(0)
			g.wait(wait * time.Millisecond)
			equal(g, "wait", g.connection().at-failedAt, wait*time.Millisecond)
		}
	})
}

func Test_an_attempt_that_takes_too_long_is_given_up(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		g.connection().end(0)
		g.wait(500 * time.Millisecond)
		hanging := g.connection()
		g.wait(10 * time.Second)
		check(g, "the client closed it", hanging.isClosed)
		g.wait(time.Second)
		g.connection().accept(acceptance{})
		equal(g, "connections", len(g.connections), 3)
		equal(g, "state", client.State(), Connected)
	})
}

func Test_what_arrives_on_a_connection_the_client_has_left_is_not_read(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		seen := watch(room)
		left := g.connection()
		g.reconnected(acceptance{})
		left.request.onMessage([]byte(changed("e1", 1, 1)))
		left.end(0)
		equal(g, "seen", *seen, []string{"S0"})
		equal(g, "state", client.State(), Connected)
	})
}

func Test_state_handlers_are_told_of_every_change(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		var states []ClientState
		client.OnStateChange(func(state ClientState) { states = append(states, state) })
		g.reconnected(acceptance{})
		client.Close()
		synctest.Wait()
		equal(g, "states", states, []ClientState{Reconnecting, Connected, Disconnected})
	})
}

// The MQTT quality of service

func Test_requests_and_the_inbox_have_the_qos_the_app_asks_for(t *testing.T) {
	for _, test := range []struct {
		options       Options
		requests, box int
	}{{Options{}, 1, 0}, {Options{CommandQoS: 2, InboxQoS: 2}, 2, 2}} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(test.options)
			equal(g, "subscribed", g.connection().subscribed, []string{"clients/c1/inbox at QoS " + string(rune('0'+test.box))})
			g.requesting(room, "add", nil)
			equal(g, "send", room.Send("add", nil), nil)
			equal(g, "published", len(g.published), 3)
			for _, p := range g.published {
				equal(g, p.topic, p.qos, test.requests)
			}
		})
	}
}

func Test_a_request_fails_at_once_when_the_server_takes_no_message_at_its_qos(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{CommandQoS: 2}, acceptance{maximumQoS: 1})
		err := g.joining(client, "r1", nil).failed(g)
		failsAs(g, err, ErrNotSent)
		check(g, "the error names the QoS", strings.Contains(err.Error(), "QoS 2"))
		equal(g, "published", len(g.published), 0)
	})
}

func Test_a_request_that_an_earlier_connection_may_have_delivered_keeps_waiting(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{CommandQoS: 2, RequestTimeout: 5 * time.Second})
		adding := g.requesting(room, "add", nil)
		g.reconnected(acceptance{maximumQoS: 1})
		g.wait(3 * time.Second)
		check(g, "it waits", !adding.isOver())
		g.wait(3 * time.Second)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		failsAs(g, room.Send("add", nil), ErrNotSent)
		// Nor does a new one wait for its room: no connection to this server would take it.
		failsAs(g, g.requesting(room, "add", nil).failed(g), ErrNotSent)

		// The room is not joined again and again on this connection; the next one takes the join.
		g.wait(30 * time.Second)
		equal(g, "joins", len(g.sent("sys/join")), 1)
		g.reconnected(acceptance{})
		g.untilSent("sys/join", 2)
	})
}

func Test_options_are_checked_before_anything_is_sent(t *testing.T) {
	const address = "ws://127.0.0.1:1/mqtt"
	for _, test := range []struct {
		name, address string
		options       Options
	}{
		{"CommandQoS", address, Options{CommandQoS: 3}},
		{"CommandQoS", address, Options{CommandQoS: -1}},
		{"InboxQoS", address, Options{InboxQoS: 3}},
		{"InboxQoS", address, Options{InboxQoS: -1}},
		{"GapWait", address, Options{GapWait: time.Microsecond}},
		{"RequestTimeout", address, Options{RequestTimeout: -1}},
		{"RequestTimeout", address, Options{RequestTimeout: 5*time.Minute + 1}},
		{"MaxPendingHandlerCalls", address, Options{MaxPendingHandlerCalls: -1}},
		{"MaxIncomingMessageBytes", address, Options{MaxIncomingMessageBytes: 4095}},
		{"MaxIncomingMessageBytes", address, Options{MaxIncomingMessageBytes: 268_435_461}},
		{"address", "https://example.com", Options{}},
		{"address", "ws://", Options{}},
		{"address", "ws://example.com:port", Options{}},
	} {
		_, err := Connect(t.Context(), test.address, &test.options)
		check(t, test.name, err != nil && strings.Contains(err.Error(), test.name+" must be"))
	}
}

func Test_every_error_says_what_happened(t *testing.T) {
	for want, err := range map[string]error{
		"rejected: illegal move (E1)":                             &RejectedError{"E1", "illegal move"},
		"room-not-found":                                          &RoomError{"room-not-found", ""},
		"the room is closed (kicked)":                             &RoomClosedError{ReasonKicked},
		"the outcome of the request is unknown: no reply arrived": &OutcomeUnknownError{},
		"the outcome of the request is unknown: context canceled": &OutcomeUnknownError{cause: context.Canceled},
	} {
		equal(t, "error", err.Error(), "grainwire: "+want)
	}
}

// The end of a client

func Test_a_closed_client_ends_what_waits_and_tells_the_app(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		history := func() (HistoryPage, error) { return room.History(g.Context(), nil) }
		adding, page, nextPage := g.requesting(room, "add", nil), start(history), start(history)
		joining, syncing := g.joining(client, "r2", nil), g.syncing(room)
		client.Close()
		synctest.Wait()
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
		failsWith[*OutcomeUnknownError](g, page.failed(g))
		// The second page waits for the first one, and was not sent.
		failsAs(g, nextPage.failed(g), ErrNotConnected)
		failsAs(g, joining.failed(g), ErrNotConnected)
		syncing.succeeded(g)
		equal(g, "state", client.State(), Disconnected)
		check(g, "the client closed the connection", g.connection().isClosed)

		failsAs(g, g.requesting(room, "add", nil).failed(g), ErrNotConnected)
		failsAs(g, g.syncing(room).failed(g), ErrNotConnected)
		failsAs(g, g.joining(client, "r3", nil).failed(g), ErrNotConnected)
		equal(g, "leave", room.Leave(g.Context()), nil)
		client.Close()
	})
}

func Test_C41_a_request_that_was_sent_has_an_unknown_outcome_when_the_client_is_closed(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		sent := g.requesting(room, "add", nil)
		g.reconnected(acceptance{})
		heldBack := g.requesting(room, "add", nil)
		client.Close()
		synctest.Wait()
		// The server may have done the first one, and only its reply is missing.
		unknown := failsWith[*OutcomeUnknownError](g, sent.failed(g))
		equal(g, "command id", unknown.CommandID, g.sent("cmd/add")[0].cmd())
		failsAs(g, heldBack.failed(g), ErrNotConnected)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
	})
}

func Test_a_join_fails_when_the_app_closes_the_client_while_it_adds_its_handlers(t *testing.T) {
	for _, name := range []string{"a new room", "a room that is being joined", "a room that is joined"} {
		t.Run(name, func(t *testing.T) {
			scripted(t, func(g *scriptedGateway) {
				client := g.connected(Options{}, acceptance{})
				var first *task[*Room]
				switch name {
				case "a room that is being joined":
					first = g.joining(client, "r1", nil)
				case "a room that is joined":
					g.join(client)
				}
				before := len(g.published)
				joining := g.joining(client, "r1", &JoinOptions{Handlers: func(*Room) { client.Close() }})
				failsAs(g, joining.failed(g), ErrNotConnected)
				if first != nil {
					failsAs(g, first.failed(g), ErrNotConnected)
				}
				equal(g, "messages", len(g.published), before)
				equal(g, "requests", len(client.core.pending), 0)
			})
		})
	}
}

func Test_a_closed_client_does_not_stay_in_memory(t *testing.T) {
	type app struct {
		client *Client
		calls  int
	}
	var ofApp weak.Pointer[app]
	var ofCore weak.Pointer[core]
	scripted(t, func(g *scriptedGateway) {
		// Handlers often hold the client, and the client holds them. This core is not one that the gateway cleans up.
		complete, err := (&Options{}).withDefaults("ws://gateway.test/mqtt")
		if err != nil {
			g.Fatal(err)
		}
		transport := func(request transportRequest) connection {
			c := &scriptedConnection{gateway: g, request: request, opened: make(chan opening, 1), closed: make(chan struct{})}
			g.connections = append(g.connections, c)
			return c
		}
		client := newClient(newCore("ws://gateway.test/mqtt", complete, transport))
		connecting := start(func() (*Client, error) { return client, client.start(g.Context()) })
		g.connection().accept(acceptance{})
		connecting.succeeded(g)
		room := g.join(client)
		a := &app{client: client}
		client.OnStateChange(func(ClientState) { a.calls++ })
		room.On("changed", func(Event) { a.calls++ })
		room.OnSnapshot(func(Snapshot) { a.calls++ })
		g.requesting(room, "add", nil)
		ofApp, ofCore = weak.Make(a), weak.Make(client.core)
		client.Close()
		synctest.Wait()
		// The app's side goes at once, while the room is still held.
		a = nil
		runtime.GC()
		runtime.GC()
		check(g, "the handlers are gone", ofApp.Value() == nil)
		runtime.KeepAlive(room)
		g.connections = nil
	})
	runtime.GC()
	runtime.GC()
	check(t, "the client is gone", ofCore.Value() == nil)
}
