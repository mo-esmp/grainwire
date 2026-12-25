package grainwire

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"testing"
	"testing/synctest"
	"time"
)

// Kept events and pages of history, against a gateway the test scripts.

func Test_a_room_names_its_place_after_a_reconnect_and_gets_the_missed_kept_events_before_the_snapshot(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":2`))
		seen := watch(room)
		g.deliver(changed("e1", 1, 1, `"h":3`))
		g.reconnected(acceptance{})

		// The join after the reconnect says which room the client followed and how far it got in its history.
		rejoin := g.untilSent("sys/join", 2)
		g.expectBody(rejoin, `{"create":false,"ri":"i1","h":3}`)

		// The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself, which the
		// app already has.
		g.deliver(snapshotOf("e2", 0, 5, `"h":6,"after":3`, missed([2]int{3, 1}, [2]int{5, 4}, [2]int{6, 5})))
		g.reply(rejoin, joinedReply)
		g.deliver(changed("e2", 1, 6, `"h":7`))
		equal(g, "seen", *seen, []string{"S0", "E1#1h3", "E4h5r", "E5h6r", "S5", "E6#1h7"})
	})
}

func Test_a_room_that_has_seen_no_kept_event_names_no_place(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.joined(Options{})
		g.reconnected(acceptance{})
		g.expectBody(g.untilSent("sys/join", 2), `{"create":false}`)
	})
}

func Test_a_sync_names_the_place_and_the_app_is_told_of_a_gap_in_the_catch_up(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":2`))
		seen := watch(room)
		g.syncing(room)
		sync := g.sent("sys/sync")[0]
		g.expectBody(sync, `{"ri":"i1","se":"e1","seq":0,"h":2}`)
		g.deliver(snapshotOf("e1", 300, 300, `"h":400,"after":2,"gap":true`, missed([2]int{399, 298}, [2]int{400, 299})))
		g.reply(sync, resyncedReply)
		equal(g, "seen", *seen, []string{"S0", "E298h399r", "E299h400r", "S300!"})

		// A handler added afterwards gets the snapshot the room has, and is told of its gap too.
		equal(g, "seen late", *watch(room), []string{"S300!"})
	})
}

func Test_a_snapshot_that_could_hide_kept_events_is_held_back_until_the_room_has_been_asked(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":2`))
		seen := watch(room)

		// The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because the room
		// was never told where this client is. The client does not apply it; it asks, from where it stands.
		g.deliver(changed("e1", 1, 1, `"h":3`), snapshotOf("e2", 0, 9, `"h":5`))
		sync := g.untilSent("sys/sync", 1)
		g.expectBody(sync, `{"ri":"i1","se":"e1","seq":1,"h":3}`)
		equal(g, "seen", *seen, []string{"S0", "E1#1h3"})
		equal(g, "view", valueOf(room.Snapshot().View), 0)
		g.deliver(snapshotOf("e2", 0, 9, `"h":5,"after":3`, missed([2]int{4, 7}, [2]int{5, 9})))
		g.reply(sync, resyncedReply)
		equal(g, "seen", *seen, []string{"S0", "E1#1h3", "E7h4r", "E9h5r", "S9"})
	})
}

func Test_a_snapshot_that_was_held_back_is_shown_when_the_room_says_that_nothing_was_missed(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":1`))
		seen := watch(room)
		g.deliver(snapshotOf("e1", 1, 5, `"h":2`))
		sync := g.untilSent("sys/sync", 1)
		g.deliver(changed("e1", 1, 5, `"h":2`)) // it had overtaken the event
		g.reply(sync, inSyncReply)
		equal(g, "seen", *seen, []string{"S0", "E5#1h2", "S5"})
	})
}

func Test_a_room_asks_once_its_join_is_over_when_a_snapshot_is_held_back_in_the_middle_of_it(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":2`))
		g.reconnected(acceptance{})
		rejoin := g.untilSent("sys/join", 2)
		g.deliver(snapshotOf("e2", 0, 9, `"h":5`))
		g.wait(time.Second)
		equal(g, "syncs", len(g.sent("sys/sync")), 0)
		g.reply(rejoin, joinedReply)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
		equal(g, "place", g.sent("sys/sync")[0].body["h"], any(2.0))
	})
}

// Pages of history

// page answers a request for history with "changed" events at the given positions. There is no more when next is 0.
func (g *scriptedGateway) page(to published, next int, positions ...int) {
	g.Helper()
	events := make([]string, len(positions))
	for i, h := range positions {
		events[i] = fmt.Sprintf(`{"t":"changed","h":%d,"d":{"value":%d}}`, h, h*10)
	}
	answer := `"status":"ok","code":"history","ri":"i1","events":[` + strings.Join(events, ",") + "]"
	if next != 0 {
		answer += fmt.Sprintf(`,"next":%d`, next)
	}
	g.reply(to, answer)
}

func (g *scriptedGateway) paging(room *Room, limit int, before int64) *task[HistoryPage] {
	return start(func() (HistoryPage, error) {
		return room.History(g.Context(), &HistoryOptions{Limit: limit, Before: before})
	})
}

func positions(g *scriptedGateway, paging *task[HistoryPage]) []int64 {
	g.Helper()
	var positions []int64
	for _, event := range paging.succeeded(g).Events {
		positions = append(positions, event.HistoryPosition)
	}
	return positions
}

func Test_pages_go_backwards_from_what_the_app_has_been_given(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":10`))
		g.deliver(changed("e1", 1, 11, `"h":11`))

		// Without a position the first page ends just before the join: the live event after it is not asked for again.
		paging := g.paging(room, 2, 0)
		first := g.sent("sys/history")[0]
		g.expectBody(first, `{"ri":"i1","before":11,"limit":2}`)
		g.page(first, 8, 8, 10)
		equal(g, "page", paging.succeeded(g), HistoryPage{More: true, Events: []Event{
			{Name: "changed", Data: json.RawMessage(`{"value":80}`), HistoryPosition: 8},
			{Name: "changed", Data: json.RawMessage(`{"value":100}`), HistoryPosition: 10},
		}})

		// A position the app names does not move where the pages without one continue.
		paging = g.paging(room, 0, 5)
		named := g.sent("sys/history")[1]
		g.expectBody(named, `{"ri":"i1","before":5}`)
		g.page(named, 0)
		equal(g, "page", paging.succeeded(g), HistoryPage{Events: []Event{}})

		// The next page without a position ends where the first one began. It is the last: the reply names no next.
		paging = g.paging(room, 0, 0)
		second := g.sent("sys/history")[2]
		g.expectBody(second, `{"ri":"i1","before":8}`)
		g.page(second, 0, 3)
		equal(g, "positions", positions(g, paging), []int64{3})
		paging = g.paging(room, 0, 0)
		g.expectBody(g.sent("sys/history")[3], `{"ri":"i1","before":3}`)

		// Options are checked before anything is sent.
		for _, options := range []HistoryOptions{{Limit: -1}, {Limit: 101}, {Before: -1}} {
			_, err := room.History(g.Context(), &options)
			check(g, "it is refused", err != nil && strings.Contains(err.Error(), "must be"))
		}
		equal(g, "requests", len(g.sent("sys/history")), 4)
	})
}

func Test_pages_asked_for_at_the_same_time_follow_one_another(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":10`))
		first, second := g.paging(room, 1, 0), g.paging(room, 1, 0)
		named := g.paging(room, 1, 4)
		ctx, cancel := context.WithCancel(g.Context())
		givenUp := start(func() (HistoryPage, error) { return room.History(ctx, nil) })
		third := g.paging(room, 1, 0)
		cancel()
		synctest.Wait()
		failsAs(g, givenUp.failed(g), context.Canceled)

		// Only the first is sent, and the one that names its position, which does not wait in that line.
		g.wait(500 * time.Millisecond)
		sent := g.sent("sys/history")
		equal(g, "requests", len(sent), 2)
		equal(g, "before", sent[1].body["before"], any(4.0))
		g.page(sent[0], 10, 10)
		equal(g, "first", positions(g, first), []int64{10})
		request := g.sent("sys/history")[2]
		equal(g, "before", request.body["before"], any(10.0))
		g.page(request, 9, 9)
		equal(g, "second", positions(g, second), []int64{9})
		g.page(sent[1], 3, 3)
		equal(g, "named", positions(g, named), []int64{3})
		request = g.sent("sys/history")[3]
		equal(g, "before", request.body["before"], any(9.0))
		g.page(request, 0, 8)
		equal(g, "third", positions(g, third), []int64{8})
	})
}

func Test_pages_go_on_from_where_they_stood_when_one_fails(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":10`))
		first, second := g.paging(room, 1, 0), g.paging(room, 1, 0)
		g.reply(g.sent("sys/history")[0], `"status":"rejected","code":"bad-payload"`)
		failsWith[*RejectedError](g, first.failed(g))
		request := g.sent("sys/history")[1]
		equal(g, "before", request.body["before"], any(11.0))
		g.page(request, 10, 10)
		equal(g, "second", positions(g, second), []int64{10})
	})
}

func Test_pages_do_not_move_back_when_one_arrives_after_a_gap_set_the_starting_point_anew(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":10`))
		early := g.paging(room, 2, 0)
		earlyRequest := g.sent("sys/history")[0]

		// While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
		g.syncing(room)
		g.deliver(snapshotOf("e1", 300, 300, `"h":500,"after":10,"gap":true`, missed([2]int{499, 1}, [2]int{500, 2})))
		g.reply(g.sent("sys/sync")[0], resyncedReply)
		g.page(earlyRequest, 9, 9, 10)
		equal(g, "early", positions(g, early), []int64{9, 10})
		late := g.paging(room, 2, 0)
		lateRequest := g.sent("sys/history")[1]
		equal(g, "before", lateRequest.body["before"], any(499.0))
		g.page(lateRequest, 497, 497, 498)
		equal(g, "late", positions(g, late), []int64{497, 498})
	})
}

func Test_a_page_whose_context_ends_is_not_asked_for_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":9`))
		ctx, cancel := context.WithCancel(g.Context())
		first := start(func() (HistoryPage, error) { return room.History(ctx, nil) })
		second := start(func() (HistoryPage, error) { return room.History(ctx, nil) })
		cancel()
		synctest.Wait()
		failsAs(g, first.failed(g), context.Canceled)
		failsAs(g, second.failed(g), context.Canceled)
		count := len(g.sent("sys/history"))
		check(g, "each is asked for once at most", count <= 2)
		g.wait(10 * time.Second)
		equal(g, "requests", len(g.sent("sys/history")), count)
	})
}

func Test_a_thousand_pages_that_fail_at_once_end_and_one_more_is_not_taken(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":10`))
		var pages []*task[HistoryPage]
		for range 1000 {
			pages = append(pages, g.paging(room, 0, 0))
		}
		failsAs(g, g.paging(room, 0, 0).failed(g), ErrNotSent)
		client.Close()
		synctest.Wait()
		// One page is asked for at a time: only the first had been sent.
		failsWith[*OutcomeUnknownError](g, pages[0].failed(g))
		for _, page := range pages[1:] {
			failsAs(g, page.failed(g), ErrNotConnected)
		}
	})
}
