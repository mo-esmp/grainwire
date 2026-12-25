package grainwire

import (
	"context"
	"fmt"
	"testing"
	"testing/synctest"
	"time"
)

// A client that is paused, and a computer that slept, against a gateway the test scripts.

func Test_pause_closes_the_connection_stops_every_timer_and_tells_the_app(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		var states []ClientState
		client.OnStateChange(func(state ClientState) { states = append(states, state) })
		client.Pause()
		synctest.Wait()
		check(g, "the client closed the connection", g.connection().isClosed)
		equal(g, "states", states, []ClientState{Paused})
		check(g, "no timer is left", client.core.wakeTimer == nil && client.core.reconnectTimer == nil)
		g.wait(time.Hour)
		equal(g, "connections", len(g.connections), 1)
		client.Pause()
		synctest.Wait()
		equal(g, "states", len(states), 1)
	})
}

func Test_a_paused_client_fails_new_requests_and_keeps_the_ones_that_wait(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		adding := g.requesting(room, "add", map[string]int{"amount": 1})
		client.Pause()
		failsAs(g, g.requesting(room, "add", nil).failed(g), ErrNotConnected)
		failsAs(g, g.joining(client, "r2", nil).failed(g), ErrNotConnected)
		g.wait(2 * time.Second)
		check(g, "the first waits", !adding.isOver())

		// It goes out again under its own id once the room is back.
		client.Resume()
		synctest.Wait()
		g.connection().accept(acceptance{})
		rejoin := g.untilSent("sys/join", 2)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(rejoin, joinedReply)
		commands := g.sent("cmd/add")
		equal(g, "commands", len(commands), 2)
		equal(g, "id", commands[1].cmd(), commands[0].cmd())
		g.reply(commands[1], okReply("1"))
		equal(g, "result", adding.succeeded(g), 1)
	})
}

func Test_pause_stops_an_attempt_to_reconnect(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		g.connection().end(0)
		client.Pause()
		g.wait(time.Minute)
		equal(g, "connections", len(g.connections), 1)
		client.Resume()
		synctest.Wait()
		equal(g, "connections", len(g.connections), 2)
		g.wait(100 * time.Millisecond)
		client.Pause()
		check(g, "the client closed the connection", g.connection().isClosed)
		g.wait(time.Minute)
		equal(g, "connections", len(g.connections), 2)
		equal(g, "state", client.State(), Paused)
	})
}

func Test_resume_connects_at_once_with_a_new_token_and_the_rooms_catch_up(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		tokens := 0
		client, room := g.joined(Options{Token: func(context.Context) (string, error) {
			tokens++
			return fmt.Sprint("t", tokens), nil
		}})
		seen := watch(room)
		client.Pause()
		g.wait(20 * time.Second)
		client.Resume()
		equal(g, "state", client.State(), Reconnecting)
		synctest.Wait()
		g.connection().accept(acceptance{})
		equal(g, "token", *g.connection().password, "t2")
		rejoin := g.untilSent("sys/join", 2)
		g.deliver(snapshotOf("e1", 7, 7))
		g.reply(rejoin, joinedReply)
		g.deliver(changed("e1", 8, 8))
		equal(g, "seen", *seen, []string{"S0", "S7", "E8#8"})
	})
}

func Test_C35_a_request_whose_time_ran_out_during_a_pause_is_never_sent_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		client.Pause()
		g.wait(time.Minute)
		check(g, "it waits", !adding.isOver())
		client.Resume()
		synctest.Wait()
		failsWith[*OutcomeUnknownError](g, adding.failed(g))

		// The room is joined again before any timer runs. By now the server may have forgotten the command's id: sent again,
		// the command could run twice.
		g.connection().accept(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		g.wait(20 * time.Second)
		equal(g, "commands", len(g.sent("cmd/add")), 1)
	})
}

func Test_C35_the_longest_wait_an_app_can_ask_for_ends_before_the_server_forgets_the_command(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, room := g.joined(Options{RequestTimeout: 5 * time.Minute})
		adding := g.requesting(room, "add", nil)
		client.Pause()
		g.wait(11 * time.Minute)
		client.Resume()
		synctest.Wait()
		g.connection().accept(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		g.wait(20 * time.Second)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
		equal(g, "commands", len(g.sent("cmd/add")), 1)
	})
}

func Test_resume_does_not_wait_for_the_back_off(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		g.connection().end(0)
		client.Resume()
		synctest.Wait()
		equal(g, "connections", len(g.connections), 2)

		// Called again while that attempt is young, it leaves it alone; an attempt that hangs is given up for a new one.
		client.Resume()
		synctest.Wait()
		equal(g, "connections", len(g.connections), 2)
		hanging := g.connection()
		g.wait(3 * time.Second)
		client.Resume()
		synctest.Wait()
		check(g, "the client closed the one that hangs", hanging.isClosed)
		equal(g, "connections", len(g.connections), 3)
		g.connection().accept(acceptance{})
		equal(g, "state", client.State(), Connected)
	})
}

func Test_resume_goes_on_with_the_back_off_when_it_cannot_connect(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		client.Pause()
		client.Resume()
		synctest.Wait()
		g.connection().refuse(0)
		g.wait(500 * time.Millisecond)
		equal(g, "connections", len(g.connections), 3)
		equal(g, "state", client.State(), Reconnecting)
	})
}

func Test_resume_checks_a_connection_that_is_there_and_keeps_it_when_the_server_answers(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		client.Resume()
		synctest.Wait()
		equal(g, "probes", g.connection().probes, 1)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
		g.reply(g.sent("sys/sync")[0], inSyncReply)
		g.wait(10 * time.Second)
		equal(g, "connections", len(g.connections), 1)
		equal(g, "state", client.State(), Connected)
	})
}

func Test_resume_replaces_a_connection_on_which_no_answer_comes_within_3_seconds(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		var states []ClientState
		client.OnStateChange(func(state ClientState) { states = append(states, state) })
		g.answersProbes = false
		dead := g.connection()
		client.Resume()
		client.Resume()
		g.wait(2900 * time.Millisecond)
		equal(g, "probes", dead.probes, 1)
		equal(g, "connections", len(g.connections), 1)
		g.wait(100 * time.Millisecond)
		check(g, "the client closed the dead one", dead.isClosed)
		equal(g, "connections", len(g.connections), 2)
		g.connection().accept(acceptance{})
		g.untilSent("sys/join", 2)
		equal(g, "states", states, []ClientState{Reconnecting, Connected})
	})
}

func Test_a_check_ends_with_its_connection_and_leaves_the_next_one_alone(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		g.answersProbes = false
		client.Resume()
		g.reconnected(acceptance{})
		g.wait(10 * time.Second)
		equal(g, "connections", len(g.connections), 2)
		equal(g, "state", client.State(), Connected)
	})
}

func Test_resume_starts_the_back_off_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		g.connection().end(0)
		for _, wait := range []time.Duration{500, 1000, 2000} {
			g.wait(wait * time.Millisecond)
			g.connection().refuse(0)
		}
		client.Resume()
		synctest.Wait()
		g.connection().refuse(0)
		made := len(g.connections)
		g.wait(500 * time.Millisecond)
		equal(g, "connections", len(g.connections), made+1)
	})
}

func Test_pause_and_resume_do_nothing_on_a_closed_client(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, _ := g.joined(Options{})
		client.Close()
		client.Resume()
		client.Pause()
		g.wait(time.Minute)
		equal(g, "state", client.State(), Disconnected)
		equal(g, "connections", len(g.connections), 1)
	})
}

func Test_a_timer_that_comes_late_makes_the_client_check_the_connection(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.joined(Options{})
		g.answersProbes = false
		g.wait(time.Second)
		g.sleep(10 * time.Minute)
		equal(g, "probes", g.connections[0].probes, 0)
		g.wait(2500 * time.Millisecond)
		equal(g, "probes", g.connections[0].probes, 1)
		g.wait(3 * time.Second)
		equal(g, "connections", len(g.connections), 2)
	})
}

func Test_the_connection_is_checked_as_soon_as_the_app_does_something_after_a_long_sleep(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		g.wait(time.Second)
		g.sleep(10 * time.Minute)
		g.requesting(room, "add", nil)
		g.wait(10 * time.Millisecond)
		equal(g, "probes", g.connection().probes, 1)
		equal(g, "syncs", len(g.sent("sys/sync")), 1)
	})
}

func Test_a_short_sleep_makes_no_check(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.joined(Options{})
		g.wait(time.Second)
		g.sleep(3 * time.Second)
		g.wait(20 * time.Second)
		equal(g, "probes", g.connection().probes, 0)
	})
}

func Test_a_quiet_client_wakes_once_per_sync_interval_for_all_of_its_rooms(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client := g.connected(Options{}, acceptance{})
		for i := range 20 {
			joining := g.joining(client, fmt.Sprint("q", i), nil)
			g.deliver(snapshotOf("e1", 0, 0, fmt.Sprintf(`"room":"counter/q%d"`, i)))
			g.reply(g.untilSent("sys/join", i+1), joinedReply)
			joining.succeeded(g)
			g.wait(3 * time.Millisecond)
		}

		wakes := map[time.Duration]bool{}
		answered := 0
		for range 600 {
			g.wait(100 * time.Millisecond)
			for _, sync := range g.sent("sys/sync")[answered:] {
				answered++
				wakes[sync.at] = true
				check(g, "it asks for no snapshot", sync.body["seq"] == 0.0)
				g.reply(sync, inSyncReply)
			}
		}
		check(g, "every room is checked every 15 s", answered >= 60 && answered <= 80)
		check(g, "at nearly the same moments", len(wakes) <= 8)
	})
}

func Test_a_client_with_a_command_that_cannot_be_sent_does_not_wake_over_and_over(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{ReconnectDelay: 9 * time.Second, SyncInterval: time.Hour})
		adding := g.requesting(room, "add", nil)
		g.connection().end(0)
		g.wait(5 * time.Second)
		looks := g.looks.Load()
		g.wait(4 * time.Second)
		check(g, "not without a connection", g.looks.Load()-looks < 10)

		// Nor with one, while its room is not joined again.
		g.connection().accept(acceptance{})
		g.wait(3500 * time.Millisecond)
		looks = g.looks.Load()
		g.wait(2 * time.Second)
		check(g, "not without its room", g.looks.Load()-looks < 10)
		check(g, "it waits", !adding.isOver())
	})
}

// The clock

func Test_the_clock_goes_on_in_a_sleep_and_never_goes_back(t *testing.T) {
	var now clockReading
	clock := newClock(func() clockReading { return now })
	for _, step := range []struct {
		what                  string
		monotonic, wall, want time.Duration
	}{
		{"a second", time.Second, time.Second, time.Second},
		{"a sleep of 10 minutes", time.Second, 10*time.Minute + time.Second, 10*time.Minute + 2*time.Second},
		{"a moment", 0, 0, 10*time.Minute + 2*time.Second},
		{"setting the wall clock back", time.Second, -5 * time.Minute, 10*time.Minute + 3*time.Second},
		{"a small correction of the wall clock", time.Second, 5 * time.Second, 10*time.Minute + 4*time.Second},
		{"a minute in which the wall clock was set back", time.Minute, 0, 11*time.Minute + 4*time.Second},
	} {
		now.monotonic += step.monotonic
		now.wall = now.wall.Add(step.wall)
		equal(t, "after "+step.what, clock(), step.want)
	}
}

func Test_the_clock_of_the_system_goes_on(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		clock := newClock(systemClock())
		time.Sleep(3 * time.Second)
		equal(t, "after 3 seconds", clock(), 3*time.Second)
	})
}
