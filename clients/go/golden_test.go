package grainwire

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// The same example messages the server's tests are checked against (docs/protocol-golden).

func golden(t *testing.T, name string) (string, message) {
	t.Helper()
	data, err := os.ReadFile(filepath.Join(goldenFiles, name+".json"))
	if err != nil {
		t.Fatal(err)
	}
	room, message, ok := readMessage(data)
	if !ok {
		t.Fatalf("%s cannot be read", name)
	}
	return room, message
}

func goldenMessage(t *testing.T, name string) message {
	t.Helper()
	_, message := golden(t, name)
	return message
}

func defaultEngine() *orderingEngine {
	return newOrderingEngine(orderingOptions{
		gapWait: 250 * time.Millisecond, syncInterval: 15 * time.Second, syncRetry: syncRetry, maxBuffered: 2000,
		maxBufferedBytes: 1 << 24,
	}, 0)
}

func Test_C34_every_message_a_server_sends_is_read(t *testing.T) {
	files, err := filepath.Glob(filepath.Join(goldenFiles, "*.json"))
	if err != nil {
		t.Fatal(err)
	}
	read := 0
	for _, file := range files {
		if name := strings.TrimSuffix(filepath.Base(file), ".json"); !strings.HasPrefix(name, "client-") {
			golden(t, name)
			read++
		}
	}
	check(t, "there are 13 messages or more", read >= 13)
}

func Test_C34_the_messages_of_a_stream_flow_through_the_ordering_engine(t *testing.T) {
	engine := defaultEngine()
	first := goldenMessage(t, "snapshot").snapshot
	equal(t, "the snapshot", shown(engine.receiveSnapshot(first, 0)), []string{"snapshot c1a0/7f30/41"})
	equal(t, "you", first.you, Member{"alice", "white", StatusOnline})
	equal(t, "members", len(first.members), 2)
	for _, name := range []string{"event", "event-no-data", "presence"} {
		equal(t, name, len(engine.receiveEvent(goldenMessage(t, name).event, 1)), 1)
	}
	equal(t, "current", engine.current(), streamPosition{stream: stream{"c1a0", "7f30"}, seq: 44})
	check(t, "an event without data has none", goldenMessage(t, "event-no-data").event.data == nil)
	bob, ok := readMember(goldenMessage(t, "presence").event.data)
	check(t, "the presence event names a member", ok)
	equal(t, "bob", bob, Member{"bob", "black", StatusReconnecting})
}

func Test_C34_the_replies_carry_the_fields_the_client_relies_on(t *testing.T) {
	ok := goldenMessage(t, "reply-ok").reply
	equal(t, "cmd", ok.cmd, "0b6e")
	equal(t, "data", string(ok.data), `{"accepted":true}`)
	equal(t, "err", ok.err(), nil)
	equal(t, "rejected", goldenMessage(t, "reply-rejected").reply.err(), error(&RejectedError{"rejected", "illegal move"}))
	equal(t, "error", failsWith[*RoomError](t, goldenMessage(t, "reply-error").reply.err()).Code, "room-not-found")

	resynced := goldenMessage(t, "reply-resynced").reply
	equal(t, "status", resynced.status+" "+resynced.code, "ok resynced")
	equal(t, "stream", resynced.stream, stream{"c1a0", "7f30"})
	equal(t, "at", *resynced.at, int64(41))
	equal(t, "closed", goldenMessage(t, "closed").closed, &ClosedInfo{ReasonKicked, "bye"})
}

func Test_C34_a_kept_events_position_a_snapshots_catch_up_and_a_page_of_history_are_read(t *testing.T) {
	engine := defaultEngine()
	snapshot := goldenMessage(t, "snapshot-missed").snapshot
	equal(t, "the snapshot", shown(engine.receiveSnapshot(snapshot, 0)),
		[]string{"replayed 1005", "replayed 1009", "snapshot c1a0/9b21/0 gap"})
	equal(t, "missed", snapshot.missed, []keptEvent{{"said", 1005, json.RawMessage(`{"text":"a"}`)}, {"cleared", 1009, nil}})
	equal(t, "h and after", [2]int64{snapshot.h, *snapshot.after}, [2]int64{1010, 1004})
	equal(t, "the place", *engine.current().h, int64(1010))

	kept := goldenMessage(t, "event-kept").event
	file, err := os.Stat(filepath.Join(goldenFiles, "event-kept.json"))
	if err != nil {
		t.Fatal(err)
	}
	equal(t, "a kept event", kept,
		&eventMessage{stream{"c1a0", "7f30"}, "said", 42, 1007, json.RawMessage(`{"text":"hi"}`), int(file.Size())})
	page := goldenMessage(t, "reply-history").reply
	equal(t, "next", page.next, int64(998))
	equal(t, "positions", [2]int64{page.events[0].H, page.events[1].H}, [2]int64{998, 1001})
}

func Test_C34_the_user_channel_is_named_the_same_whoever_the_user_is(t *testing.T) {
	room, message := golden(t, "event-user")
	equal(t, "room", room, userChannelKey)
	equal(t, "name", message.event.name, "invite")
}

func Test_C34_the_client_writes_its_requests_as_the_examples_show(t *testing.T) {
	expect := func(g *scriptedGateway, p published, name string) {
		g.Helper()
		data, err := os.ReadFile(filepath.Join(goldenFiles, name+".json"))
		if err != nil {
			g.Fatal(err)
		}
		g.expectBody(p, string(data))
	}
	const ids = `"ri":"c1a0","se":"7f30"`
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", &JoinOptions{
			Create: true, Settings: map[string]int{"minutes": 10}, Data: map[string]string{"role": "player"},
		})
		expect(g, g.sent("sys/join")[0], "client-join")
		g.deliver(snapshotOf("e1", 42, 0, ids))
		g.reply(g.sent("sys/join")[0], joinedReply)
		room := joining.succeeded(g)

		g.requesting(room, "move", map[string]string{"from": "e2", "to": "e4"})
		expect(g, g.sent("cmd/move")[0], "client-command")
		g.syncing(room)
		expect(g, g.sent("sys/sync")[0], "client-sync")
		start(func() (HistoryPage, error) {
			return room.History(g.Context(), &HistoryOptions{Limit: 50, Before: 1005})
		})
		expect(g, g.sent("sys/history")[0], "client-history")

		g.deliver(changed("e1", 43, 0, ids, `"h":1004`))
		g.reconnected(acceptance{})
		expect(g, g.untilSent("sys/join", 2), "client-rejoin")
	})
}
