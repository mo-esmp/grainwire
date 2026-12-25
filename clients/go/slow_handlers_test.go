package grainwire

import (
	"fmt"
	"sync"
	"testing"
	"testing/synctest"
	"time"
)

// An app whose handlers cannot keep up with a room, against a gateway the test scripts.

// busyApp is busy with something until the test says that it goes on. One handler call waits for that, and all others behind
// it.
type busyApp struct {
	seen *[]string
	idle chan struct{}
}

func (a *busyApp) goOn() {
	close(a.idle)
	synctest.Wait()
}

// busy returns an app that is busy in a handler of the room's first snapshot. So many calls may wait behind it.
func (g *scriptedGateway) busy(limit int, first ...string) (*busyApp, *Client, *Room) {
	g.Helper()
	client, room := g.joined(Options{MaxPendingHandlerCalls: limit}, first...)
	app := &busyApp{watch(room), make(chan struct{})}
	client.OnStateChange(func(state ClientState) { *app.seen = append(*app.seen, "state "+string(state)) })
	room.OnClosed(func(info ClosedInfo) { *app.seen = append(*app.seen, "closed "+string(info.Reason)) })
	room.OnSnapshot(func(Snapshot) { <-app.idle })
	synctest.Wait()
	return app, client, room
}

func Test_calls_that_wait_for_a_busy_app_are_limited_and_the_room_carries_on_from_a_snapshot(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, room := g.busy(10)

		// Fifty events arrive while the app is busy. The client keeps reading its connection all the while: a request sent
		// after the events is answered.
		for seq := 1; seq <= 50; seq++ {
			g.deliver(changed("e1", seq, seq))
		}
		probing := g.requesting(room, "add", nil)
		g.reply(g.untilSent("cmd/add", 1), okReply("50"))
		equal(g, "result", probing.succeeded(g), 50)

		// The room asks the server for nothing as long as the app has not caught up.
		g.wait(14 * time.Second)
		equal(g, "syncs", len(g.sent("sys/sync")), 0)
		equal(g, "seen", *app.seen, []string{"S0"})

		// The app works off what waited: ten events, not fifty. Then the room asks for the state as it is now.
		app.goOn()
		syncs := g.sent("sys/sync")
		equal(g, "syncs", len(syncs), 1)
		equal(g, "seq", syncs[0].body["seq"], any(-1.0))
		g.deliver(snapshotOf("e1", 50, 50))
		g.reply(syncs[0], resyncedReply)
		g.deliver(changed("e1", 51, 51))

		// What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed, and the
		// events after it.
		want := []string{"S0"}
		for seq := 1; seq <= 10; seq++ {
			want = append(want, fmt.Sprintf("E%d#%d", seq, seq))
		}
		equal(g, "seen", *app.seen, append(want, "S50", "E51#51"))
		equal(g, "view", valueOf(room.Snapshot().View), 50)
	})
}

func Test_calls_that_wait_for_a_busy_app_are_limited_by_the_size_of_their_messages_too(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{MaxIncomingMessageBytes: 4096})
		app := &busyApp{watch(room), make(chan struct{})}
		// A message counts once, however many handlers it is for.
		room.On("changed", func(Event) {})
		room.OnAny(func(Event) {})
		room.OnSnapshot(func(Snapshot) { <-app.idle })
		synctest.Wait()

		// 16 times 4,096 bytes may wait: 16 of these events, and not 17.
		want := []string{"S0"}
		for seq := 1; seq <= 30; seq++ {
			g.deliver(sized(changed("e1", seq, seq), 4000))
			if seq <= 16 {
				want = append(want, fmt.Sprintf("E%d#%d", seq, seq))
			}
		}
		app.goOn()
		equal(g, "seen", *app.seen, want)
		syncs := g.sent("sys/sync")
		equal(g, "syncs", len(syncs), 1)
		equal(g, "seq", syncs[0].body["seq"], any(-1.0))
		g.deliver(snapshotOf("e1", 30, 30))
		g.reply(syncs[0], resyncedReply)

		// What was called makes room again.
		want = append(want, "S30")
		for seq := 31; seq <= 60; seq++ {
			g.deliver(sized(changed("e1", seq, seq), 4000))
			want = append(want, fmt.Sprintf("E%d#%d", seq, seq))
		}
		equal(g, "seen", *app.seen, want)
	})
}

func Test_a_snapshot_counts_for_what_waits_too_among_all_its_calls(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{MaxIncomingMessageBytes: 4096})
		app := &busyApp{watch(room), make(chan struct{})}
		room.OnSnapshot(func(Snapshot) {})
		room.OnSnapshot(func(Snapshot) { <-app.idle })
		synctest.Wait()
		want := []string{"S0"}
		for at := 1; at <= 20; at++ {
			g.deliver(sized(snapshotOf("e1", at, at), 4000))
			if at <= 16 {
				want = append(want, fmt.Sprintf("S%d", at))
			}
		}
		app.goOn()
		equal(g, "seen", *app.seen, want)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
	})
}

func Test_the_app_has_caught_up_once_half_of_the_calls_and_half_of_their_bytes_are_worked_off(t *testing.T) {
	caughtUp := func(limit int, maxBytes int64) []bool {
		var lock sync.Mutex
		var seen []bool
		over := make(chan struct{})
		queue := &handlerQueue{lock: &lock, limit: limit, maxBytes: maxBytes, onCaughtUp: func() {}}
		ask := &handler[int]{call: func(int) {
			lock.Lock()
			defer lock.Unlock()
			seen = append(seen, queue.hasCaughtUp())
		}}
		lock.Lock()
		for range 4 {
			ask.queue(queue, 0, 25)
		}
		(&handler[int]{call: func(int) { close(over) }}).queue(queue, 0, 0)
		lock.Unlock()
		<-over
		return seen
	}

	synctest.Test(t, func(t *testing.T) {
		// Behind each of the four calls wait 75, 50, 25 and 0 bytes, and 4, 3, 2 and 1 calls.
		equal(t, "by size", caughtUp(100, 100), []bool{false, true, true, true})
		equal(t, "by count", caughtUp(4, 1000), []bool{false, false, true, true})
	})
}

func kept(se string, seq, h int) string {
	return changed(se, seq, h, fmt.Sprintf(`"h":%d`, h))
}

func Test_kept_events_whose_calls_were_skipped_are_replayed_with_the_snapshot_the_room_carries_on_from(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, _ := g.busy(10, snapshotOf("e1", 0, 0, `"h":0`))
		want := []string{"S0"}
		for seq := 1; seq <= 50; seq++ {
			g.deliver(kept("e1", seq, seq))
			if seq <= 10 {
				want = append(want, fmt.Sprintf("E%d#%dh%d", seq, seq, seq))
			}
		}

		// The room names the last kept event the app was given, not the last one that arrived.
		app.goOn()
		sync := g.untilSent("sys/sync", 1)
		g.expectBody(sync, `{"ri":"i1","se":"e1","seq":-1,"h":10}`)

		// The server answers with the newest of what was missed and tells of the rest.
		g.deliver(snapshotOf("e1", 50, 50, `"h":50,"after":10,"gap":true`, missed([2]int{49, 49}, [2]int{50, 50})))
		g.reply(sync, resyncedReply)
		g.deliver(kept("e1", 51, 51))
		equal(g, "seen", *app.seen, append(want, "E49h49r", "E50h50r", "S50!", "E51#51h51"))
	})
}

func Test_a_late_snapshot_does_not_make_the_room_forget_the_kept_events_the_app_was_not_given(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, _ := g.busy(2, snapshotOf("e2", 0, 0, `"h":4`))
		// Events 5 and 6 wait for the app. There is no room for event 7.
		g.deliver(kept("e2", 1, 5), kept("e2", 2, 6), kept("e2", 3, 7))
		app.goOn()

		// A snapshot of an epoch the client never saw was on its way for a long time. It ends before event 7 and says nothing
		// of it.
		g.deliver(snapshotOf("e1", 3, 4, `"h":4`))
		equal(g, "seen", *app.seen, []string{"S0", "E5#1h5", "E6#2h6", "S4"})

		// The room is asked with the place before event 7, whichever sync gets there, and its answer brings the event.
		syncs := g.sent("sys/sync")
		for _, sync := range syncs {
			equal(g, "place", sync.body["h"], any(6.0))
		}
		g.deliver(snapshotOf("e2", 3, 7, `"h":7,"after":6`, missed([2]int{7, 7})))
		g.reply(syncs[len(syncs)-1], resyncedReply+`,"ri":"i1","se":"e2","at":3`)
		g.deliver(kept("e2", 4, 8))
		equal(g, "seen since", (*app.seen)[4:], []string{"E7h7r", "S7", "E8#4h8"})
	})
}

func Test_a_room_that_is_skipping_asks_again_when_its_snapshot_does_not_come_and_names_its_place(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, _ := g.busy(10, snapshotOf("e1", 0, 0, `"h":0`))
		for seq := 1; seq <= 20; seq++ {
			g.deliver(kept("e1", seq, seq))
		}
		app.goOn()
		first := g.untilSent("sys/sync", 1)
		g.reply(first, resyncedReply) // and its snapshot is lost
		second := g.untilSent("sys/sync", 2)
		wait := second.at - first.at
		check(g, "two seconds later", wait >= 2*time.Second && wait <= 2100*time.Millisecond)
		equal(g, "places", []any{first.body["h"], second.body["h"]}, []any{10.0, 10.0})

		g.reconnected(acceptance{})
		rejoin := g.untilSent("sys/join", 2)
		equal(g, "place", rejoin.body["h"], any(10.0))
		var events [][2]int
		want := []string{"state reconnecting", "state connected"}
		for h := 11; h <= 20; h++ {
			events = append(events, [2]int{h, h})
			want = append(want, fmt.Sprintf("E%dh%dr", h, h))
		}
		g.deliver(snapshotOf("e1", 20, 20, `"h":20,"after":10`, missed(events...)))
		g.reply(rejoin, joinedReply)
		equal(g, "seen since", (*app.seen)[11:], append(want, "S20"))
	})
}

func Test_a_snapshot_the_app_has_no_place_for_is_asked_for_again_once_it_has(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, room := g.busy(2)
		g.deliver(changed("e1", 1, 1), changed("e1", 2, 2), changed("e1", 3, 3))

		// The app syncs by itself, while its handlers are still behind.
		syncing := g.syncing(room)
		sync := g.untilSent("sys/sync", 1)
		g.deliver(snapshotOf("e1", 3, 3))
		g.reply(sync, resyncedReply)
		syncing.succeeded(g)
		equal(g, "view", valueOf(room.Snapshot().View), 3)
		app.goOn()
		equal(g, "seen", *app.seen, []string{"S0", "E1#1", "E2#2"})
		again := g.untilSent("sys/sync", 2)
		g.deliver(snapshotOf("e1", 3, 3))
		g.reply(again, resyncedReply)
		equal(g, "seen since", (*app.seen)[3:], []string{"S3"})
	})
}

func Test_kept_events_in_a_snapshot_the_app_has_no_place_for_come_with_the_next_one(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, _ := g.busy(2, snapshotOf("e1", 0, 0, `"h":0`))
		g.deliver(kept("e1", 1, 1), kept("e1", 2, 2))

		// The room restarts, and what it kept meanwhile comes with its snapshot, while the app is still behind.
		snapshot := snapshotOf("e2", 0, 4, `"h":4,"after":2`, missed([2]int{3, 3}, [2]int{4, 4}))
		g.deliver(snapshot)
		equal(g, "seen", *app.seen, []string{"S0"})
		app.goOn()
		sync := g.untilSent("sys/sync", 1)
		equal(g, "place", sync.body["h"], any(2.0))
		g.deliver(snapshot)
		g.reply(sync, resyncedReply)
		equal(g, "seen", *app.seen, []string{"S0", "E1#1h1", "E2#2h2", "E3h3r", "E4h4r", "S4"})
	})
}

func Test_a_client_whose_app_stays_behind_does_not_wake_over_and_over(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, _, _ := g.busy(2, snapshotOf("e1", 0, 0, `"h":0`))
		g.deliver(kept("e1", 1, 1), kept("e1", 2, 2), kept("e1", 3, 3))
		// It has caught up for a moment, and the server does not answer the sync that follows.
		app.goOn()
		g.untilSent("sys/sync", 1)
		g.wait(2500 * time.Millisecond)
		looks := g.looks.Load()
		g.wait(2 * time.Second)
		// All there is to do is to send the sync again.
		check(g, "it wakes now and then", g.looks.Load()-looks < 20)
	})
}

func Test_the_news_that_a_room_is_closed_or_the_connection_lost_reaches_an_app_that_is_behind(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		app, client, _ := g.busy(2)
		for seq := 1; seq <= 5; seq++ {
			g.deliver(changed("e1", seq, seq))
		}
		g.deliver(closedNotice("kicked", ""))
		g.connection().end(0)
		client.Close()
		app.goOn()
		equal(g, "seen", *app.seen,
			[]string{"S0", "E1#1", "E2#2", "closed kicked", "state reconnecting", "state disconnected"})
	})
}

func Test_an_app_that_stays_slower_than_the_room_gets_snapshots_and_never_goes_backwards(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{MaxPendingHandlerCalls: 5})
		type call struct {
			isSnapshot bool
			value      int
		}
		var seen []call
		room.OnSnapshot(func(s Snapshot) { seen = append(seen, call{true, valueOf(s.View)}) })
		room.On("changed", func(e Event) {
			seen = append(seen, call{false, valueOf(e.Data)})
			time.Sleep(3 * time.Millisecond)
		})
		answered := 0
		answerSyncs := func(position int) {
			for _, sync := range g.sent("sys/sync")[answered:] {
				answered++
				g.deliver(snapshotOf("e1", position, position))
				g.reply(sync, resyncedReply)
			}
		}

		// The room produces events three times as fast as the app takes them. Every sync is answered with a snapshot of where
		// the room is. Then the room goes quiet, and the app ends up where the room is.
		for seq := 1; seq <= 300; seq++ {
			g.deliver(changed("e1", seq, seq))
			answerSyncs(seq)
			g.wait(time.Millisecond)
		}
		for range 300 {
			g.wait(10 * time.Millisecond)
			answerSyncs(300)
		}

		// The app missed events, and was told so with a snapshot each time: an event always follows the event or the snapshot
		// right before it.
		snapshots := 0
		for i, next := range seen {
			if next.isSnapshot {
				snapshots++
			}
			if i > 0 {
				before := seen[i-1].value
				check(g, fmt.Sprintf("%v follows %d", next, before),
					next.isSnapshot && next.value >= before || next.value == before+1)
			}
		}
		equal(g, "last", seen[len(seen)-1].value, 300)
		check(g, "it got snapshots and events", snapshots > 1 && len(seen)-snapshots > 1 && len(seen)-snapshots < 300)
	})
}
