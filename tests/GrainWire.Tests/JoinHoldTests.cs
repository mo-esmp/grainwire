using System.Collections.ObjectModel;
using GrainWire.Server.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// A connection is in its room's table from the moment the room is asked to let it in. Until the join has ended,
/// what the room sends it is held, in order and within a bound, and sent behind the join's snapshot.
/// </summary>
public class JoinHoldTests
{
    private const int MaxMessages = 250;
    private const int MaxBytes = 256 * 1024;

    private static readonly RequestPump s_pump = new((_, _) => Task.CompletedTask, _ => Task.CompletedTask, 32, NullLogger.Instance);

    private static GatewayConnection Connection() =>
        new("client-0000000000000001", new PlayerId("player"), ReadOnlyDictionary<string, string>.Empty, s_pump, commandBurst: 40);

    private static RoomAttachments Room(string id = "r1") => new("counter/" + id, new RoomAddress("counter", id));

    private static byte[] Message(int number, int length = 4)
    {
        byte[] message = new byte[length];
        BitConverter.TryWriteBytes(message, number);
        return message;
    }

    private static int Number(byte[] message) => BitConverter.ToInt32(message);

    /// <summary>Takes what is held as a caller with all the room it could want.</summary>
    private static List<byte[]>? Take(GatewayConnection connection)
    {
        int messagesLeft = int.MaxValue;
        long bytesLeft = long.MaxValue;
        return connection.TakeHeld(ref messagesLeft, ref bytesLeft);
    }

    [Fact]
    public void A_connection_that_is_joining_is_in_the_room_and_its_messages_are_held_until_they_are_taken()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();

        Assert.True(room.TryAdd(connection, joining: true));
        Assert.True(connection.IsJoining(room));
        Assert.True(connection.IsIn(room.Key));
        Assert.True(room.Connections.ContainsKey(connection.ClientId));
        Assert.False(room.TryRetire());

        Assert.True(connection.TryHold(room, Message(1), MaxMessages, MaxBytes));
        Assert.True(connection.TryHold(room, Message(2), MaxMessages, MaxBytes));
        List<byte[]>? held = Take(connection);
        Assert.NotNull(held);
        Assert.Equal([1, 2], held.Select(Number));

        // Taking does not end the join: what arrives while the first messages are sent is still held behind them.
        Assert.True(connection.IsJoining(room));
        Assert.True(connection.TryHold(room, Message(3), MaxMessages, MaxBytes));
        Assert.Equal([3], Take(connection)!.Select(Number));   // Not null: a message was held just above.

        // Finding nothing ends it, and from then on the caller sends for itself.
        Assert.Null(Take(connection));
        Assert.False(connection.IsJoining(room));
        Assert.False(connection.TryHold(room, Message(4), MaxMessages, MaxBytes));
        Assert.True(connection.IsIn(room.Key));
    }

    [Fact]
    public void A_connection_that_is_not_joining_holds_nothing()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));

        Assert.False(connection.IsJoining(room));
        Assert.False(connection.TryHold(room, Message(1), MaxMessages, MaxBytes));
        Assert.Null(Take(connection));
    }

    [Fact]
    public void A_join_holds_the_messages_of_its_own_room_only()
    {
        RoomAttachments joined = Room("r1");
        RoomAttachments joining = Room("r2");
        GatewayConnection connection = Connection();
        Assert.True(joined.TryAdd(connection));
        Assert.True(joining.TryAdd(connection, joining: true));

        Assert.False(connection.IsJoining(joined));
        Assert.False(connection.TryHold(joined, Message(1), MaxMessages, MaxBytes));
        Assert.True(connection.TryHold(joining, Message(2), MaxMessages, MaxBytes));
        Assert.Equal([2], Take(connection)!.Select(Number));   // Not null: a message was held just above.
    }

    [Fact]
    public void A_join_that_is_ended_drops_what_it_held()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        Assert.True(connection.TryHold(room, Message(1), MaxMessages, MaxBytes));

        // What the gateway does when the room refuses: out of the table, then the end of the join.
        room.Remove(connection);
        connection.EndJoin();

        Assert.False(connection.IsJoining(room));
        Assert.Null(Take(connection));
        Assert.False(connection.IsIn(room.Key));
        Assert.True(room.TryRetire());
    }

    [Fact]
    public void A_join_of_an_older_connection_does_not_start_when_a_newer_one_has_its_place()
    {
        RoomAttachments room = Room();
        GatewayConnection older = Connection();
        GatewayConnection newer = Connection();
        Assert.True(room.TryAdd(newer));

        Assert.True(room.TryAdd(older, joining: true));
        Assert.False(older.IsJoining(room));
        Assert.False(older.IsIn(room.Key));
    }

    [Fact]
    public void At_the_bound_in_messages_a_join_keeps_what_came_first_and_drops_everything_later()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));

        // Taken every time, sent or not: the caller must not send a message the join dropped, ahead of the others.
        for (int number = 1; number <= 5; number++)
        {
            Assert.True(connection.TryHold(room, Message(number), maxMessages: 3, MaxBytes));
        }

        Assert.Equal([1, 2, 3], Take(connection)!.Select(Number));   // Not null: messages were held just above.

        // Still dropped after the first were taken: the client must not get a later event behind a hole.
        Assert.True(connection.TryHold(room, Message(6), maxMessages: 3, MaxBytes));
        Assert.Null(Take(connection));
        Assert.False(connection.TryHold(room, Message(7), maxMessages: 3, MaxBytes));
    }

    [Fact]
    public void At_the_bound_in_bytes_a_join_keeps_what_came_first_and_drops_everything_later()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));

        Assert.True(connection.TryHold(room, Message(1, length: 60), MaxMessages, maxBytes: 100));
        Assert.True(connection.TryHold(room, Message(2, length: 40), MaxMessages, maxBytes: 100));
        Assert.True(connection.TryHold(room, Message(3, length: 4), MaxMessages, maxBytes: 100));

        // A small one that would have fit behind the one that did not is dropped too.
        Assert.True(connection.TryHold(room, Message(4, length: 0), MaxMessages, maxBytes: 100));
        Assert.Equal([1, 2], Take(connection)!.Select(Number));   // Not null: messages were held just above.
    }

    /// <summary>
    /// What is taken is sent at once, behind a snapshot that may still be waiting whole, and a message that would
    /// pass the connection's limits disconnects the client. So no more is taken than the caller has room for.
    /// </summary>
    [Fact]
    public void What_is_taken_fits_the_room_the_caller_has_left_and_the_rest_of_the_join_is_dropped()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        for (int number = 1; number <= 4; number++)
        {
            Assert.True(connection.TryHold(room, Message(number, length: 100), MaxMessages, MaxBytes));
        }

        // A message counts with the inbox topic, as the server counts what waits: room for two, and not for a third.
        int cost = connection.InboxTopicLength + 100;
        int messagesLeft = 10;
        long bytesLeft = (3 * cost) - 1;
        List<byte[]>? taken = connection.TakeHeld(ref messagesLeft, ref bytesLeft);
        Assert.NotNull(taken);
        Assert.Equal([1, 2], taken.Select(Number));
        Assert.Equal((8, cost - 1L), (messagesLeft, bytesLeft));

        // The join is still on, and it holds nothing more: an event behind the hole must not reach the client.
        Assert.True(connection.IsJoining(room));
        Assert.True(connection.TryHold(room, Message(5, length: 1), MaxMessages, MaxBytes));
        Assert.Null(connection.TakeHeld(ref messagesLeft, ref bytesLeft));
        Assert.False(connection.IsJoining(room));
        Assert.Equal((8, cost - 1L), (messagesLeft, bytesLeft));
    }

    [Fact]
    public void What_is_taken_is_also_bounded_in_messages()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        for (int number = 1; number <= 3; number++)
        {
            Assert.True(connection.TryHold(room, Message(number), MaxMessages, MaxBytes));
        }

        int messagesLeft = 1;
        long bytesLeft = long.MaxValue;
        Assert.Equal([1], connection.TakeHeld(ref messagesLeft, ref bytesLeft)!.Select(Number));   // Not null: messages were held just above.
        Assert.Equal(0, messagesLeft);
        Assert.Null(connection.TakeHeld(ref messagesLeft, ref bytesLeft));
    }

    [Fact]
    public void A_caller_with_no_room_left_takes_nothing_and_the_join_still_ends()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        Assert.True(connection.TryHold(room, Message(1), MaxMessages, MaxBytes));

        // A snapshot that took all there was: over the limit in messages, and nothing left in bytes.
        int messagesLeft = -1;
        long bytesLeft = 0;
        Assert.Empty(connection.TakeHeld(ref messagesLeft, ref bytesLeft)!);   // Not null: a message was held just above.
        Assert.Null(connection.TakeHeld(ref messagesLeft, ref bytesLeft));
        Assert.False(connection.IsJoining(room));
        Assert.True(connection.IsIn(room.Key));
    }

    /// <summary>
    /// Delivery sends a room's events to a member one after the other while the member's join ends, over and over.
    /// Whichever way the two fall, the member gets every event once and in the order the room sent them: the held
    /// ones from the join's end, the later ones from delivery, and none of the later ones first.
    /// </summary>
    [Fact]
    public async Task Events_that_arrive_while_a_join_ends_are_sent_once_and_in_order()
    {
        const int Rounds = 5_000;
        const int Events = 24;
        int wrong = 0;
        using Barrier barrier = new(2);
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        List<int> sent = [];

        void Send(byte[] message)
        {
            lock (sent)
            {
                sent.Add(Number(message));
            }
        }

        Task delivery = Task.Run(() =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                barrier.SignalAndWait();
                for (int number = 0; number < Events; number++)
                {
                    // As the gateway's delivery does it.
                    byte[] message = Message(number);
                    if (!connection.IsJoining(room) || !connection.TryHold(room, message, MaxMessages, MaxBytes))
                    {
                        Send(message);
                    }
                }

                barrier.SignalAndWait();
            }
        });
        Task join = Task.Run(() =>
        {
            for (int round = 0; round < Rounds; round++)
            {
                sent.Clear();
                Assert.True(room.TryAdd(connection, joining: true));
                barrier.SignalAndWait();

                // As the gateway ends a join.
                while (Take(connection) is { } held)
                {
                    held.ForEach(Send);
                }

                barrier.SignalAndWait();

                // Delivery has finished the round, and the join has ended: nothing is held any more.
                if (Take(connection) is not null || !sent.SequenceEqual(Enumerable.Range(0, Events)))
                {
                    wrong++;
                }

                room.Remove(connection);
            }
        });

        await Task.WhenAll(delivery, join).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(0, wrong);
    }
}
