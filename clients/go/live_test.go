package grainwire

import (
	"context"
	"fmt"
	"math"
	"slices"
	"strings"
	"sync"
	"testing"
	"time"
)

// The real client against a real GrainWire server (tests/GrainWire.TestHost), which also loses messages and cuts connections
// on purpose.

var one = amount(1)

func amount(value int) any {
	return map[string]int{"amount": value}
}

func say(text string) any {
	return map[string]string{"text": text}
}

// guarded is something that handlers write and the test reads.
type guarded[T any] struct {
	mutex sync.Mutex
	value T
}

func (g *guarded[T]) change(change func(value *T)) {
	g.mutex.Lock()
	defer g.mutex.Unlock()
	change(&g.value)
}

func (g *guarded[T]) get() T {
	g.mutex.Lock()
	defer g.mutex.Unlock()
	return g.value
}

// log is a list of what handlers were told.
type log[T any] struct {
	guarded[[]T]
}

func (l *log[T]) add(entry T) {
	l.change(func(entries *[]T) { *entries = append(*entries, entry) })
}

func (l *log[T]) all() []T {
	return slices.Clone(l.get())
}

func (l *log[T]) count() int {
	return len(l.get())
}

func (l *log[T]) last() (entry T) {
	if entries := l.get(); len(entries) > 0 {
		entry = entries[len(entries)-1]
	}
	return entry
}

// sights is what a room of the test server shows the app.
type sights struct {
	values, snapshots log[int]
	seqs, positions   log[int64]
	said              log[string]
	presence          log[Member]
}

func seeing(room *Room) *sights {
	seen := &sights{}
	room.OnSnapshot(func(s Snapshot) {
		seen.values.add(valueOf(s.View))
		seen.snapshots.add(valueOf(s.View))
	})
	room.On("changed", func(e Event) {
		seen.seqs.add(e.Seq)
		seen.values.add(valueOf(e.Data))
	})
	room.On("said", func(e Event) {
		seen.positions.add(e.HistoryPosition)
		seen.said.add(textOf(e))
	})
	room.OnPresence(seen.presence.add)
	return seen
}

func textOf(e Event) string {
	var data struct{ Text string }
	if err := e.Decode(&data); err != nil {
		panic(err)
	}
	if e.Replayed {
		data.Text += " (replayed)"
	}
	return data.Text
}

func (s *sights) presenceOf(player string, status PresenceStatus) int {
	count := 0
	for _, member := range s.presence.all() {
		if member.Player == player && member.Status == status {
			count++
		}
	}
	return count
}

func isSorted(values *log[int]) bool {
	return slices.IsSorted(values.all())
}

// liveApp is a test with clients that are closed at its end.
type liveApp struct {
	*testing.T
	server *testServer
}

func live(t *testing.T) *liveApp {
	server := liveServer(t)
	t.Parallel()
	return &liveApp{t, server}
}

func (a *liveApp) tryOpen(player string, options Options) (*Client, error) {
	options.Username = player
	if options.ReconnectDelay == 0 {
		options.ReconnectDelay, options.MaxReconnectDelay = 100*time.Millisecond, 500*time.Millisecond
	}
	return Connect(a.Context(), a.server.url(), &options)
}

func (a *liveApp) open(player string, options Options) *Client {
	a.Helper()
	client, err := a.tryOpen(player, options)
	if err != nil {
		a.Fatal(err)
	}
	a.Cleanup(client.Close)
	return client
}

// openAwayForLong returns a client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a
// member. That is half a second of grace after the room hears of the lost connection, which it does at once or, when that
// call is lost, when the gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
func (a *liveApp) openAwayForLong(player string) *Client {
	a.Helper()
	return a.open(player, Options{ReconnectDelay: 3 * time.Second, MaxReconnectDelay: 4 * time.Second})
}

func (a *liveApp) join(client *Client, roomType, id string, options JoinOptions) *Room {
	a.Helper()
	room, err := client.Join(a.Context(), roomType, id, &options)
	if err != nil {
		a.Fatal(err)
	}
	return room
}

func (a *liveApp) create(client *Client, roomType, id string) *Room {
	a.Helper()
	return a.join(client, roomType, id, JoinOptions{Create: true})
}

func (a *liveApp) request(room *Room, name string, data any) (result int) {
	a.Helper()
	if err := room.Request(a.Context(), name, data, &result); err != nil {
		a.Fatalf("%s: %v", name, err)
	}
	return result
}

// do is a request whose result does not matter.
func (a *liveApp) do(room *Room, name string, data any) {
	a.Helper()
	if err := room.Request(a.Context(), name, data, nil); err != nil {
		a.Fatalf("%s: %v", name, err)
	}
}

// Some of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with both at QoS 2,
// which the gateway honours in both directions.
func bothQoS(t *testing.T, test func(app *liveApp, options Options)) {
	for name, options := range map[string]Options{
		"the default QoS": {}, "QoS 2 both ways": {CommandQoS: 2, InboxQoS: 2},
	} {
		t.Run(name, func(t *testing.T) { test(live(t), options) })
	}
}

func Test_C01_joins_sends_commands_and_receives_events_in_order(t *testing.T) {
	bothQoS(t, func(app *liveApp, options Options) {
		id := newID()
		alice, bob := app.open("alice", options), app.open("bob", options)
		equal(app, "player", alice.PlayerID(), "alice")

		aliceRoom := app.join(alice, "counter", id, JoinOptions{Create: true, Settings: map[string]int{"start": 10}})
		var view struct {
			Value  int
			Viewer string
		}
		equal(app, "decode", aliceRoom.Snapshot().Decode(&view), nil)
		check(app, "the view is alice's", view.Value == 10 && view.Viewer == "alice")
		equal(app, "alice", aliceRoom.You(), Member{"alice", "owner", StatusOnline})
		bobRoom := app.join(bob, "counter", id, JoinOptions{Data: map[string]string{"role": "spectator"}})
		equal(app, "bob", bobRoom.You(), Member{"bob", "spectator", StatusOnline})
		equal(app, "members", len(bobRoom.Members()), 2)
		until(app.T, "alice sees bob join", func() bool { return len(aliceRoom.Members()) == 2 })

		seen := seeing(bobRoom)
		values, seqs := []int{10}, []int64(nil)
		for i := 1; i <= 20; i++ {
			equal(app, "result", app.request(aliceRoom, "add", one), 10+i)
			values, seqs = append(values, 10+i), append(seqs, int64(i))
		}
		until(app.T, "bob receives 20 events", func() bool { return seen.values.count() == 21 })
		equal(app, "sequence numbers", seen.seqs.all(), seqs)
		equal(app, "values", seen.values.all(), values)

		// Joining again returns the same room.
		check(app, "it is the same room", app.join(bob, "counter", id, JoinOptions{}) == bobRoom)
	})
}

func Test_C05_reconnects_by_itself_gets_the_state_back_and_goes_on_without_duplicates(t *testing.T) {
	bothQoS(t, func(app *liveApp, options Options) {
		id := newID()
		alice, bob := app.open("alice", options), app.open("bob", options)
		aliceRoom := app.create(alice, "counter", id)
		bobSees, aliceSees := seeing(app.join(bob, "counter", id, JoinOptions{})), seeing(aliceRoom)
		var states log[ClientState]
		bob.OnStateChange(states.add)

		app.do(aliceRoom, "add", one)
		app.server.disconnect(app.T, bob)
		until(app.T, "bob notices the drop", func() bool { return states.count() > 0 })
		app.do(aliceRoom, "add", one) // bob misses this one, or gets it right after he is back
		until(app.T, "bob reconnects", func() bool { return states.last() == Connected })
		until(app.T, "bob gets a new snapshot", func() bool { return bobSees.snapshots.count() >= 2 })
		until(app.T, "bob has the missed change", func() bool { return bobSees.values.last() == 2 })
		until(app.T, "alice sees bob back", func() bool { return aliceSees.presenceOf("bob", StatusOnline) > 0 })
		app.do(aliceRoom, "add", one)
		until(app.T, "bob receives the next event", func() bool { return bobSees.values.last() == 3 })

		// What the app saw never went backwards and never repeated an event.
		seqs := bobSees.seqs.all()
		check(app, "nothing went backwards", isSorted(&bobSees.values))
		equal(app, "events without duplicates", slices.Compact(slices.Sorted(slices.Values(seqs))), seqs)
		equal(app, "bob left", aliceSees.presenceOf("bob", StatusLeft), 0)
	})
}

func Test_C08_sends_a_request_again_whose_reply_was_lost_and_the_command_still_runs_once(t *testing.T) {
	bothQoS(t, func(app *liveApp, options Options) {
		options.RetryInterval = 300 * time.Millisecond
		alice := app.open("alice", options)
		room := app.create(alice, "pcounter", newID())
		app.server.drop(app.T, alice, "$reply", 1)
		equal(app, "result", app.request(room, "add", amount(5)), 5)
		equal(app, "value", app.request(room, "add", amount(0)), 5)
	})
}

func Test_C02_completes_a_join_only_once_the_room_has_its_first_snapshot_even_when_that_is_lost(t *testing.T) {
	app := live(t)
	alice := app.open("alice", Options{})
	app.server.drop(t, alice, "$snapshot", 1)

	// Two callers at once share the join and get the same, ready room.
	id := newID()
	join := func() (*Room, error) {
		return alice.Join(t.Context(), "counter", id, &JoinOptions{Create: true, Settings: map[string]int{"start": 4}})
	}
	other := make(chan *Room)
	go func() {
		room, _ := join()
		other <- room
	}()
	room, err := join()
	if err != nil {
		t.Fatal(err)
	}
	check(t, "it is the same room", room == <-other)
	equal(t, "view", valueOf(room.Snapshot().View), 4)
	equal(t, "you", room.You(), Member{"alice", "owner", StatusOnline})
	equal(t, "result", app.request(room, "add", one), 5)
}

func Test_C03_reports_refusals_and_failures_as_different_errors(t *testing.T) {
	app := live(t)
	alice := app.open("alice", Options{})
	_, err := alice.Join(t.Context(), "counter", newID(), nil)
	equal(t, "code", failsWith[*RoomError](t, err).Code, "room-not-found")
	_, err = alice.Join(t.Context(), "no-such-type", newID(), &JoinOptions{Create: true})
	failsWith[*RoomError](t, err)
	_, err = alice.Join(t.Context(), "counter", newID(), &JoinOptions{Create: true, Settings: map[string]bool{"deny": true}})
	equal(t, "code", failsWith[*RejectedError](t, err).Code, "create-denied")

	room := app.create(alice, "counter", newID())
	err = room.Request(t.Context(), "add-then-reject", amount(5), nil)
	equal(t, "rejected", failsWith[*RejectedError](t, err), &RejectedError{"custom-code", "nope"})
	err = room.Request(t.Context(), "add-then-throw", amount(5), nil)
	equal(t, "code", failsWith[*RoomError](t, err).Code, "handler-error")
	check(t, "a command that is not there fails", room.Request(t.Context(), "no-such-command", nil, nil) != nil)
	equal(t, "nothing was changed", app.request(room, "add", one), 1)

	_, err = app.tryOpen("x", Options{ClientID: "short"})
	equal(t, "reason code", failsWith[*ConnectError](t, err).ReasonCode, 0x85)
}

func Test_C04_follows_presence(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	room := app.create(alice, "short-grace", id)
	seen := seeing(room)
	app.join(bob, "short-grace", id, JoinOptions{})
	until(t, "bob online", func() bool { return seen.presenceOf("bob", StatusOnline) > 0 })

	bob.Close()
	until(t, "bob reconnecting", func() bool { return seen.presenceOf("bob", StatusReconnecting) > 0 })
	until(t, "bob left", func() bool { return seen.presenceOf("bob", StatusLeft) > 0 })
	equal(t, "members", room.Members(), []Member{{"alice", "owner", StatusOnline}})
}

func Test_C06_converges_when_the_last_event_is_lost_and_the_room_goes_quiet(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{SyncInterval: 800 * time.Millisecond})
	aliceRoom := app.create(alice, "counter", id)
	seen := seeing(app.join(bob, "counter", id, JoinOptions{}))
	app.server.drop(t, bob, "changed", 1)
	app.do(aliceRoom, "add", amount(7))
	until(t, "bob catches up through a sync", func() bool { return seen.snapshots.last() == 7 })
	// The event itself was never delivered; its effect arrived with the snapshot.
	equal(t, "events", seen.seqs.count(), 0)
	app.do(aliceRoom, "add", one)
	until(t, "events continue after the snapshot", func() bool { return seen.values.last() == 8 })
}

func Test_C07_repairs_a_gap_in_the_middle_of_the_stream(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	aliceRoom := app.create(alice, "counter", id)
	seen := seeing(app.join(bob, "counter", id, JoinOptions{}))
	app.do(aliceRoom, "add", one)
	app.server.drop(t, bob, "changed", 1)
	app.do(aliceRoom, "add", one) // lost
	app.do(aliceRoom, "add", one) // arrives, but cannot be placed yet
	until(t, "bob ends on the right value", func() bool { return seen.values.last() == 3 })
	check(t, "nothing went backwards", isSorted(&seen.values))
	check(t, "a snapshot closed the gap", seen.snapshots.count() >= 2)
	app.do(aliceRoom, "add", one)
	until(t, "and keeps following", func() bool { return seen.values.last() == 4 })
}

func Test_C09_reports_an_unknown_outcome_not_a_rejection_when_no_reply_ever_arrives(t *testing.T) {
	app := live(t)
	alice := app.open("alice", Options{RetryInterval: 200 * time.Millisecond, RequestTimeout: time.Second})
	room := app.create(alice, "counter", newID())
	app.server.drop(t, alice, "$reply", 1000)
	failsWith[*OutcomeUnknownError](t, room.Request(t.Context(), "add", amount(5), nil))
	app.server.drop(t, alice, "$reply", 0)
	equal(t, "it was applied, exactly once", app.request(room, "add", amount(0)), 5)
}

func Test_C10_finishes_a_request_that_was_in_flight_when_the_connection_dropped(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	room := app.create(alice, "counter", id)
	bobSees := seeing(app.join(bob, "counter", id, JoinOptions{}))

	// The command is applied, but its reply is lost and then the connection goes too.
	app.server.drop(t, alice, "$reply", 1)
	inFlight := begin(func() (result int, err error) {
		err = room.Request(t.Context(), "add-async", amount(3), &result)
		return result, err
	})
	until(t, "the command to be applied", func() bool { return bobSees.values.last() == 3 })
	app.server.disconnect(t, alice)

	// After the reconnect it is sent again under the same command id, and the room answers from its memory.
	until(t, "the request is over", inFlight.isOver)
	equal(t, "result", inFlight.succeeded(t), 3)
	equal(t, "value", app.request(room, "add", amount(0)), 3)
}

func Test_C11_fails_fast_instead_of_queueing_while_there_is_no_connection(t *testing.T) {
	app := live(t)
	alice := app.open("alice", Options{ReconnectDelay: 2 * time.Second, MaxReconnectDelay: 2 * time.Second})
	room := app.create(alice, "counter", newID())
	app.server.disconnect(t, alice)
	until(t, "alice notices the drop", func() bool { return alice.State() == Reconnecting })
	failsAs(t, room.Request(t.Context(), "add", one, nil), ErrNotConnected)
	failsAs(t, room.Send("add", one), ErrNotConnected)
	until(t, "alice reconnects", func() bool { return alice.State() == Connected })
	equal(t, "result", app.request(room, "add", one), 1)
}

func Test_C12_keeps_a_player_with_two_clients_online_while_both_reconnect(t *testing.T) {
	app := live(t)
	id := newID()
	watcherRoom := app.create(app.open("watcher", Options{}), "seconds-grace", id)
	watcherSees := seeing(watcherRoom)
	clients := []*Client{app.open("alice", Options{}), app.open("alice", Options{})}
	var sees []*sights
	var states log[ClientState]
	for _, client := range clients {
		sees = append(sees, seeing(app.join(client, "seconds-grace", id, JoinOptions{})))
		client.OnStateChange(states.add)
	}
	for _, client := range clients {
		app.server.disconnect(t, client)
	}
	until(t, "both reconnect", func() bool { return states.count() == 4 })
	time.Sleep(3500 * time.Millisecond) // longer than this room type's grace period

	app.do(watcherRoom, "add", amount(4))
	until(t, "both receive the event", func() bool { return sees[0].values.last() == 4 && sees[1].values.last() == 4 })
	equal(t, "sequence numbers", sees[0].seqs.last(), sees[1].seqs.last())
	equal(t, "alice left", watcherSees.presenceOf("alice", StatusLeft), 0)
	check(t, "alice is online", slices.ContainsFunc(watcherRoom.Members(), func(member Member) bool {
		return member.Player == "alice" && member.Status == StatusOnline
	}))
}

func Test_C13_reconnects_with_a_new_token_when_the_server_closes_for_an_expired_one(t *testing.T) {
	app := live(t)
	id := newID()
	var tokens guarded[int]
	bob := app.open("bob", Options{})
	alice := app.open("alice", Options{
		// Longer than a connection lasts here, so that lasting does not start the back-off again.
		ReconnectDelay: 100 * time.Millisecond, MaxReconnectDelay: 10 * time.Second,
		Token: func(context.Context) (string, error) {
			tokens.change(func(count *int) { *count++ })
			if tokens.get() <= 2 {
				return "expires-in-ms:1500", nil
			}
			return "expires-in-ms:60000", nil
		},
	})
	aliceRoom, bobRoom := app.create(alice, "counter", id), app.join(bob, "counter", id, JoinOptions{})
	aliceSees, bobSees := seeing(aliceRoom), seeing(bobRoom)
	var states log[ClientState]
	var times log[time.Time]
	alice.OnStateChange(func(state ClientState) {
		times.add(time.Now())
		states.add(state)
	})

	until(t, "alice's token expires twice", func() bool { return states.count() == 4 })
	equal(t, "states", states.all(), []ClientState{Reconnecting, Connected, Reconnecting, Connected})
	equal(t, "tokens", tokens.get(), 3)
	// The first delay each time, 0.1 s with its spread, and not twice as much the second time.
	at := times.all()
	check(t, "it is back at once", at[1].Sub(at[0]) < time.Second && at[3].Sub(at[2]) < time.Second)
	until(t, "alice joins her room again", func() bool { return aliceSees.snapshots.count() >= 2 })
	equal(t, "result", app.request(aliceRoom, "add", one), 1)
	until(t, "bob receives alice's change", func() bool { return bobSees.values.last() == 1 })
	equal(t, "you", aliceRoom.You(), Member{"alice", "owner", StatusOnline})
	equal(t, "alice left", bobSees.presenceOf("alice", StatusLeft), 0)
}

func Test_C14_closes_a_room_whose_rejoin_cannot_be_read_and_does_not_try_again(t *testing.T) {
	app := live(t)
	alice := app.open("alice", Options{})
	room := app.join(alice, "strict-return", newID(), JoinOptions{Create: true, Data: "nonsense"})
	var closed log[ClosedInfo]
	room.OnClosed(closed.add)
	app.server.disconnect(t, alice)
	until(t, "the room closes because its rejoin cannot be read", func() bool { return closed.count() > 0 })
	equal(t, "reason", closed.last().Reason, ReasonRemoved)
	check(t, closed.last().Message, strings.HasPrefix(closed.last().Message, "The payload could not be read"))
	until(t, "alice is connected again", func() bool { return alice.State() == Connected })
	time.Sleep(300 * time.Millisecond) // a rejoin tried again would come within a few reconnect delays
	equal(t, "times it closed", closed.count(), 1)
	equal(t, "state", alice.State(), Connected)
}

func Test_C15_tells_the_app_when_it_is_kicked_when_the_room_closes_and_when_the_room_is_lost(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	aliceRoom, bobRoom := app.create(alice, "counter", id), app.join(bob, "counter", id, JoinOptions{})
	var aliceClosed, bobClosed log[ClosedInfo]
	aliceRoom.OnClosed(aliceClosed.add)
	bobRoom.OnClosed(bobClosed.add)
	app.do(aliceRoom, "kick", map[string]string{"player": "bob"})
	until(t, "bob is told", func() bool { return bobClosed.count() == 1 })
	failsWith[*RoomClosedError](t, bobRoom.Request(t.Context(), "add", one, nil))
	equal(t, "alice's room is open", aliceClosed.count(), 0)
	app.do(aliceRoom, "close", nil)
	until(t, "alice is told", func() bool { return aliceClosed.count() == 1 })
	equal(t, "closed", append(bobClosed.all(), aliceClosed.all()...), []ClosedInfo{{ReasonKicked, "bye"}, {ReasonClosed, "done"}})

	// An in-memory room whose server-side state disappears.
	lost := app.create(alice, "counter", newID())
	app.do(lost, "deactivate", nil)
	until(t, "alice learns the room is lost", func() bool { return lost.ClosedReason() == ReasonLost })
}

func Test_C16_follows_a_room_with_storage_that_restarted_without_the_app_doing_anything(t *testing.T) {
	app := live(t)
	room := app.create(app.open("alice", Options{}), "pcounter", newID())
	seen := seeing(room)
	app.do(room, "add", amount(9))
	app.do(room, "deactivate", nil)
	until(t, "a snapshot from the restarted room", func() bool { return seen.snapshots.last() == 9 })
	equal(t, "result", app.request(room, "add", one), 10)
	until(t, "events flow in the new epoch", func() bool { return seen.values.last() == 10 })
	equal(t, "closed", room.ClosedReason(), ClosedReason(""))
}

func Test_C17_stops_following_a_room_after_leaving_it(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	aliceRoom, bobRoom := app.create(alice, "counter", id), app.join(bob, "counter", id, JoinOptions{})
	seen := seeing(bobRoom)
	equal(t, "leave", bobRoom.Leave(t.Context()), nil)
	app.do(aliceRoom, "add", one)
	time.Sleep(300 * time.Millisecond)
	equal(t, "events", seen.seqs.count(), 0)
	equal(t, "reason", bobRoom.ClosedReason(), ReasonLeft)
	failsWith[*RoomClosedError](t, bobRoom.Request(t.Context(), "add", one, nil))
}

func (a *liveApp) history(read func(context.Context, *HistoryOptions) (HistoryPage, error), options HistoryOptions) HistoryPage {
	a.Helper()
	page, err := read(a.Context(), &options)
	if err != nil {
		a.Fatal(err)
	}
	return page
}

func Test_C18_gets_every_kept_event_once_and_in_order_across_a_reconnect_and_pages_back_to_older_ones(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	aliceRoom := app.create(alice, "counter", id)
	app.do(aliceRoom, "say", say("before bob"))
	bobRoom := app.join(bob, "counter", id, JoinOptions{})
	seen := seeing(bobRoom)
	app.do(aliceRoom, "say", say("one"))
	until(t, "bob receives the first kept event", func() bool { return seen.said.count() == 1 })
	var states log[ClientState]
	bob.OnStateChange(states.add)
	app.server.disconnect(t, bob)
	until(t, "bob notices the drop", func() bool { return states.count() > 0 })
	app.do(aliceRoom, "say", say("two")) // bob misses these, or gets them right after joining again
	app.do(aliceRoom, "typing", nil)
	app.do(aliceRoom, "say", say("three"))
	until(t, "bob has the kept events he missed", func() bool { return seen.said.count() == 3 })
	app.do(aliceRoom, "say", say("four"))
	until(t, "bob has every kept event", func() bool { return seen.said.count() == 4 })

	// Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
	equal(t, "said", strings.ReplaceAll(strings.Join(seen.said.all(), ", "), " (replayed)", ""), "one, two, three, four")
	equal(t, "positions", seen.positions.all(), []int64{2, 3, 4, 5})

	// What was kept before bob joined is one page back. It was sent to every member, so he can read it.
	page := app.history(bobRoom.History, HistoryOptions{})
	equal(t, "kept", len(page.Events), 1)
	event := page.Events[0]
	equal(t, "event", fmt.Sprint(event.Name, event.HistoryPosition, textOf(event), page.More), "said1before bobfalse")
	equal(t, "the page after the last", len(app.history(bobRoom.History, HistoryOptions{}).Events), 0)

	// A named position reads from there, however often.
	page = app.history(bobRoom.History, HistoryOptions{Limit: 2, Before: 5})
	equal(t, "positions", []int64{page.Events[0].HistoryPosition, page.Events[1].HistoryPosition}, []int64{3, 4})
	check(t, "there is more", page.More)
}

func Test_C19_replays_kept_events_that_were_lost_on_the_way_before_the_snapshot_that_repairs_the_gap(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.open("bob", Options{})
	aliceRoom, bobRoom := app.create(alice, "counter", id), app.join(bob, "counter", id, JoinOptions{})
	var seen log[string]
	bobRoom.OnSnapshot(func(s Snapshot) {
		if s.HistoryGap {
			seen.add("snapshot with a gap")
		} else {
			seen.add("snapshot")
		}
	})
	bobRoom.On("said", func(e Event) { seen.add(textOf(e)) })

	// The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the room's answer
	// to bob's place brings the two that were lost, and the third again, which is not given twice.
	app.server.drop(t, bob, "said", 2)
	for _, text := range []string{"one", "two", "three"} {
		app.do(aliceRoom, "say", say(text))
	}
	until(t, "bob has the kept events that were lost", func() bool { return seen.count() == 5 })
	app.do(aliceRoom, "say", say("four"))
	until(t, "bob receives the next kept event", func() bool { return seen.last() == "four" })
	equal(t, "seen", seen.all(),
		[]string{"snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"})
}

func Test_C20_gets_what_was_kept_while_it_was_out_after_it_was_removed_before_anything_was_kept(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.openAwayForLong("bob")

	// In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
	aliceRoom := app.create(alice, "quiet", id)
	aliceSees, seen := seeing(aliceRoom), seeing(app.join(bob, "quiet", id, JoinOptions{}))
	app.do(aliceRoom, "add", one)
	until(t, "bob receives an event", func() bool { return seen.values.last() == 1 })
	app.server.disconnect(t, bob)
	until(t, "bob is removed", func() bool { return aliceSees.presenceOf("bob", StatusLeft) > 0 })
	app.do(aliceRoom, "say", say("one"))
	app.do(aliceRoom, "say", say("two"))
	until(t, "bob has what was kept while he was out", func() bool { return seen.said.count() == 2 })
	app.do(aliceRoom, "say", say("three"))
	until(t, "bob receives the next kept event", func() bool { return seen.said.count() == 3 })
	equal(t, "said", seen.said.all(), []string{"one (replayed)", "two (replayed)", "three"})
}

func Test_C21_follows_the_room_again_after_it_was_removed_while_away(t *testing.T) {
	app := live(t)
	id := newID()
	alice, bob := app.open("alice", Options{}), app.openAwayForLong("bob")
	aliceRoom := app.create(alice, "quick", id)
	aliceSees := seeing(aliceRoom)
	bobRoom := app.join(bob, "quick", id, JoinOptions{})
	seen := seeing(bobRoom)
	for range 3 {
		app.do(aliceRoom, "add", one)
	}
	until(t, "bob receives three events", func() bool { return seen.values.last() == 3 })
	app.server.disconnect(t, bob)
	until(t, "bob is removed", func() bool { return aliceSees.presenceOf("bob", StatusLeft) > 0 })
	app.do(aliceRoom, "add", amount(10))
	app.do(aliceRoom, "say", say("while bob was out"))

	// Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
	until(t, "bob is back", func() bool { return aliceSees.presenceOf("bob", StatusOnline) == 2 })
	until(t, "bob has the state as it is now", func() bool { return seen.snapshots.last() == 13 })
	equal(t, "said", seen.said.all(), []string{"while bob was out (replayed)"})

	// and the events after it, none of them dropped as one he already has.
	app.do(aliceRoom, "add", one)
	until(t, "bob receives the next event", func() bool { return seen.values.last() == 14 })
	equal(t, "closed", bobRoom.ClosedReason(), ClosedReason(""))
}

func gameOf(e Event) string {
	var data struct{ Game string }
	if err := e.Decode(&data); err != nil {
		panic(err)
	}
	if e.Replayed {
		data.Game += " (replayed)"
	}
	return data.Game
}

// following adds a handler of invites before the client connects.
func following(seen *log[string]) Options {
	return Options{UserChannel: func(user *UserChannel) { user.On("invite", func(e Event) { seen.add(gameOf(e)) }) }}
}

func Test_C22_gets_notices_from_server_code_on_every_client_of_its_user_from_the_moment_it_is_connected(t *testing.T) {
	app := live(t)
	player := "user-" + newID()
	var firstSees, secondSees log[string]
	first := app.open(player, following(&firstSees))

	// Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
	equal(t, "the first notice", app.server.notify(t, player, "g1", false, 0), "Sent")
	second := app.open(player, following(&secondSees))
	equal(t, "the second notice", app.server.notify(t, player, "g2", true, 0), "Sent")
	until(t, "both get the notices", func() bool { return firstSees.count() == 2 && secondSees.count() == 1 })
	equal(t, "first", firstSees.all(), []string{"g1", "g2"})
	equal(t, "second", secondSees.all(), []string{"g2"})
	check(t, "both have the channel", first.User() != nil && second.User() != nil)
}

func Test_C23_gives_a_new_client_the_notices_kept_while_the_user_had_nothing_open_before_live_ones(t *testing.T) {
	app := live(t)
	player := "user-" + newID()
	equal(t, "one that is kept", app.server.notify(t, player, "g1", true, 0), "Kept")
	equal(t, "one that is not", app.server.notify(t, player, "lost", false, 0), "Dropped")
	var seen log[string]
	app.open(player, following(&seen))
	until(t, "the kept notice", func() bool { return seen.count() == 1 })
	equal(t, "a live one", app.server.notify(t, player, "g2", false, 0), "Sent")
	until(t, "the live notice", func() bool { return seen.count() == 2 })
	equal(t, "seen", seen.all(), []string{"g1 (replayed)", "g2"})
}

func Test_C42_reconnects_and_goes_on_after_a_message_larger_than_it_accepts(t *testing.T) {
	app := live(t)
	player := "user-" + newID()
	client := app.open(player, Options{MaxIncomingMessageBytes: 4096, ReconnectDelay: 100 * time.Millisecond})
	room := app.create(client, "counter", newID())
	var states log[ClientState]
	client.OnStateChange(func(state ClientState) { states.add(state) })
	// The server does not keep it. One that it keeps would come again with every snapshot.
	equal(t, "the large notice", app.server.notify(t, player, "g1", false, 5000), "Sent")
	until(t, "a new connection", func() bool { return states.count() == 2 })
	equal(t, "states", states.all(), []ClientState{Reconnecting, Connected})
	equal(t, "the answer", add(t, room, 1), 1)
}

func Test_C24_pages_the_history_of_a_new_client_on_from_its_catch_up_however_early_the_app_asks(t *testing.T) {
	app := live(t)
	player := "user-" + newID()

	// Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
	for _, game := range []string{"g1", "g2", "g3"} {
		equal(t, game, app.server.notify(t, player, game, true, 20_000), "Kept")
	}
	user := app.open(player, Options{}).User()
	var read []string
	for range 2 {
		for _, event := range app.history(user.History, HistoryOptions{Limit: 1}).Events {
			event.Replayed = false
			read = append(read, fmt.Sprint(event.HistoryPosition, gameOf(event)))
		}
	}
	equal(t, "read", read, []string{"2g2", "1g1"})
}

func Test_comes_back_with_its_rooms_after_pause_and_resume_and_keeps_its_seat(t *testing.T) {
	app := live(t)
	id := newID()
	alice := app.open("alice", Options{})
	bob := app.open("bob", Options{ReconnectDelay: 5 * time.Second, MaxReconnectDelay: 5 * time.Second})
	aliceRoom, bobRoom := app.create(alice, "counter", id), app.join(bob, "counter", id, JoinOptions{})
	aliceSees, seen := seeing(aliceRoom), seeing(bobRoom)
	bob.Pause()
	equal(t, "state", bob.State(), Paused)
	until(t, "alice sees bob away", func() bool { return aliceSees.presenceOf("bob", StatusReconnecting) > 0 })
	app.do(aliceRoom, "add", one)
	app.do(aliceRoom, "say", say("hello"))
	failsAs(t, bobRoom.Request(t.Context(), "add", one, nil), ErrNotConnected)

	started := time.Now()
	bob.Resume()
	until(t, "bob has caught up", func() bool { return seen.said.count() > 0 && seen.snapshots.last() == 1 })
	check(t, "not after the back-off of 5 s", time.Since(started) < 3*time.Second)
	equal(t, "said", seen.said.all(), []string{"hello (replayed)"})
	equal(t, "result", app.request(bobRoom, "add", one), 2)
	equal(t, "bob left", aliceSees.presenceOf("bob", StatusLeft), 0)

	// On a connection that is there, Resume only looks.
	var states log[ClientState]
	bob.OnStateChange(states.add)
	bob.Resume()
	time.Sleep(500 * time.Millisecond)
	equal(t, "states", states.count(), 0)
	equal(t, "result", app.request(bobRoom, "add", one), 3)
}

func Test_sends_and_reads_text_and_numbers_as_they_are(t *testing.T) {
	app := live(t)
	room := app.create(app.open("alice", Options{}), "counter", newID())
	seen := seeing(room)
	text := "Zürich 🎲 \x00 \"quoted\" <&>\u2028"
	app.do(room, "say", say(text))
	until(t, "the text comes back", func() bool { return seen.said.count() > 0 })
	equal(t, "said", seen.said.last(), text)
	large := int64(1)<<53 + 1
	var stamped int64
	equal(t, "stamp", room.Request(t.Context(), "stamp", map[string]int64{"at": large}, &stamped), nil)
	equal(t, "number", stamped, large)
	check(t, "a number that is none is not sent", room.Request(t.Context(), "stamp", math.Inf(1), nil) != nil)
}

func Test_follows_a_room_that_sends_faster_than_the_app_handles(t *testing.T) {
	app := live(t)
	id := newID()
	aliceRoom := app.create(app.open("alice", Options{}), "counter", id)
	bobRoom := app.join(app.open("bob", Options{MaxPendingHandlerCalls: 20}), "counter", id, JoinOptions{})
	var values log[int]
	bobRoom.OnSnapshot(func(s Snapshot) { values.add(valueOf(s.View)) })
	bobRoom.On("changed", func(e Event) {
		values.add(valueOf(e.Data))
		time.Sleep(2 * time.Millisecond)
	})
	for range 10 {
		var adding sync.WaitGroup
		for range 30 {
			adding.Go(func() { equal(t, "add", aliceRoom.Request(t.Context(), "add", one, nil), nil) })
		}
		adding.Wait()
	}
	until(t, "bob ends where the room is", func() bool { return values.last() == 300 })
	check(t, "nothing went backwards", isSorted(&values))
}
