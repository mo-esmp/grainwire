using System.Collections.ObjectModel;
using GrainWire.Protocol;
using GrainWire.Server.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// A connection's membership of a room is kept in two places: the room's table, which delivery reads, and the
/// connection's own list, which decides whether a command is "joined". The two must never disagree.
/// </summary>
public class RoomAttachmentsTests
{
    private static readonly RequestPump s_pump = new((_, _) => Task.CompletedTask, _ => Task.CompletedTask, 32, NullLogger.Instance);

    private static GatewayConnection Connection(string clientId = "client-0000000000000001") =>
        new(clientId, new PlayerId("player"), ReadOnlyDictionary<string, string>.Empty, s_pump, commandBurst: 40);

    private static RoomAttachments Room() => new("counter/r1", new RoomAddress("counter", "r1"));

    private static bool InTable(RoomAttachments room, GatewayConnection connection) =>
        room.Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) && ReferenceEquals(listed, connection);

    [Fact]
    public void Adding_and_removing_change_the_table_and_the_connections_list_together()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();

        Assert.True(room.TryAdd(connection));
        Assert.True(InTable(room, connection));
        Assert.True(connection.TryGetRoom(room.Key, out RoomAttachments? listed));
        Assert.Same(room, listed);
        Assert.Equal(1, connection.RoomCount);

        room.Remove(connection);
        Assert.False(InTable(room, connection));
        Assert.False(connection.IsIn(room.Key));
        Assert.Equal(0, connection.RoomCount);
    }

    [Fact]
    public void Removing_an_older_connection_leaves_the_newer_one_with_its_client_id()
    {
        RoomAttachments room = Room();
        GatewayConnection older = Connection();
        GatewayConnection newer = Connection();
        Assert.True(room.TryAdd(older));
        Assert.True(room.TryAdd(newer));

        // The older connection's clean-up comes after its replacement has joined.
        room.Remove(older);

        Assert.True(InTable(room, newer));
        Assert.True(newer.IsIn(room.Key));
        Assert.False(older.IsIn(room.Key));
    }

    /// <summary>
    /// A join the older connection had under way finishes after its replacement has joined, and the older
    /// connection's clean-up follows. The replacement keeps its place in both: it is the one that gets the room's
    /// events and the one the lease is renewed for.
    /// </summary>
    [Fact]
    public void A_join_of_an_older_connection_that_finishes_late_does_not_take_the_place_of_the_newer_one()
    {
        RoomAttachments room = Room();
        GatewayConnection older = Connection();
        GatewayConnection newer = Connection();
        Assert.True(newer.Generation > older.Generation);
        Assert.True(room.TryAdd(newer));

        // The table is in use, so this is not a refusal; the older connection is simply not put in the room.
        Assert.True(room.TryAdd(older));
        Assert.True(InTable(room, newer));
        Assert.False(older.IsIn(room.Key));

        room.Remove(older);
        Assert.True(InTable(room, newer));
        Assert.True(newer.IsIn(room.Key));
        Assert.False(room.TryRetire());
    }

    [Fact]
    public void A_retired_table_takes_no_connection_and_leaves_its_list_alone()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryRetire());

        Assert.False(room.TryAdd(connection));
        Assert.False(connection.IsIn(room.Key));
        Assert.True(room.Connections.IsEmpty);
    }

    [Fact]
    public void A_table_that_holds_a_connection_is_not_retired()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));
        Assert.False(room.TryRetire());

        room.Remove(connection);
        Assert.True(room.TryRetire());
    }

    /// <summary>
    /// A drop of an old membership (a closure notice, a lease renewal) and a join of the same connection run at the
    /// same moment, over and over. Whichever wins, the two places agree afterwards: a connection that believes it
    /// is in the room is one delivery sees, and the other way round.
    /// </summary>
    [Fact]
    public async Task A_join_and_a_drop_at_the_same_moment_never_leave_the_two_places_disagreeing()
    {
        const int Rounds = 20_000;
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        using Barrier barrier = new(2);
        int disagreements = 0;

        Task joiner = Task.Run(() =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                barrier.SignalAndWait();
                room.TryAdd(connection);
                barrier.SignalAndWait();
            }
        });
        Task dropper = Task.Run(() =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                barrier.SignalAndWait();
                room.Remove(connection);
                barrier.SignalAndWait();

                // Both have finished this round, and neither has started the next.
                if (InTable(room, connection) != connection.IsIn(room.Key))
                {
                    disagreements++;
                }
            }
        });

        await Task.WhenAll(joiner, dropper).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, disagreements);
    }

    [Fact]
    public void Only_a_connection_no_notice_has_reached_is_taken_out_when_the_wait_for_notices_ends()
    {
        RoomAttachments room = Room();
        GatewayConnection untold = Connection("client-0000000000000001");
        GatewayConnection told = Connection("client-0000000000000002");
        GatewayConnection rejoined = Connection("client-0000000000000003");
        GatewayConnection memberAgain = Connection("client-0000000000000004");
        GatewayConnection joining = Connection("client-0000000000000005");
        GatewayConnection late = Connection("client-0000000000000006");
        GatewayConnection[] listed = [untold, told, rejoined, memberAgain, late];
        Assert.All(listed, connection => Assert.True(room.TryAdd(connection)));
        Assert.True(room.TryAdd(joining, joining: true));

        Assert.True(room.AwaitNotices([untold, told, rejoined, memberAgain, joining]));
        room.Remove(told);
        Assert.True(room.TryAdd(rejoined));

        // The next renewal, with the wait still on: one connection is a member again, and one is new to it.
        Assert.False(room.AwaitNotices([untold, late]));

        Assert.Equal([untold], room.TakeUntold());
        Assert.False(InTable(room, untold));
        Assert.False(untold.IsIn(room.Key));
        GatewayConnection[] members = [rejoined, memberAgain, joining, late];
        Assert.All(members, connection => Assert.True(InTable(room, connection) && connection.IsIn(room.Key)));

        // The renewal after the wait gives the late one a wait of its own.
        Assert.True(room.AwaitNotices([late]));
        Assert.Equal([late], room.TakeUntold());
    }

    [Fact]
    public void A_renewal_that_finds_everyone_in_the_room_starts_no_wait()
    {
        RoomAttachments room = Room();
        Assert.True(room.TryAdd(Connection()));
        Assert.False(room.AwaitNotices([]));
        Assert.Empty(room.TakeUntold());
    }

    private static DeliveryBatch Batch(long number, string epoch = "e1", long order = 10) =>
        new() { Room = "counter/r1", Epoch = epoch, EpochOrder = order, Number = number };

    [Fact]
    public void A_close_notice_sent_before_the_room_let_a_connection_in_again_leaves_it_in_the_room()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joinedAfter: new BatchMark("e1", 10, 5)));

        Assert.False(room.TryTakeForNotice(connection, Batch(4)));
        Assert.False(room.TryTakeForNotice(connection, Batch(5)));
        Assert.False(room.TryTakeForNotice(connection, Batch(9, epoch: "e0", order: 9)));
        Assert.True(InTable(room, connection));

        Assert.True(room.TryTakeForNotice(connection, Batch(6)));
        Assert.False(InTable(room, connection));
        Assert.False(connection.IsIn(room.Key));

        // Taken out already: a second notice, or the lease renewal's, finds nobody.
        Assert.False(room.TryTakeForNotice(connection, Batch(7)));
    }

    [Fact]
    public void A_close_notice_of_a_newer_epoch_takes_the_connection_out()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joinedAfter: new BatchMark("e1", 10, 5)));
        Assert.True(room.TryTakeForNotice(connection, Batch(1, epoch: "e2", order: 11)));
    }

    [Fact]
    public void A_joins_mark_is_forgotten_once_its_batch_has_been_published_or_the_connection_leaves()
    {
        RoomAttachments room = Room();
        GatewayConnection first = Connection("client-0000000000000001");
        GatewayConnection second = Connection("client-0000000000000002");
        GatewayConnection third = Connection("client-0000000000000003");
        Assert.True(room.TryAdd(first, joinedAfter: new BatchMark("e1", 10, 5)));
        Assert.True(room.TryAdd(second, joinedAfter: new BatchMark("e1", 10, 7)));
        Assert.True(room.TryAdd(third, joinedAfter: new BatchMark("e1", 10, 9)));

        room.Published(Batch(5));
        Assert.False(room.HasMark(first));
        Assert.True(room.HasMark(second));

        room.Remove(second);
        Assert.False(room.HasMark(second));

        // A join without a mark replaces the one before.
        Assert.True(room.TryAdd(third));
        Assert.False(room.HasMark(third));
        Assert.True(room.TryTakeForNotice(third, Batch(8)));
    }

    [Fact]
    public void A_wait_that_ends_after_the_rooms_notice_took_the_connection_out_tells_nobody()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));
        Assert.True(room.AwaitNotices([connection]));

        Assert.True(room.TryTakeForNotice(connection, Batch(1)));
        Assert.Empty(room.TakeUntold());
    }

    [Fact]
    public void Replies_held_for_a_close_notice_go_out_behind_it_and_the_connection_leaves_the_room()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));
        byte[] first = [1];
        byte[] second = [2];

        Assert.True(room.TryHoldReply(connection, first, out RoomAttachments.HeldReplies? hold));
        Assert.NotNull(hold);
        Assert.True(room.TryHoldReply(connection, null, out RoomAttachments.HeldReplies? none));
        Assert.Null(none);
        Assert.True(room.TryHoldReply(connection, second, out none));
        Assert.Null(none);
        Assert.True(InTable(room, connection));

        Assert.True(room.TryTakeForNotice(connection, Batch(1)));
        Assert.False(InTable(room, connection));
        Assert.False(connection.IsIn(room.Key));

        // A reply that comes while the notice is being sent is held behind it too, and the end of the wait leaves
        // them to the notice's sender.
        byte[] third = [3];
        Assert.True(room.TryHoldReply(connection, third, out none));
        Assert.Null(none);
        Assert.Empty(room.EndHold(connection, hold));
        Assert.Empty(room.ReleaseHeld(connection));
        byte[] notJoined = [4];
        Assert.True(room.TryHoldBehindNotice(connection, notJoined));
        Assert.Equal([first, second, third, notJoined], room.TakeTold(connection));

        // Once the notice is out, a reply is not held.
        Assert.False(room.TryHoldReply(connection, [5], out none));
        Assert.Null(none);
        Assert.False(room.TryHoldBehindNotice(connection, [6]));
        Assert.Empty(room.TakeTold(connection));
    }

    [Fact]
    public void The_end_of_the_wait_takes_the_connection_out_and_ends_only_its_own_hold()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        GatewayConnection other = Connection("client-0000000000000002");
        Assert.True(room.TryAdd(connection));
        Assert.True(room.TryAdd(other));
        byte[] reply = [1];
        Assert.True(room.TryHoldReply(connection, reply, out RoomAttachments.HeldReplies? hold));
        Assert.True(room.TryHoldReply(other, null, out RoomAttachments.HeldReplies? otherHold));

        Assert.Equal([reply], room.EndHold(connection, hold!));
        Assert.False(InTable(room, connection));
        Assert.False(connection.IsIn(room.Key));
        Assert.True(InTable(room, other));

        // The connection joins again and is answered as out once more: the first wait's end does not end the new hold.
        Assert.True(room.TryAdd(connection));
        Assert.True(room.TryHoldReply(connection, reply, out RoomAttachments.HeldReplies? again));
        Assert.Empty(room.EndHold(connection, hold!));
        Assert.True(InTable(room, connection));
        Assert.Equal([reply], room.EndHold(connection, again!));
        Assert.Empty(room.EndHold(other, otherHold!));
        Assert.False(InTable(room, other));
    }

    [Fact]
    public void A_connection_the_room_lets_in_again_keeps_its_place_when_its_hold_ends()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));
        byte[] reply = [1];
        Assert.True(room.TryHoldReply(connection, reply, out RoomAttachments.HeldReplies? hold));

        Assert.Equal([reply], room.ReleaseHeld(connection));
        Assert.Empty(room.EndHold(connection, hold!));
        Assert.True(InTable(room, connection));
        Assert.True(connection.IsIn(room.Key));
    }

    [Fact]
    public void A_reply_past_the_bound_is_not_held()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));
        for (int i = 0; i < RoomAttachments.MaxHeldReplies; i++)
        {
            Assert.True(room.TryHoldReply(connection, [(byte)i], out _));
        }

        Assert.False(room.TryHoldReply(connection, [0], out RoomAttachments.HeldReplies? none));
        Assert.Null(none);
        Assert.True(InTable(room, connection));
        Assert.True(room.TryTakeForNotice(connection, Batch(1)));
        Assert.Equal(RoomAttachments.MaxHeldReplies, room.TakeTold(connection).Count);
    }

    [Fact]
    public void A_connection_that_a_newer_one_has_replaced_is_taken_out_of_its_own_list_and_nothing_is_held()
    {
        RoomAttachments room = Room();
        GatewayConnection older = Connection();
        Assert.True(room.TryAdd(older));
        GatewayConnection newer = new(older.ClientId, new PlayerId("player"), ReadOnlyDictionary<string, string>.Empty, s_pump, commandBurst: 40);
        Assert.True(newer.Generation > older.Generation);
        Assert.True(room.TryAdd(newer));

        Assert.False(room.TryHoldReply(older, [1], out RoomAttachments.HeldReplies? none));
        Assert.Null(none);
        Assert.False(older.IsIn(room.Key));
        Assert.True(InTable(room, newer));
    }
}
