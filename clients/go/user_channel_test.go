package grainwire

import (
	"context"
	"fmt"
	"strings"
	"testing"
	"testing/synctest"
	"time"
)

// The user channel, against a gateway the test scripts.

const channelKey = "$user/me"

func channelSnapshot(ri, se string, h int, extra ...string) string {
	return fmt.Sprintf(`{"t":"$snapshot","room":%q,"ri":%q,"se":%q,"at":0,"h":%d,"d":null,"members":[],`+
		`"you":{"player":"alice","status":"online"}%s}`, channelKey, ri, se, h, more(extra))
}

// firstOfChannel is the snapshot of a channel in which nothing was kept yet.
var firstOfChannel = channelSnapshot("i1", "e1", 0)

func invite(ri, se string, seq, h int, game string) string {
	return fmt.Sprintf(`{"t":"invite","room":%q,"ri":%q,"se":%q,"seq":%d,"h":%d,"d":{"game":%q}}`,
		channelKey, ri, se, seq, h, game)
}

// invites is what a snapshot says of missed ones: the games "g1" for position 1 and so on.
func invites(after int, positions ...int) string {
	entries := make([]string, len(positions))
	for i, h := range positions {
		entries[i] = fmt.Sprintf(`{"t":"invite","h":%d,"d":{"game":"g%d"}}`, h, h)
	}
	return fmt.Sprintf(`"after":%d,"missed":[%s]`, after, strings.Join(entries, ","))
}

// watchChannel records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S!"
// a snapshot that tells of a gap.
func watchChannel(user *UserChannel) *[]string {
	seen := new([]string)
	user.OnSnapshot(func(s Snapshot) {
		if s.HistoryGap {
			*seen = append(*seen, "S!")
		} else {
			*seen = append(*seen, "S")
		}
	})
	user.On("invite", func(e Event) {
		var data struct{ Game string }
		if err := e.Decode(&data); err != nil {
			panic(err)
		}
		if e.Replayed {
			*seen = append(*seen, data.Game+"r")
		} else {
			*seen = append(*seen, fmt.Sprintf("%s#%d", data.Game, e.Seq))
		}
	})
	return seen
}

// answerJoin waits for this join of the channel and answers it with a snapshot and a reply.
func (g *scriptedGateway) answerJoin(count int, first string) published {
	g.Helper()
	join := g.untilSent("me/sys/join", count)
	g.deliver(first)
	g.reply(join, joinedReply)
	return join
}

// offered returns a client whose gateway offers the channel, with its first join answered.
func (g *scriptedGateway) offered() (*Client, *UserChannel) {
	g.Helper()
	connecting := g.connecting(g.Context(), Options{})
	g.connection().accept(acceptance{userChannel: true})
	g.answerJoin(1, firstOfChannel)
	client := connecting.succeeded(g)
	if client.User() == nil {
		g.Fatal("the client has no user channel")
	}
	return client, client.User()
}

func (g *scriptedGateway) pagingChannel(user *UserChannel, options *HistoryOptions) *task[HistoryPage] {
	return start(func() (HistoryPage, error) { return user.History(g.Context(), options) })
}

func Test_the_channel_is_not_there_when_the_gateway_offers_none(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		var given []*UserChannel
		client := g.connected(Options{UserChannel: func(user *UserChannel) { given = append(given, user) }}, acceptance{})
		equal(g, "given", len(given), 1)
		check(g, "the client has none", client.User() == nil)
		g.wait(500 * time.Millisecond)
		equal(g, "published", len(g.published), 0)
	})
}

func Test_C38_a_page_of_its_history_fails_at_once_when_the_gateway_offers_none(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		var given *UserChannel
		g.connected(Options{UserChannel: func(user *UserChannel) { given = user }}, acceptance{})
		for _, options := range []*HistoryOptions{nil, {Before: 5}} {
			failsAs(g, g.pagingChannel(given, options).failed(g), ErrNotConnected)
		}
		equal(g, "published", len(g.published), 0)
	})
}

func Test_C38_a_page_fails_at_once_too_when_a_later_gateway_offers_none(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, user := g.offered()
		g.reconnected(acceptance{})
		failsAs(g, g.pagingChannel(user, nil).failed(g), ErrNotConnected)
		equal(g, "requests", len(g.sent("sys/history")), 0)

		// From one that does it gets its page.
		g.reconnected(acceptance{userChannel: true})
		g.answerJoin(2, firstOfChannel)
		page := g.pagingChannel(user, nil)
		g.reply(g.untilSent("sys/history", 1), `"status":"ok","code":"history","ri":"i1"`)
		equal(g, "events", len(page.succeeded(g).Events), 0)
	})
}

func Test_the_channel_is_joined_as_part_of_connecting_and_early_handlers_get_what_was_kept(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		var given *UserChannel
		var seen *[]string
		connecting := g.connecting(g.Context(), Options{UserChannel: func(user *UserChannel) {
			given, seen = user, watchChannel(user)
		}})
		g.connection().accept(acceptance{userChannel: true})

		// A new client names the start of the channel's history: every notice it still keeps.
		join := g.untilSent("me/sys/join", 1)
		g.expectBody(join, `{"create":false,"h":0}`)
		g.wait(time.Second)
		check(g, "connecting waits", !connecting.isOver())

		// Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
		g.deliver(channelSnapshot("i1", "e1", 2, invites(0, 1, 2)))
		g.reply(join, joinedReply)
		check(g, "it is the client's", connecting.succeeded(g).User() == given)
		g.deliver(invite("i1", "e1", 1, 3, "g3"))
		equal(g, "seen", *seen, []string{"g1r", "g2r", "S", "g3#1"})
		equal(g, "joins", len(g.sent("me/sys/join")), 1)
	})
}

func Test_a_refused_join_does_not_hold_up_connecting_and_is_tried_again(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().accept(acceptance{userChannel: true})
		g.reply(g.untilSent("me/sys/join", 1), unavailableReply)
		equal(g, "state", connecting.succeeded(g).State(), Connected)
		g.answerJoin(2, firstOfChannel)
	})
}

func Test_connecting_fails_when_the_join_gets_no_answer_in_time(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{ConnectTimeout: 2 * time.Second})
		g.connection().accept(acceptance{userChannel: true})
		g.untilSent("me/sys/join", 1)
		g.wait(2 * time.Second)
		failsWith[*ConnectError](g, connecting.failed(g))
		check(g, "the client closed the connection", g.connection().isClosed)
	})
}

func Test_connecting_fails_when_the_connection_ends_before_the_join_is_answered(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().accept(acceptance{userChannel: true})
		g.connection().end(0x8B)
		equal(g, "reason code", failsWith[*ConnectError](g, connecting.failed(g)).ReasonCode, 0x8B)
	})
}

func Test_the_channel_is_joined_again_with_its_place_after_a_reconnect(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, user := g.offered()
		seen := watchChannel(user)
		g.deliver(invite("i1", "e1", 1, 1, "g1"))
		g.reconnected(acceptance{userChannel: true})
		equal(g, "seen", *seen, []string{"S", "g1#1"})
		g.expectBody(g.answerJoin(2, channelSnapshot("i1", "e1", 1)), `{"create":false,"ri":"i1","h":1}`)
	})
}

func Test_the_channel_names_the_start_of_its_history_when_it_has_seen_no_kept_notice(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		g.offered()
		g.reconnected(acceptance{userChannel: true})
		g.expectBody(g.answerJoin(2, firstOfChannel), `{"create":false,"ri":"i1","h":0}`)
	})
}

func Test_the_channel_is_joined_again_from_the_start_when_it_is_taken_away(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, user := g.offered()
		seen := watchChannel(user)
		// The channel is lost (with its silo, say). Its place was in the channel that is gone.
		g.deliver(invite("i1", "e1", 1, 5, "g5"),
			fmt.Sprintf(`{"t":"$closed","room":%q,"ri":"i1","d":{"reason":"removed"}}`, channelKey))
		rejoin := g.answerJoin(2, channelSnapshot("i2", "e2", 1, invites(0, 1)))
		g.expectBody(rejoin, `{"create":false,"h":0}`)
		g.deliver(invite("i2", "e2", 1, 2, "g2"))
		equal(g, "seen", *seen, []string{"S", "g5#1", "g1r", "S", "g2#1"})
	})
}

func Test_the_channel_pages_its_history_from_where_its_first_snapshot_starts_however_early_the_app_asks(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		// The join's reply comes first; the snapshot is late.
		connecting := g.connecting(g.Context(), Options{})
		g.connection().accept(acceptance{userChannel: true})
		g.reply(g.untilSent("me/sys/join", 1), joinedReply)
		user := connecting.succeeded(g).User()
		pages := []*task[HistoryPage]{
			g.pagingChannel(user, &HistoryOptions{Limit: 1}), g.pagingChannel(user, &HistoryOptions{Limit: 1}),
		}
		g.wait(200 * time.Millisecond)
		equal(g, "requests", len(g.sent("sys/history")), 0)

		// Three invites are kept; the catch-up carries the newest alone.
		g.deliver(channelSnapshot("i1", "e1", 3, invites(0, 3), `"gap":true`))
		g.page(g.untilSent("sys/history", 1), 2, 2)
		g.page(g.untilSent("sys/history", 2), 0, 1)
		var read []int64
		for i, page := range pages {
			g.expectBody(g.sent("sys/history")[i], fmt.Sprintf(`{"ri":"i1","before":%d,"limit":1}`, 3-i))
			read = append(read, positions(g, page)...)
		}
		// The two calls began at the same moment: either can be the first.
		check(g, fmt.Sprint("both pages were read: ", read), len(read) == 2 && read[0]+read[1] == 3)
	})
}

func Test_C40_a_join_that_was_under_way_is_not_sent_to_a_gateway_that_offers_no_channel(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, user := g.offered()
		seen := watchChannel(user)
		g.deliver(invite("i1", "e1", 1, 1, "g1"))
		// The connection ends while the channel is being joined again.
		g.reconnected(acceptance{userChannel: true})
		equal(g, "joins", len(g.sent("me/sys/join")), 2)
		g.reconnected(acceptance{})
		g.wait(20 * time.Second)
		check(g, "the client has no channel", client.User() == nil)
		equal(g, "joins", len(g.sent("me/sys/join")), 2)

		// The next gateway offers it: the channel catches up from its place.
		g.reconnected(acceptance{userChannel: true})
		rejoin := g.answerJoin(3, channelSnapshot("i1", "e2", 2, invites(1, 2)))
		g.expectBody(rejoin, `{"create":false,"ri":"i1","h":1}`)
		equal(g, "seen", *seen, []string{"S", "g1#1", "g2r", "S"})
	})
}

func Test_the_channel_follows_the_offer_of_the_current_connection_and_keeps_its_handlers(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		client, user := g.offered()
		seen := watchChannel(user)
		g.deliver(invite("i1", "e1", 1, 1, "g1"))
		g.reconnected(acceptance{})
		check(g, "the client has no channel", client.User() == nil)
		g.wait(5 * time.Second)
		equal(g, "joins", len(g.sent("me/sys/join")), 1)

		// The next gateway offers it: the same channel is back, joined with its place, and its handlers get what follows.
		g.reconnected(acceptance{userChannel: true})
		check(g, "it is the same channel", client.User() == user)
		rejoin := g.answerJoin(2, channelSnapshot("i1", "e2", 2, invites(1, 2)))
		g.expectBody(rejoin, `{"create":false,"ri":"i1","h":1}`)
		equal(g, "seen", *seen, []string{"S", "g1#1", "g2r", "S"})
	})
}

func Test_the_channel_can_be_checked_and_followed_whatever_a_notice_is_called(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, user := g.offered()
		var names []string
		remove := user.OnAny(func(e Event) { names = append(names, e.Name) })
		g.deliver(invite("i1", "e1", 1, 1, "g1"))
		syncing := start(func() (struct{}, error) { return struct{}{}, user.Sync(g.Context()) })
		sync := g.sent("me/sys/sync")[0]
		check(g, "it waits for the answer", !syncing.isOver())
		g.reply(sync, inSyncReply)
		syncing.succeeded(g)
		remove()
		g.deliver(invite("i1", "e1", 2, 2, "g2"))
		equal(g, "names", names, []string{"invite"})
	})
}

func Test_a_page_that_is_given_up_while_it_waits_for_the_first_snapshot_leaves_nothing_behind(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().accept(acceptance{userChannel: true})
		g.reply(g.untilSent("me/sys/join", 1), joinedReply)
		user := connecting.succeeded(g).User()
		page := g.pagingChannel(user, nil)
		ctx, cancel := context.WithCancel(g.Context())
		givenUp := start(func() (HistoryPage, error) { return user.History(ctx, nil) })
		equal(g, "waiting", len(user.core.readyWaiters), 2)
		cancel()
		synctest.Wait()
		failsAs(g, givenUp.failed(g), context.Canceled)
		_, err := user.History(ctx, nil)
		failsAs(g, err, context.Canceled)
		equal(g, "waiting", len(user.core.readyWaiters), 1)

		g.deliver(firstOfChannel)
		g.reply(g.untilSent("sys/history", 1), `"status":"ok","code":"history","ri":"i1"`)
		equal(g, "events", len(page.succeeded(g).Events), 0)
	})
}

func Test_a_page_that_waits_for_the_first_snapshot_ends_with_the_client(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		connecting := g.connecting(g.Context(), Options{})
		g.connection().accept(acceptance{userChannel: true})
		g.reply(g.untilSent("me/sys/join", 1), joinedReply)
		client := connecting.succeeded(g)
		page := g.pagingChannel(client.User(), nil)
		client.Close()
		synctest.Wait()
		failsAs(g, page.failed(g), ErrNotConnected)
	})
}
