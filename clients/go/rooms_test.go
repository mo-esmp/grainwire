package grainwire

import (
	"context"
	"fmt"
	"math"
	"slices"
	"strings"
	"testing"
	"testing/synctest"
	"time"
)

// Joining rooms, following them and sending commands, against a gateway the test scripts. What needs a real server is in
// live_test.go.

// A room whose server restarted

func Test_a_late_snapshot_of_an_epoch_the_room_has_left_is_not_shown(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		g.deliver(
			changed("e1", 1, 1),
			// The room restarted on the server, and the client follows the new epoch.
			snapshotOf("e2", 0, 10),
			changed("e2", 1, 11),
			// What was still on its way from the old epoch: its snapshot, and an event the app already has.
			snapshotOf("e1", 0, 0),
			changed("e1", 1, 1),
			changed("e2", 2, 12),
		)
		equal(g, "seen", *seen, []string{"S0", "E1#1", "S10", "E11#1", "E12#2"})
		equal(g, "view", string(room.Snapshot().View), `{"value":10}`)
	})
}

func Test_a_room_returns_from_a_late_snapshot_when_the_server_answers_its_sync(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		// The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
		_, room := g.joined(Options{}, snapshotOf("e2", 4, 4))
		seen := watch(room)
		g.deliver(snapshotOf("e1", 7, 70))

		// The server answers a sync with the snapshot of e2, the epoch that is current, and says in its reply which snapshot
		// that was. The room follows e2 again.
		syncing := g.syncing(room)
		g.deliver(snapshotOf("e2", 5, 5))
		g.reply(g.sent("sys/sync")[0], resyncedReply+`,"ri":"i1","se":"e2","at":5`)
		syncing.succeeded(g)
		g.deliver(changed("e2", 6, 6))
		equal(g, "seen", *seen, []string{"S4", "S70", "S5", "E6#6"})
	})
}

func Test_C32_a_room_stays_on_its_epoch_when_the_snapshot_of_a_sync_is_lost_and_a_late_one_comes(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		g.deliver(changed("e1", 1, 1), snapshotOf("e2", 0, 10), changed("e2", 1, 11))

		// The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and the
		// reply is a snapshot of e1 that was still on its way.
		syncing := g.syncing(room)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.sent("sys/sync")[0], resyncedReply+`,"ri":"i1","se":"e2","at":3`)
		syncing.succeeded(g)

		// The room is still on e2: nothing of e1 is shown a second time.
		g.deliver(changed("e1", 1, 1))
		equal(g, "seen", *seen, []string{"S0", "E1#1", "S10", "E11#1"})
	})
}

func Test_C39_a_sync_of_an_earlier_connection_is_not_sent_on_the_next_one_and_does_not_end_the_sync_made_there(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		first := g.syncing(room)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
		g.connection().end(0)
		first.succeeded(g)
		g.wait(500 * time.Millisecond)
		g.connection().accept(acceptance{})
		g.deliver(snapshotOf("e2", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)

		second := g.syncing(room)
		sync := g.untilSent("sys/sync", 2)
		// Past the first one's time, and not past the second one's.
		g.wait(4500 * time.Millisecond)
		check(g, "the second waits", !second.isOver())
		for _, sent := range g.sent("sys/sync")[1:] {
			equal(g, "id", sent.cmd(), sync.cmd())
		}
		g.reply(sync, inSyncReply)
		second.succeeded(g)
	})
}

func Test_calls_of_sync_at_the_same_time_share_one_request(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		first, second := g.syncing(room), g.syncing(room)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
		check(g, "both wait", !first.isOver() && !second.isOver())
		g.reply(g.sent("sys/sync")[0], inSyncReply)
		first.succeeded(g)
		second.succeeded(g)
	})
}

func Test_a_room_asks_for_a_snapshot_once_a_missing_event_has_had_its_time(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		g.deliver(changed("e1", 2, 2))
		g.wait(200 * time.Millisecond)
		equal(g, "syncs", len(g.sent("sys/sync")), 0)
		g.wait(200 * time.Millisecond)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
		g.expectBody(g.sent("sys/sync")[0], `{"ri":"i1","se":"e1","seq":0}`)

		// The event comes after all.
		g.deliver(changed("e1", 1, 1))
		equal(g, "seen", *seen, []string{"S0", "E1#1", "E2#2"})
	})
}

// The end of a room

func closedNotice(reason, message string) string {
	return fmt.Sprintf(`{"t":"$closed","room":%q,"ri":"i1","d":{"reason":%q,"message":%q}}`, testRoom, reason, message)
}

func Test_a_room_keeps_its_reason_when_the_reply_to_a_request_comes_behind_the_notice(t *testing.T) {
	for _, test := range []struct{ reason, message, code string }{
		{"kicked", "bye", "not-member"}, {"closed", "done", "room-not-found"},
	} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(Options{})
			closed := watchClosed(room)
			adding := g.requesting(room, "add", nil)

			// The gateway holds a reply that says the player is out until the room's own notice has gone out ahead of it.
			g.deliver(closedNotice(test.reason, test.message))
			g.reply(g.sent("cmd/add")[0], fmt.Sprintf(`"status":"error","code":%q`, test.code))
			equal(g, "code", failsWith[*RoomError](g, adding.failed(g)).Code, test.code)
			equal(g, "closed", *closed, []ClosedInfo{{ClosedReason(test.reason), test.message}})
			equal(g, "reason", failsWith[*RoomClosedError](g, room.Send("add", nil)).Reason, ClosedReason(test.reason))
		})
	}
}

func Test_the_app_is_told_why_its_room_is_closed(t *testing.T) {
	for reason, want := range map[string]ClosedReason{
		"closed": ReasonClosed, "kicked": ReasonKicked, "removed": ReasonRemoved, "lost": ReasonLost,
		"something new": ReasonClosed,
	} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(Options{})
			closed := watchClosed(room)
			g.deliver(closedNotice(reason, "why"))
			equal(g, "closed", *closed, []ClosedInfo{{want, "why"}})
		})
	}
}

func Test_a_reply_that_says_the_player_or_the_room_is_gone_ends_the_room(t *testing.T) {
	for code, reason := range map[string]ClosedReason{
		"not-member": ReasonRemoved, "room-not-found": ReasonLost, "stale-room": ReasonLost,
	} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(Options{})
			closed := watchClosed(room)
			adding := g.requesting(room, "add", nil)
			g.reply(g.sent("cmd/add")[0], fmt.Sprintf(`"status":"error","code":%q`, code))
			failsWith[*RoomError](g, adding.failed(g))
			equal(g, "closed", *closed, []ClosedInfo{{Reason: reason}})
			equal(g, "reason", room.ClosedReason(), reason)
		})
	}
}

func Test_the_answer_to_a_sync_can_end_the_room(t *testing.T) {
	for code, reason := range map[string]ClosedReason{"not-member": ReasonRemoved, "room-not-found": ReasonLost} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(Options{})
			syncing := g.syncing(room)
			g.reply(g.sent("sys/sync")[0], fmt.Sprintf(`"status":"error","code":%q`, code))
			equal(g, "reason", room.ClosedReason(), reason)
			syncing.succeeded(g)
		})
	}
}

func Test_a_sync_the_gateway_knows_no_member_for_makes_the_room_join_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.syncing(room)
		g.reply(g.sent("sys/sync")[0], notJoinedReply)
		failsAs(g, room.Send("add", nil), ErrNotConnected)
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		equal(g, "send", room.Send("add", nil), nil)
	})
}

func Test_a_sync_is_over_at_once_while_the_room_is_not_joined(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		// The join that is on its way brings a snapshot of its own.
		g.reconnected(acceptance{})
		g.syncing(room).succeeded(g)
		equal(g, "syncs", len(g.sent("sys/sync")), 0)
	})
}

func Test_a_sync_that_one_caller_gives_up_goes_on_for_the_others(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		ctx, cancel := context.WithCancel(g.Context())
		givenUp := start(func() (struct{}, error) { return struct{}{}, room.Sync(ctx) })
		waiting := g.syncing(room)
		cancel()
		synctest.Wait()
		failsAs(g, givenUp.failed(g), context.Canceled)
		check(g, "the other one waits", !waiting.isOver())
		g.reply(g.sent("sys/sync")[0], inSyncReply)
		waiting.succeeded(g)

		// Nothing is asked for a caller who is gone already.
		failsAs(g, room.Sync(ctx), context.Canceled)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
	})
}

func Test_what_an_earlier_connection_still_brings_is_not_read(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		g.reconnected(acceptance{})
		g.connections[0].request.onMessage([]byte(changed("e1", 1, 5)))
		g.connections[0].request.onClosed(0)
		g.wait(0)
		equal(g, "seen", *seen, []string{"S0"})
		g.wait(2 * time.Second)
		equal(g, "connections", len(g.connections), 2)
	})
}

func Test_what_the_app_asks_of_a_room_that_is_closed_fails(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		start(func() (struct{}, error) { return struct{}{}, room.Leave(g.Context()) })
		count := len(g.published)
		failsWith[*RoomClosedError](g, room.Request(g.Context(), "add", nil, nil))
		failsWith[*RoomClosedError](g, room.Sync(g.Context()))
		for _, options := range []*HistoryOptions{nil, {Before: 5}} {
			_, err := room.History(g.Context(), options)
			failsWith[*RoomClosedError](g, err)
		}
		equal(g, "leaving again", room.Leave(g.Context()), nil)
		equal(g, "published", len(g.published), count)
	})
}

func Test_leaving_tells_the_server_and_ends_the_room_without_calling_its_handlers(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		seen, closed := watch(room), watchClosed(room)
		leaving := start(func() (struct{}, error) { return struct{}{}, room.Leave(g.Context()) })
		equal(g, "reason", room.ClosedReason(), ReasonLeft)
		g.joining(client, "r2", nil)
		check(g, "it waits for the server", !leaving.isOver())
		g.deliver(changed("e1", 1, 1))
		g.reply(g.sent("sys/leave")[0], `"status":"ok","code":"left"`)
		leaving.succeeded(g)
		equal(g, "seen", *seen, []string{"S0"})
		equal(g, "closed", len(*closed), 0)

		// A second time does nothing, and joining again gives a new room.
		equal(g, "leaving again", room.Leave(g.Context()), nil)
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
		check(g, "it is a new room", g.join(client) != room)
	})
}

// A join that fails

func Test_C31_a_room_is_left_again_when_the_server_accepted_the_join_and_only_the_reply_was_lost(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{RequestTimeout: time.Second}, acceptance{})
		joining := g.joining(client, "r1", nil)
		// The snapshot shows that the server has this connection in the room. The reply never comes.
		g.deliver(snapshotOf("e1", 0, 0))
		g.wait(1100 * time.Millisecond)
		failsWith[*OutcomeUnknownError](g, joining.failed(g))
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
	})
}

func Test_C31_a_room_is_left_again_when_no_snapshot_follows_the_reply(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{RequestTimeout: time.Second}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reply(g.sent("sys/join")[0], joinedReply)
		g.wait(1100 * time.Millisecond)
		failsWith[*OutcomeUnknownError](g, joining.failed(g))
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
	})
}

func Test_C36_the_cleanup_after_a_join_is_sent_again_and_not_once_the_app_has_joined_anew(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{RequestTimeout: time.Second}, acceptance{})
		failed := g.joining(client, "r1", nil)
		g.wait(1100 * time.Millisecond)
		failsWith[*OutcomeUnknownError](g, failed.failed(g))

		// No reply comes, so it is sent again.
		equal(g, "id", g.untilSent("sys/leave", 2).cmd(), g.sent("sys/leave")[0].cmd())

		// The server did the cleanup, but its replies are lost. The app joins again, and this time it works.
		seen := watch(g.join(client))

		// Another copy of the old cleanup would take the new membership with it. None is sent, and the room goes on.
		g.wait(6 * time.Second)
		g.deliver(changed("e1", 1, 1))
		equal(g, "leaves", len(g.sent("sys/leave")), 2)
		equal(g, "seen", *seen, []string{"S0", "E1#1"})
	})
}

func Test_C36_a_leave_is_not_sent_again_once_the_app_has_joined_the_room_anew(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})

		// The server let the player go, but its reply is lost. The app joins again at once.
		leaving := start(func() (struct{}, error) { return struct{}{}, room.Leave(g.Context()) })
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
		again := g.join(client)
		leaving.succeeded(g)
		seen := watch(again)
		g.wait(6 * time.Second)
		g.deliver(changed("e1", 1, 1))
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
		equal(g, "seen", *seen, []string{"S0", "E1#1"})
	})
}

func Test_there_is_nothing_to_leave_when_the_server_refused_the_join(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reply(g.sent("sys/join")[0], `"status":"rejected","code":"room-full","reason":"No seat is left."`)
		g.wait(time.Second)
		err := failsWith[*RejectedError](g, joining.failed(g))
		equal(g, "error", *err, RejectedError{"room-full", "No seat is left."})
		equal(g, "text", err.Error(), "grainwire: rejected: No seat is left. (room-full)")
		equal(g, "leaves", len(g.sent("sys/leave")), 0)
	})
}

func Test_a_join_is_refused_before_anything_is_sent_when_a_name_is_not_one_the_server_takes(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		for _, name := range [][2]string{
			{"", "r1"}, {"counter", "a/b"}, {"counter", "a\n"}, {"counter", strings.Repeat("x", 129)}, {"$user", "me"},
			{"counter", "ü"},
		} {
			_, err := client.Join(g.Context(), name[0], name[1], nil)
			check(g, name[0]+"/"+name[1], err != nil && strings.Contains(err.Error(), "must be 1 to 128 characters"))
		}
		equal(g, "published", len(g.published), 0)
	})
}

// Joining from several places

func Test_calls_for_the_same_room_share_one_join_made_with_what_the_first_gave(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		var seen []*[]string
		options := func(create bool, role string) *JoinOptions {
			return &JoinOptions{Create: create, Data: map[string]string{"role": role}, Handlers: func(room *Room) {
				seen = append(seen, observe(room))
			}}
		}
		first := g.joining(client, "r1", options(true, "white"))
		second := g.joining(client, "r1", options(false, "black"))
		equal(g, "joins", len(g.sent("sys/join")), 1)
		join := g.sent("sys/join")[0]
		g.expectBody(join, `{"create":true,"data":{"role":"white"}}`)
		g.deliver(snapshotOf("e1", 0, 0), changed("e1", 1, 1))
		g.reply(join, joinedReply)
		check(g, "it is the same room", first.succeeded(g) == second.succeeded(g))

		// The handlers were there before the first event. A room that is joined already gets those of a later call too.
		third := g.joining(client, "r1", options(false, "red"))
		check(g, "it is the same room", first.succeeded(g) == third.succeeded(g))
		equal(g, "seen by the first", *seen[0], []string{"S0", "E1#1"})
		equal(g, "seen by the second", *seen[1], []string{"S0", "E1#1"})
		equal(g, "seen by the third", *seen[2], []string{"S0"})
	})
}

func Test_a_join_that_loses_its_connection_goes_out_again_on_the_next_one(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reconnected(acceptance{})
		joins := g.sent("sys/join")
		equal(g, "joins", len(joins), 2)
		equal(g, "body", joins[1].body, joins[0].body)
		g.reply(joins[1], joinedReply)
		g.deliver(snapshotOf("e1", 0, 7))
		equal(g, "view", string(joining.succeeded(g).Snapshot().View), `{"value":7}`)
	})
}

func Test_a_join_goes_on_while_somebody_waits_for_it_and_is_given_up_when_nobody_does(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		join := func() (*task[*Room], context.CancelFunc) {
			ctx, cancel := context.WithCancel(g.Context())
			return start(func() (*Room, error) { return client.Join(ctx, "counter", "r1", nil) }), cancel
		}
		first, giveUpFirst := join()
		second, giveUpSecond := join()
		giveUpFirst()
		synctest.Wait()
		failsWith[*OutcomeUnknownError](g, first.failed(g))
		failsAs(g, first.err, context.Canceled)
		equal(g, "leaves", len(g.sent("sys/leave")), 0)
		check(g, "the second waits", !second.isOver())
		giveUpSecond()
		synctest.Wait()
		failsAs(g, second.failed(g), context.Canceled)

		// The server may have accepted it: its events must not go on coming here.
		equal(g, "leaves", len(g.sent("sys/leave")), 1)
		g.join(client)
	})
}

func Test_a_join_whose_client_is_closed_while_its_handlers_are_added_fails(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", &JoinOptions{Handlers: func(*Room) { client.Close() }})
		failsAs(g, joining.failed(g), ErrNotConnected)
		equal(g, "published", len(g.published), 0)
	})
}

func Test_a_join_whose_snapshot_is_lost_asks_for_another_one(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reply(g.sent("sys/join")[0], joinedReply)
		joinedAt := g.now()
		sync := g.untilSent("sys/sync", 1)
		wait := sync.at - joinedAt
		check(g, "after the gap wait", wait >= 250*time.Millisecond && wait <= 350*time.Millisecond)
		g.expectBody(sync, `{"seq":-1}`)
		check(g, "the join waits", !joining.isOver())
		g.deliver(snapshotOf("e1", 3, 7))
		equal(g, "view", string(joining.succeeded(g).Snapshot().View), `{"value":7}`)
	})
}

func Test_a_join_fails_when_the_room_closes_before_its_first_snapshot(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reply(g.sent("sys/join")[0], joinedReply)
		g.deliver(closedNotice("kicked", ""))
		equal(g, "reason", failsWith[*RoomClosedError](g, joining.failed(g)).Reason, ReasonKicked)
	})
}

func Test_a_join_fails_when_the_room_closes_before_the_reply(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.deliver(closedNotice("closed", ""))
		equal(g, "reason", failsWith[*RoomClosedError](g, joining.failed(g)).Reason, ReasonClosed)
	})
}

func Test_a_room_the_app_was_given_before_its_join_failed_is_closed(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		var given *Room
		joining := g.joining(client, "r1", &JoinOptions{Handlers: func(room *Room) { given = room }})
		g.reply(g.sent("sys/join")[0], noRoomReply)
		failsWith[*RoomError](g, joining.failed(g))
		equal(g, "reason", given.ClosedReason(), ReasonRemoved)
	})
}

// A command answered with "not-joined"

func Test_a_command_goes_out_again_once_the_room_it_needs_is_back(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		first := g.sent("cmd/add")[0]
		g.reply(first, notJoinedReply)
		// The join the command needs fails for a passing reason, again and again, for longer than the retry interval (3 s).
		for attempt := 2; attempt < 6; attempt++ {
			g.reply(g.untilSent("sys/join", attempt), unavailableReply)
		}
		last := g.untilSent("sys/join", 6)
		check(g, "the retry interval is over", last.at-first.at > 3*time.Second)

		// The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		check(g, "the command waits", !adding.isOver())
		joins := g.sent("sys/join")
		for i, wait := range []time.Duration{500, 1000, 2000, 4000} {
			late := joins[i+2].at - joins[i+1].at - wait*time.Millisecond
			check(g, "the wait doubles", late >= 0 && late <= 100*time.Millisecond)
		}

		// Back in the room: the command goes out again at once, under its own id.
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(last, joinedReply)
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		equal(g, "id", commands[1].cmd(), first.cmd())
		g.reply(commands[1], okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
		equal(g, "joins", len(g.sent("sys/join")), 6)
	})
}

func Test_a_command_starts_no_join_before_the_one_that_waits_for_its_next_try(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding, alsoAdding := g.requesting(room, "add", nil), g.requesting(room, "add", nil)
		g.reply(g.sent("cmd/add")[0], notJoinedReply)
		g.reply(g.untilSent("sys/join", 2), unavailableReply)

		// Another refusal, and a command made while the room waits to join again, wait for that join.
		g.reply(g.sent("cmd/add")[1], notJoinedReply)
		subtracting := g.requesting(room, "subtract", nil)
		equal(g, "joins", len(g.sent("sys/join")), 2)

		// All go out once the room is back, each once and in order.
		rejoin := g.untilSent("sys/join", 3)
		g.deliver(snapshotOf("e1", 0, 0))
		before := len(g.published)
		g.reply(rejoin, joinedReply)
		commands := g.published[before:]
		equal(g, "commands", len(commands), 3)
		check(g, "the newest is the last", strings.HasSuffix(commands[2].topic, "subtract"))
		equal(g, "the oldest is the first", commands[0].cmd(), g.sent("cmd/add")[0].cmd())
		for i, command := range commands {
			g.reply(command, okReply(fmt.Sprint(i)))
		}
		equal(g, "results", []int{adding.succeeded(g), alsoAdding.succeeded(g), subtracting.succeeded(g)}, []int{0, 1, 2})
	})
}

// Joining again

func Test_a_rejoin_that_the_room_refuses_ends_it_and_is_not_tried_again(t *testing.T) {
	for answer, want := range map[string]ClosedInfo{
		`"status":"rejected","code":"bad-payload","reason":"unreadable"`: {ReasonRemoved, "unreadable"},
		`"status":"error","code":"not-member"`:                           {ReasonRemoved, ""},
		noRoomReply:                                                      {ReasonLost, ""},
	} {
		scripted(t, func(g *scriptedGateway) {
			_, room := g.joined(Options{})
			closed := watchClosed(room)
			g.reconnected(acceptance{})
			g.reply(g.untilSent("sys/join", 2), answer)
			equal(g, "closed", *closed, []ClosedInfo{want})
			g.wait(time.Minute)
			equal(g, "joins", len(g.sent("sys/join")), 2)
		})
	}
}

func Test_a_rejoin_is_tried_less_and_less_often_while_the_room_cannot_be_reached(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.reconnected(acceptance{})
		for attempt := 2; attempt < 10; attempt++ {
			g.reply(g.untilSent("sys/join", attempt), unavailableReply)
		}
		equal(g, "reason", room.ClosedReason(), ClosedReason(""))
		var waits []int
		joins := g.sent("sys/join")
		for i := 2; i < len(joins); i++ {
			waits = append(waits, int((joins[i].at-joins[i-1].at)/(100*time.Millisecond))*100)
		}
		equal(g, "waits", waits, []int{500, 1000, 2000, 4000, 8000, 15000, 15000})

		// It starts with the shortest wait again once one has worked.
		g.reply(g.untilSent("sys/join", 10), joinedReply)
		g.reconnected(acceptance{})
		failed := g.untilSent("sys/join", 11)
		g.reply(failed, unavailableReply)
		wait := g.untilSent("sys/join", 12).at - failed.at
		check(g, "the wait is short again", wait >= 500*time.Millisecond && wait <= 600*time.Millisecond)
	})
}

func Test_a_rejoin_without_an_answer_is_made_anew(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.reconnected(acceptance{})
		unanswered := g.untilSent("sys/join", 2)
		g.wait(16 * time.Second)
		joins := g.sent("sys/join")
		last := joins[len(joins)-1]
		check(g, "it has an id of its own", last.cmd() != unanswered.cmd())
		g.reply(last, joinedReply)
		equal(g, "send", room.Send("add", nil), nil)
	})
}

func Test_a_rejoin_sends_the_data_of_the_join_as_it_was_then(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		data := map[string]string{"role": "white"}
		joining := g.joining(client, "r1", &JoinOptions{Data: data})
		data["role"] = "black"
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.sent("sys/join")[0], joinedReply)
		joining.succeeded(g)
		g.reconnected(acceptance{})
		g.expectBody(g.untilSent("sys/join", 2), `{"create":false,"data":{"role":"white"}}`)
	})
}

// A command sent without waiting for its reply

func Test_C37_a_send_fails_in_the_moment_the_client_is_connected_again_and_works_once_the_room_is(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		var failed []error
		client.OnStateChange(func(state ClientState) {
			if state == Connected {
				failed = append(failed, room.Send("add", nil))
			}
		})
		g.reconnected(acceptance{})
		equal(g, "sends", failed, []error{ErrNotConnected})

		// The snapshot of the join comes before its reply: a handler that is given it can send.
		rejoin := g.untilSent("sys/join", 2)
		room.OnSnapshot(func(s Snapshot) {
			if valueOf(s.View) == 1 {
				equal(g, "send", room.Send("add", nil), nil)
			}
		})
		g.deliver(snapshotOf("e1", 1, 1))
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		g.expectBody(g.sent("cmd/add")[0], `{"ri":"i1","noreply":true}`)
		g.reply(rejoin, joinedReply)
		equal(g, "send", room.Send("add", nil), nil)
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		check(g, "each has an id of its own", commands[0].cmd() != commands[1].cmd())
		equal(g, "patience", commands[1].patience, time.Duration(0))
	})
}

func Test_C37_a_send_fails_while_the_room_could_not_be_joined_again_yet(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		g.reconnected(acceptance{})
		g.reply(g.untilSent("sys/join", 2), unavailableReply)
		g.wait(100 * time.Millisecond)
		equal(g, "state", client.State(), Connected)
		failsAs(g, room.Send("add", nil), ErrNotConnected)
		g.reply(g.untilSent("sys/join", 3), joinedReply)
		equal(g, "send", room.Send("add", nil), nil)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
	})
}

// A command that waits for its reply across a reconnect

func Test_C29_a_command_goes_out_again_once_its_room_is_joined_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", map[string]int{"amount": 5})
		g.reconnected(acceptance{})
		rejoin := g.untilSent("sys/join", 2)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(rejoin, joinedReply)
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		equal(g, "body", commands[1].body, commands[0].body)
		g.reply(commands[1], okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_C30_a_command_waits_for_a_room_that_could_not_be_joined_again_yet(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{RequestTimeout: 5 * time.Second})
		adding := g.requesting(room, "add", nil)
		first := g.sent("cmd/add")[0]

		// The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
		g.reconnected(acceptance{})
		g.reply(g.untilSent("sys/join", 2), unavailableReply)
		g.reply(g.untilSent("sys/join", 3), unavailableReply)

		// A command made now would only be answered with "not-joined": it waits too. The first has no time left.
		g.wait(500 * time.Millisecond)
		late := g.requesting(room, "add", nil)
		rejoin := g.untilSent("sys/join", 5)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
		check(g, "the late one waits", !late.isOver())
		equal(g, "commands", len(g.sent("cmd/add")), 1)

		// It goes out once, as soon as the room is back. The one whose time was up does not.
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(rejoin, joinedReply)
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		check(g, "it is the late one", commands[1].cmd() != first.cmd())
		g.reply(commands[1], okReply("5"))
		equal(g, "result", late.succeeded(g), 5)
	})
}

func Test_a_command_fails_when_the_room_it_waits_for_turns_out_to_be_gone(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.reconnected(acceptance{})
		g.reply(g.untilSent("sys/join", 2), unavailableReply)
		adding := g.requesting(room, "add", nil)
		g.reply(g.untilSent("sys/join", 3), noRoomReply)
		failsWith[*RoomClosedError](g, adding.failed(g))
		g.wait(20 * time.Second)
		equal(g, "commands", len(g.sent("cmd/add")), 0)
	})
}

func Test_a_handler_of_the_snapshot_that_shows_the_room_is_joined_again_can_wait_for_a_request(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.reconnected(acceptance{})
		rejoin := g.untilSent("sys/join", 2)
		var results []int
		room.OnSnapshot(func(s Snapshot) {
			if valueOf(s.View) == 1 {
				var result int
				equal(g, "request", room.Request(g.Context(), "add", nil, &result), nil)
				results = append(results, result)
			}
		})
		g.deliver(snapshotOf("e1", 1, 1))
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		g.reply(rejoin, joinedReply)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		g.reply(g.sent("cmd/add")[0], okReply("5"))
		equal(g, "results", results, []int{5})
	})
}

func Test_C30_a_command_does_not_wait_for_the_other_rooms_of_the_client(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		joining := g.joining(client, "r2", nil)
		g.deliver(snapshotOf("e1", 0, 0, `"room":"counter/r2"`))
		g.reply(g.sent("sys/join")[1], joinedReply)
		other := joining.succeeded(g)
		equal(g, "key", other.String()+" "+other.Type()+" "+other.ID(), "counter/r2 counter r2")
		adding := g.requesting(room, "add", nil)
		g.reconnected(acceptance{})
		g.untilSent("sys/join", 4)

		// The other room does not answer. This one is back, and its command goes out, once.
		rejoins := map[string]published{}
		for _, join := range g.sent("sys/join")[2:] {
			rejoins[join.room()] = join
		}
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(rejoins[testRoom], joinedReply)
		equal(g, "commands", len(g.sent("cmd/add")), 2)
		g.reply(rejoins[other.String()], joinedReply)
		equal(g, "commands", len(g.sent("cmd/add")), 2)
		g.reply(g.sent("cmd/add")[1], okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_a_command_of_a_room_that_has_closed_goes_out_again_so_that_its_reply_can_still_arrive(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.deliver(closedNotice("closed", ""))
		check(g, "it waits", !adding.isOver())
		g.reconnected(acceptance{})
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		g.reply(commands[1], okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
		equal(g, "joins", len(g.sent("sys/join")), 1)
	})
}

func Test_a_command_goes_out_again_when_the_server_could_not_reach_the_room(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		first := g.sent("cmd/add")[0]
		g.reply(first, unavailableReply)
		second := g.untilSent("cmd/add", 2)
		equal(g, "id", second.cmd(), first.cmd())
		wait := second.at - first.at
		check(g, "after the retry interval", wait >= 3*time.Second && wait <= 3100*time.Millisecond)
		g.reply(second, okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_C35_a_command_is_not_sent_again_when_its_time_ran_out_while_the_computer_slept(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.wait(time.Second)
		g.connection().end(0)
		// The timers stand still meanwhile. The one for the reconnect is the first to go on.
		g.sleep(11 * time.Minute)
		g.wait(500 * time.Millisecond)
		g.connection().accept(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
		g.wait(20 * time.Second)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
	})
}

func Test_each_command_without_a_reply_is_sent_again_every_3_seconds_until_its_time_is_up(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		started := g.now()
		first := g.requesting(room, "one", nil)
		g.wait(time.Second)
		second := g.requesting(room, "two", nil)
		g.wait(20 * time.Second)
		for i, name := range []string{"cmd/one", "cmd/two"} {
			var times []time.Duration
			for _, sent := range g.sent(name) {
				times = append(times, (sent.at-started-time.Duration(i)*time.Second).Round(time.Second)/time.Second)
				equal(g, "id", sent.cmd(), g.sent(name)[0].cmd())
				// One that waits for the network does so no longer than the caller.
				equal(g, "the last moment", sent.at+sent.patience, g.sent(name)[0].at+15*time.Second)
			}
			equal(g, name, times, []time.Duration{0, 3, 6, 9, 12})
		}
		err := failsWith[*OutcomeUnknownError](g, first.failed(g))
		equal(g, "id", err.CommandID, g.sent("cmd/one")[0].cmd())
		failsWith[*OutcomeUnknownError](g, second.failed(g))
	})
}

func Test_a_command_reports_an_unknown_outcome_at_its_deadline_without_a_connection_too(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.wait(500 * time.Millisecond)
		g.connection().end(0)
		g.wait(14 * time.Second)
		check(g, "it waits", !adding.isOver())
		g.wait(time.Second)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
	})
}

func Test_a_caller_whose_context_ends_waits_no_longer_and_the_command_is_not_sent_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		ctx, cancel := context.WithTimeout(g.Context(), time.Second)
		defer cancel()
		err := room.Request(ctx, "add", nil, nil)
		failsAs(g, err, context.DeadlineExceeded)
		equal(g, "id", failsWith[*OutcomeUnknownError](g, err).CommandID, g.sent("cmd/add")[0].cmd())
		g.wait(20 * time.Second)
		equal(g, "commands", len(g.sent("cmd/add")), 1)

		// With a context that is over already, nothing is sent.
		count := len(g.published)
		failsAs(g, room.Request(ctx, "add", nil, nil), context.DeadlineExceeded)
		_, err = room.History(ctx, nil)
		failsAs(g, err, context.DeadlineExceeded)
		equal(g, "published", len(g.published), count)
	})
}

// What the app sends

func Test_a_command_the_server_would_not_take_or_json_has_no_form_for_is_not_sent(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		count := len(g.published)
		for _, name := range []string{"", "a/b", "ü", strings.Repeat("a", 129)} {
			check(g, "a request named "+name, room.Request(g.Context(), name, nil, nil) != nil)
			check(g, "a send named "+name, room.Send(name, nil) != nil)
		}
		check(g, "a request with a channel", room.Request(g.Context(), "add", make(chan int), nil) != nil)
		check(g, "a send with NaN", room.Send("add", math.NaN()) != nil)
		for _, options := range []JoinOptions{{Settings: math.NaN()}, {Data: math.NaN()}} {
			_, err := client.Join(g.Context(), "counter", "r2", &options)
			check(g, "a join with NaN", err != nil)
		}
		equal(g, "published", len(g.published), count)
	})
}

func Test_a_result_is_read_into_what_the_app_gives(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		answers := []string{okReply("null"), `"status":"ok"`, okReply(`"text"`), okReply("7")}
		for i, answer := range answers {
			result := 3
			adding := start(func() (int, error) {
				err := room.Request(g.Context(), "add", nil, &result)
				return result, err
			})
			g.reply(g.sent("cmd/add")[i], answer)
			switch i {
			case 2:
				check(g, "the error says it was done", strings.Contains(adding.failed(g).Error(), "add was done"))
			case 3:
				equal(g, "a number", adding.succeeded(g), 7)
			default:
				equal(g, "no result", adding.succeeded(g), 3)
			}
		}
	})
}

func Test_a_command_is_not_sent_when_1000_requests_are_waiting_already(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		var waiting []*task[int]
		for range 1000 {
			waiting = append(waiting, g.requesting(room, "add", nil))
		}
		failsAs(g, g.requesting(room, "add", nil).failed(g), ErrNotSent)
		g.reply(g.sent("cmd/add")[0], okReply("1"))
		isDone := func(t *task[int]) bool { return t.isOver() }
		check(g, "one is over", slices.ContainsFunc(waiting, isDone))
		g.requesting(room, "last", nil)
		equal(g, "commands", len(g.sent("cmd/last")), 1)
	})
}

func Test_a_command_is_not_sent_when_1000_messages_wait_for_the_network_already(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		waiting := g.requesting(room, "add", nil)
		g.connection().end(0)
		g.wait(500 * time.Millisecond)
		g.unsent = 1999
		g.connection().accept(acceptance{})

		// The client's own messages have 1,000 places more: the room is joined again.
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		g.unsent = 1000
		failsAs(g, room.Send("add", nil), ErrNotSent)
		failsAs(g, g.requesting(room, "add", nil).failed(g), ErrNotSent)

		// One that may have arrived already keeps waiting, and goes out when there is room again.
		check(g, "it waits", !waiting.isOver())
		g.unsent = 0
		equal(g, "id", g.untilSent("cmd/add", 2).cmd(), g.sent("cmd/add")[0].cmd())
	})
}

// What arrives

func Test_a_message_that_cannot_be_read_is_dropped_and_the_next_one_is_not(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		event := changed("e1", 1, 1)
		for _, payload := range []string{
			"", "{", "\xff\xfe", strings.Repeat("[", 100_000), "null", "[]", "1", `{"t":"changed"}`,
			`{"t":"changed","room":"counter/r1"}`, `{"t":1,"room":"counter/r1"}`,
			`{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":3}`,
			strings.Replace(event, `"seq":1`, `"seq":true`, 1),
			strings.Replace(event, `"seq":1`, `"seq":"1"`, 1),
			strings.Replace(event, "r1", "other", 1),
			changed("e1", 1, 1, `"t":"$presence","d":null`),
		} {
			g.connection().request.onMessage([]byte(payload))
		}

		// The presence event names no player: it is not shown, and the stream goes on behind it.
		g.deliver(changed("e1", 2, 2))
		equal(g, "seen", *seen, []string{"S0", "E2#2"})
	})
}

func Test_members_follow_presence_and_its_handlers_are_told(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		var seen []Member
		room.OnPresence(func(member Member) { seen = append(seen, member) })
		var want []Member
		presence := func(seq int, data string) string { return changed("e1", seq, 0, `"t":"$presence","d":`+data) }
		for i, status := range []PresenceStatus{StatusOnline, StatusReconnecting, StatusOnline, StatusLeft} {
			g.deliver(presence(i+1, fmt.Sprintf(`{"player":"bob","status":%q,"role":"black"}`, status)))
			bob := Member{"bob", "black", status}
			want = append(want, bob)
			members := []Member{bob}
			if status == StatusLeft {
				members = members[:0]
			}
			equal(g, "members", room.Members(), members)
		}
		equal(g, "seen", seen, want)
		equal(g, "you", room.You(), Member{Player: "alice", Status: StatusOnline})

		// The player's own part follows too.
		g.deliver(presence(5, `{"player":"alice","role":"owner"}`))
		equal(g, "you", room.You(), Member{"alice", "owner", StatusOnline})

		// A snapshot has them as they are.
		g.deliver(snapshotOf("e1", 6, 0,
			`"members":[{"player":"alice"},{},7,{"player":"eve","status":"reconnecting","role":"white"}]`))
		equal(g, "members", room.Members(),
			[]Member{{Player: "alice", Status: StatusOnline}, {"eve", "white", StatusReconnecting}})
		equal(g, "you", room.You(), Member{Player: "alice", Status: StatusOnline})

		// The others stay as they are when one of them changes.
		g.deliver(presence(7, `{"player":"alice","status":"reconnecting"}`))
		equal(g, "members", room.Members(),
			[]Member{{"eve", "white", StatusReconnecting}, {Player: "alice", Status: StatusReconnecting}})
	})
}

func Test_C43_no_more_members_are_kept_than_a_snapshot_could_list(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{MaxIncomingMessageBytes: 4096})
		told := 0
		room.OnPresence(func(Member) { told++ })
		member := func(number int, status PresenceStatus) string {
			return fmt.Sprintf(`{"player":"p%02d%s","status":%q,"role":"abcdefgh"}`, number, strings.Repeat("x", 97), status)
		}
		seq := 0
		present := func(number int, status PresenceStatus) {
			seq++
			g.deliver(changed("e1", seq, 0, `"t":"$presence","d":`+member(number, status)))
		}
		names := func() []string {
			var names []string
			for _, member := range room.Members() {
				names = append(names, member.Player[:3])
			}
			return names
		}
		numbered := func(first, last int) []string {
			var names []string
			for number := first; number <= last; number++ {
				names = append(names, fmt.Sprintf("p%02d", number))
			}
			return names
		}

		// Each takes 128 bytes at least, so 32 of them fill a message.
		for number := range 40 {
			present(number, StatusOnline)
		}
		equal(g, "told", told, 40)
		equal(g, "members", names(), numbered(0, 31))

		// One that is there changes, one leaves, and another one takes the place.
		present(5, StatusReconnecting)
		present(0, StatusLeft)
		present(50, StatusOnline)
		present(51, StatusOnline)
		equal(g, "told", told, 44)
		equal(g, "members", len(names()), 32)
		equal(g, "the last ones", names()[30:], []string{"p05", "p50"})

		// A snapshot counts anew.
		seq = 50
		g.deliver(snapshotOf("e1", seq, 0, `"members":[`+member(1, StatusOnline)+`]`))
		for number := 2; number < 40; number++ {
			present(number, StatusOnline)
		}
		equal(g, "members", names(), numbered(1, 32))
	})
}

func Test_events_that_wait_for_a_missing_one_are_limited_by_their_size_too(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{MaxIncomingMessageBytes: 4096})
		seen := watch(room)

		// 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
		want := []string{"S0", "E1#1", "S2"}
		for seq := 2; seq <= 18; seq++ {
			g.deliver(sized(changed("e1", seq, seq), 4000))
			if seq > 2 {
				want = append(want, fmt.Sprintf("E%d#%d", seq, seq))
			}
		}
		g.deliver(changed("e1", 1, 1))
		sync := g.untilSent("sys/sync", 1)
		equal(g, "seq", sync.body["seq"], any(1.0))
		g.deliver(snapshotOf("e1", 2, 2))
		g.reply(sync, resyncedReply)
		equal(g, "seen", *seen, want)
	})
}

// Handlers

func Test_a_handler_is_not_called_any_more_once_it_is_removed_even_for_what_waits(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		calls := 0
		var removes []func()
		once := func() {
			calls++
			for _, remove := range removes {
				remove()
			}
		}
		removes = []func(){
			room.On("changed", func(Event) { once() }),
			room.OnAny(func(Event) { once() }),
			room.OnPresence(func(Member) { once() }),
			room.OnClosed(func(ClosedInfo) { once() }),
			client.OnStateChange(func(ClientState) { once() }),
		}
		g.deliver(changed("e1", 1, 1), changed("e1", 2, 2), changed("e1", 3, 0, `"t":"$presence","d":{"player":"bob"}`),
			closedNotice("closed", ""))
		client.Close()
		synctest.Wait()
		equal(g, "calls", calls, 1)
	})
}

func Test_handlers_are_called_one_at_a_time_and_in_order(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		var seen []string
		room.On("changed", func(e Event) {
			seen = append(seen, fmt.Sprint("start ", valueOf(e.Data)))
			time.Sleep(10 * time.Millisecond)
			seen = append(seen, fmt.Sprint("end ", valueOf(e.Data)))
		})
		room.OnAny(func(e Event) { seen = append(seen, fmt.Sprintf("%s %d", e.Name, e.Seq)) })
		g.deliver(changed("e1", 1, 1), changed("e1", 2, 2))
		g.wait(100 * time.Millisecond)
		equal(g, "seen", seen, []string{"start 1", "end 1", "changed 1", "start 2", "end 2", "changed 2"})
	})
}

func Test_a_handler_may_close_the_client(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		room.On("changed", func(Event) { client.Close() })
		g.deliver(changed("e1", 1, 1))
		equal(g, "state", client.State(), Disconnected)
	})
}

func Test_the_data_of_an_event_is_read_into_what_the_app_gives(t *testing.T) {
	data := struct{ Value int }{3}
	equal(t, "decode", Event{Data: []byte(`{"value":7}`)}.Decode(&data), nil)
	equal(t, "value", data.Value, 7)
	equal(t, "decode without data", Event{}.Decode(&data), nil)
	equal(t, "decode without a view", Snapshot{}.Decode(&data), nil)
	equal(t, "value", data.Value, 7)
	check(t, "another type is an error", Snapshot{View: []byte("[]")}.Decode(&data) != nil)
}
