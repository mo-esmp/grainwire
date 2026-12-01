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

    /// <summary>
    /// Hands a message to the connection as the gateway's delivery does: the join decides from the length, and the
    /// message is handed over only when the join keeps room for it.
    /// </summary>
    /// <returns>
    /// What the join decided; <see cref="HoldDecision.Send"/> also when the join ended between the two steps, as
    /// the caller then sends the message itself.
    /// </returns>
    private static HoldDecision Hold(GatewayConnection connection, RoomAttachments room, byte[] message, int maxMessages = MaxMessages, int maxBytes = MaxBytes)
    {
        HoldDecision decision = connection.ReserveHeld(room, message.Length, maxMessages, maxBytes);
        if (decision == HoldDecision.Hold && !connection.TryAddHeld(room, message))
        {
            return HoldDecision.Send;
        }

        return decision;
    }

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

        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(1)));
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(2)));
        List<byte[]>? held = Take(connection);
        Assert.NotNull(held);
        Assert.Equal([1, 2], held.Select(Number));

        // Taking does not end the join: what arrives while the first messages are sent is still held behind them.
        Assert.True(connection.IsJoining(room));
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(3)));
        Assert.Equal([3], Take(connection)!.Select(Number));   // Not null: a message was held just above.

        // Finding nothing ends it, and from then on the caller sends for itself.
        Assert.Null(Take(connection));
        Assert.False(connection.IsJoining(room));
        Assert.Equal(HoldDecision.Send, Hold(connection, room, Message(4)));
        Assert.True(connection.IsIn(room.Key));
    }

    [Fact]
    public void A_connection_that_is_not_joining_holds_nothing()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection));

        Assert.False(connection.IsJoining(room));
        Assert.Equal(HoldDecision.Send, connection.ReserveHeld(room, 4, MaxMessages, MaxBytes));
        Assert.False(connection.TryAddHeld(room, Message(1)));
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
        Assert.Equal(HoldDecision.Send, Hold(connection, joined, Message(1)));
        Assert.Equal(HoldDecision.Hold, Hold(connection, joining, Message(2)));
        Assert.Equal([2], Take(connection)!.Select(Number));   // Not null: a message was held just above.
    }

    [Fact]
    public void A_join_that_is_ended_drops_what_it_held()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(1)));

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

        HoldDecision[] decisions = [.. Enumerable.Range(1, 5).Select(number => Hold(connection, room, Message(number), maxMessages: 3))];
        Assert.Equal([HoldDecision.Hold, HoldDecision.Hold, HoldDecision.Hold, HoldDecision.Drop, HoldDecision.Drop], decisions);
        Assert.Equal([1, 2, 3], Take(connection)!.Select(Number));   // Not null: messages were held just above.

        // Still dropped after the first were taken: the client must not get a later event behind a hole.
        Assert.Equal(HoldDecision.Drop, Hold(connection, room, Message(6), maxMessages: 3));
        Assert.Null(Take(connection));
        Assert.Equal(HoldDecision.Send, Hold(connection, room, Message(7), maxMessages: 3));
    }

    [Fact]
    public void At_the_bound_in_bytes_a_join_keeps_what_came_first_and_drops_everything_later()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));

        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(1, length: 60), maxBytes: 100));
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(2, length: 40), maxBytes: 100));
        Assert.Equal(HoldDecision.Drop, Hold(connection, room, Message(3, length: 4), maxBytes: 100));

        // A small one that would have fit behind the one that did not is dropped too.
        Assert.Equal(HoldDecision.Drop, Hold(connection, room, Message(4, length: 0), maxBytes: 100));
        Assert.Equal([1, 2], Take(connection)!.Select(Number));   // Not null: messages were held just above.
    }

    /// <summary>
    /// The bound is on all a join takes from its start to its end. What has been taken out to be sent is still in
    /// memory while it is sent, so it stays counted: a join cannot hold its bound once in the list being sent and
    /// once more in the list behind it.
    /// </summary>
    [Fact]
    public void What_was_taken_to_be_sent_still_counts_against_the_joins_bound()
    {
        RoomAttachments room = Room();
        GatewayConnection inBytes = Connection();
        Assert.True(room.TryAdd(inBytes, joining: true));
        Assert.Equal(HoldDecision.Hold, Hold(inBytes, room, Message(1, length: 60), maxBytes: 100));
        Assert.Equal([1], Take(inBytes)!.Select(Number));   // Not null: a message was held just above.
        Assert.Equal(HoldDecision.Hold, Hold(inBytes, room, Message(2, length: 40), maxBytes: 100));
        Assert.Equal(HoldDecision.Drop, Hold(inBytes, room, Message(3, length: 4), maxBytes: 100));
        room.Remove(inBytes);

        GatewayConnection inMessages = Connection();
        Assert.True(room.TryAdd(inMessages, joining: true));
        Assert.Equal(HoldDecision.Hold, Hold(inMessages, room, Message(1), maxMessages: 2));
        Assert.Equal([1], Take(inMessages)!.Select(Number));   // Not null: a message was held just above.
        Assert.Equal(HoldDecision.Hold, Hold(inMessages, room, Message(2), maxMessages: 2));
        Assert.Equal(HoldDecision.Drop, Hold(inMessages, room, Message(3), maxMessages: 2));
    }

    /// <summary>
    /// The join decides from the length, so a message it will drop is never made: no copy of the event for this
    /// member. That holds for one that is over what the gateway may send at all. Sent as it comes, such an event
    /// closes the connection; during a join it is over the join's bound, and is dropped with the rest of the join.
    /// </summary>
    [Fact]
    public void A_join_decides_from_the_length_and_drops_a_message_of_any_size_without_it_being_made()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(1)));

        Assert.Equal(HoldDecision.Drop, connection.ReserveHeld(room, int.MaxValue, MaxMessages, MaxBytes));
        Assert.Equal(HoldDecision.Drop, connection.ReserveHeld(room, 1, MaxMessages, MaxBytes));

        // No room was kept, so a message handed over all the same is not the join's.
        Assert.False(connection.TryAddHeld(room, Message(2)));
        Assert.Equal([1], Take(connection)!.Select(Number));   // Not null: a message was held just above.
    }

    [Fact]
    public void A_message_whose_join_ended_while_it_was_made_is_the_callers_to_send()
    {
        RoomAttachments room = Room();
        GatewayConnection connection = Connection();
        Assert.True(room.TryAdd(connection, joining: true));

        Assert.Equal(HoldDecision.Hold, connection.ReserveHeld(room, 4, MaxMessages, MaxBytes));
        Assert.Null(Take(connection));
        Assert.False(connection.TryAddHeld(room, Message(1)));

        // Nor is it taken by a join of the same room that began since: that join kept no room for it.
        room.Remove(connection);
        Assert.True(room.TryAdd(connection, joining: true));
        Assert.False(connection.TryAddHeld(room, Message(1)));
        Assert.Null(Take(connection));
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
            Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(number, length: 100)));
        }

        // A message counts with the inbox topic, as the server counts what waits: room for two, and not for a third.
        int cost = connection.InboxTopicLength + 100;
        int messagesLeft = 10;
        long bytesLeft = (3 * cost) - 1;
        Assert.Equal(HoldDecision.Hold, connection.ReserveHeld(room, 1, MaxMessages, MaxBytes));
        List<byte[]>? taken = connection.TakeHeld(ref messagesLeft, ref bytesLeft);
        Assert.NotNull(taken);
        Assert.Equal([1, 2], taken.Select(Number));
        Assert.Equal((8, cost - 1L), (messagesLeft, bytesLeft));

        // The join is still on, and it holds nothing more: an event behind the hole must not reach the client,
        // neither one that comes now nor the one that was being made while the others were taken.
        Assert.True(connection.IsJoining(room));
        Assert.True(connection.TryAddHeld(room, Message(5, length: 1)));
        Assert.Equal(HoldDecision.Drop, Hold(connection, room, Message(6, length: 1)));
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
            Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(number)));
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
        Assert.Equal(HoldDecision.Hold, Hold(connection, room, Message(1)));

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
                    // As the gateway's delivery does it: held by the join, or sent when there is none (any more).
                    byte[] message = Message(number);
                    if (!connection.IsJoining(room) || Hold(connection, room, message) == HoldDecision.Send)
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
