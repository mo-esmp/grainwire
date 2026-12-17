using GrainWire.Protocol;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>Kept events (<c>keep: true</c>) through the grain interface with a fake gateway: positions, the catch-up in snapshots, pages, and storage.</summary>
[Collection(ClusterCollection.Name)]
public class RoomHistoryTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    /// <summary>A room with alice (owner, connection "a1") and bob (guest, connection "b1").</summary>
    private async Task<(FakeGateway Gateway, RoomAddress Room, string Incarnation)> TwoPlayers(string type = "counter")
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        RoomReply created = await gateway.Join(room, "alice", "a1");
        Assert.Equal(ReplyStatus.Ok, created.Status);
        RoomReply joined = await gateway.Join(room, "bob", "b1", create: false);
        Assert.Equal(ReplyStatus.Ok, joined.Status);
        return (gateway, room, created.Incarnation!);
    }

    private static async Task Say(FakeGateway gateway, RoomAddress room, string text, string player = "alice", int pad = 0)
    {
        RoomReply reply = await gateway.Command(room, player, player == "alice" ? "a1" : "b1", "say", new SayRequest(text, pad));
        Assert.Equal(ReplyStatus.Ok, reply.Status);
    }

    private static string[] Texts(IEnumerable<KeptEvent>? events) =>
        [.. (events ?? []).Select(e => FakeGateway.ReadJson(e.Data).GetProperty("text").GetString() ?? "")];

    private static long[] Positions(IEnumerable<KeptEvent>? events) => [.. (events ?? []).Select(e => e.History)];

    /// <summary>Makes the room deactivate, so that the next call runs on a fresh activation loaded from storage.</summary>
    private static async Task Reactivate(FakeGateway gateway, RoomAddress room)
    {
        await gateway.Command(room, "alice", "a1", "deactivate");
        await Task.Delay(300);
    }

    // ---------------------------------------------------------------- keeping

    [Fact]
    public async Task A_kept_event_carries_its_history_position_and_an_unkept_one_carries_none()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        await Say(gateway, room, "one");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "typing")).Status);
        await Say(gateway, room, "two");

        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 3);
        Assert.Equal(["said", "typing", "said"], bob.Select(e => e.Type));
        Assert.Equal([1L, 2L, 3L], bob.Select(e => e.Seq));
        Assert.Equal([1L, 0L, 2L], bob.Select(e => e.History));

        // Presence is never kept.
        List<Delivered> alice = await gateway.WaitFor("a1", e => e.Count == 4);
        Assert.Equal(0, alice.Single(e => e.Type == Wire.Types.Presence).History);
    }

    [Fact]
    public async Task A_command_that_is_rejected_or_throws_keeps_nothing()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        Assert.Equal(ReplyStatus.Rejected, (await gateway.Command(room, "alice", "a1", "say-then-reject", new SayRequest("no"))).Status);
        Assert.Equal(ReplyStatus.Error, (await gateway.Command(room, "alice", "a1", "say-then-throw", new SayRequest("neither"))).Status);
        await Say(gateway, room, "yes");

        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal(1, bob[0].History);
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["yes"], Texts(page.Events));
        Assert.Equal([1L], Positions(page.Events));
    }

    [Fact]
    public async Task A_room_that_keeps_nothing_has_no_history()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await gateway.Command(room, "alice", "a1", "add", new AddRequest(1));
        await gateway.Detach(room, "b1");

        // Even a client that says where it is gets a snapshot that names no history.
        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 0);
        Assert.Equal(0, back.Snapshot!.History);
        Assert.Null(back.Snapshot.After);
        Assert.Null(back.Snapshot.Missed);
        Assert.False(back.Snapshot.Gap);

        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(Wire.Codes.History, page.Code);
        Assert.Empty(page.Events!);
        Assert.Null(page.Next);
    }

    // ---------------------------------------------------------------- the catch-up

    [Fact]
    public async Task A_client_that_comes_back_gets_the_kept_events_it_missed_inside_its_snapshot()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await Say(gateway, room, "one");
        await Say(gateway, room, "two");
        await gateway.WaitFor("b1", e => e.Count == 2);
        await gateway.Detach(room, "b1");

        await Say(gateway, room, "three");
        await gateway.Command(room, "alice", "a1", "typing");
        await Say(gateway, room, "four");

        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 2);
        SnapshotData snapshot = back.Snapshot!;
        Assert.Equal(4, snapshot.History);
        Assert.Equal(2, snapshot.After);
        Assert.Equal(["three", "four"], Texts(snapshot.Missed));
        Assert.Equal([3L, 4L], Positions(snapshot.Missed));
        Assert.False(snapshot.Gap);

        // The stream carries on after the snapshot, and a kept event that follows has the next position.
        await Say(gateway, room, "five");
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 3);
        Assert.Equal(snapshot.At + 1, bob[2].Seq);
        Assert.Equal(5, bob[2].History);

        // A client that missed nothing is told so: its place is echoed and nothing is sent again.
        await gateway.Detach(room, "b1", generation: 2);
        RoomReply again = await gateway.Join(room, "bob", "b1", create: false, generation: 3, incarnation: incarnation, history: 5);
        Assert.Equal((5L, 5L), (again.Snapshot!.History, again.Snapshot.After!.Value));
        Assert.Null(again.Snapshot.Missed);
        Assert.False(again.Snapshot.Gap);
    }

    [Fact]
    public async Task A_client_that_does_not_say_where_it_is_gets_no_catch_up()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await Say(gateway, room, "one");

        // A first join names no place.
        RoomReply carol = await gateway.Join(room, "carol", "c1", create: false);
        Assert.Equal(1, carol.Snapshot!.History);
        Assert.Null(carol.Snapshot.After);
        Assert.Null(carol.Snapshot.Missed);

        // A place in another incarnation says nothing about this room.
        await gateway.Detach(room, "b1");
        RoomReply other = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: "another", history: 0);
        Assert.Null(other.Snapshot!.After);
        Assert.Null(other.Snapshot.Missed);

        // The room was not told the place of a connection that a gateway's renewal attaches.
        await gateway.Detach(room, "b1", generation: 2);
        RenewReply renewed = await gateway.Renew(room, "bob", "b1", generation: 3);
        SnapshotData attached = Assert.Single(renewed.Snapshots).Snapshot;
        Assert.Equal(1, attached.History);
        Assert.Null(attached.After);
        Assert.Equal(incarnation, attached.Incarnation);
    }

    [Fact]
    public async Task A_sync_that_finds_the_client_behind_carries_the_kept_events_it_missed()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        RoomReply joined = await gateway.Join(room, "carol", "c1", create: false);
        string epoch = joined.Snapshot!.Epoch;
        await Say(gateway, room, "one");
        await Say(gateway, room, "two");
        await Say(gateway, room, "three");
        List<Delivered> carol = await gateway.WaitFor("c1", e => e.Count == 3);

        // Carol's client saw only the first event.
        RoomReply resynced = await gateway.Sync(room, "carol", "c1", incarnation, epoch, carol[0].Seq, history: 1);
        Assert.Equal(Wire.Codes.Resynced, resynced.Code);
        Assert.Equal(1, resynced.Snapshot!.After);
        Assert.Equal(["two", "three"], Texts(resynced.Snapshot.Missed));
        Assert.Equal(carol[2].Seq, resynced.Snapshot.At);

        // A client whose sequence number is current is in sync, whatever place it names: it has every event sent to it.
        RoomReply inSync = await gateway.Sync(room, "carol", "c1", incarnation, epoch, carol[2].Seq, history: 3);
        Assert.Equal(Wire.Codes.InSync, inSync.Code);
        Assert.Null(inSync.Snapshot);
    }

    [Fact]
    public async Task More_than_one_catch_up_carries_is_flagged_as_a_gap_and_can_be_paged_back()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await gateway.Detach(room, "b1");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "say-many", new BurstRequest(150, Pad: 0))).Status);

        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 0);
        SnapshotData snapshot = back.Snapshot!;
        Assert.Equal(150, snapshot.History);
        Assert.Equal(100, snapshot.Missed!.Count);
        Assert.Equal((51L, 150L), (snapshot.Missed[0].History, snapshot.Missed[^1].History));
        Assert.True(snapshot.Gap);

        // The page before the first event of the catch-up, then the one before that, down to the first event.
        RoomReply page = await gateway.History(room, "bob", before: 51, limit: 30, incarnation: incarnation);
        Assert.Equal((21L, 50L, 30), (page.Events![0].History, page.Events[^1].History, page.Events.Count));
        Assert.Equal(21, page.Next);

        RoomReply first = await gateway.History(room, "bob", before: page.Next);
        Assert.Equal((1L, 20L, 20), (first.Events![0].History, first.Events[^1].History, first.Events.Count));
        Assert.Null(first.Next);

        // Without a position the page ends at the newest event; the limit is 50 unless named, and never above 100.
        Assert.Equal((101L, 150L), ((await gateway.History(room, "bob")).Events![0].History, (await gateway.History(room, "bob")).Events![^1].History));
        Assert.Equal(100, (await gateway.History(room, "bob", limit: 5000)).Events!.Count);
        Assert.Single((await gateway.History(room, "bob", limit: 0)).Events!);
    }

    [Fact]
    public async Task Kept_events_that_are_no_longer_kept_show_as_a_gap()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers("pshort");
        await Say(gateway, room, "0");
        await Say(gateway, room, "1");
        await gateway.Detach(room, "b1");
        for (int i = 2; i < 15; i++)
        {
            await Say(gateway, room, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Bob has the first two of fifteen, and the room reads back only its newest ten.
        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 2);
        Assert.Equal([6L, 7L, 8L, 9L, 10L, 11L, 12L, 13L, 14L, 15L], Positions(back.Snapshot!.Missed));
        Assert.True(back.Snapshot.Gap);

        RoomReply page = await gateway.History(room, "bob", before: 6);
        Assert.Empty(page.Events!);
        Assert.Null(page.Next);
    }

    // ---------------------------------------------------------------- who reads what

    [Fact]
    public async Task A_member_reads_only_the_kept_events_that_were_sent_to_them()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await Say(gateway, room, "to all");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "note", new WhisperRequest("bob", "for bob"))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "say-to-others", new SayRequest("not for alice"))).Status);

        Assert.Equal(["to all"], Texts((await gateway.History(room, "alice")).Events));
        Assert.Equal(["to all", "for bob", "not for alice"], Texts((await gateway.History(room, "bob")).Events));

        // The same in a catch-up. A member who joins later reads what was sent to everyone before they came, and
        // nothing that was sent to one member.
        await gateway.Detach(room, "a1");
        RoomReply alice = await gateway.Join(room, "alice", "a1", create: false, generation: 2, incarnation: incarnation, history: 0);
        Assert.Equal(["to all"], Texts(alice.Snapshot!.Missed));
        Assert.Equal(3, alice.Snapshot.History);
        Assert.False(alice.Snapshot.Gap);

        await gateway.Join(room, "carol", "c1", create: false);
        Assert.Equal(["to all", "not for alice"], Texts((await gateway.History(room, "carol")).Events));
    }

    [Fact]
    public async Task History_is_read_by_members_of_this_room_only()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();
        await Say(gateway, room, "one");

        Assert.Equal(Wire.Codes.NotMember, (await gateway.History(room, "mallory")).Code);
        Assert.Equal(Wire.Codes.StaleRoom, (await gateway.History(room, "bob", incarnation: "another")).Code);
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.History(Rooms.New("counter"), "bob")).Code);
        Assert.Equal(["one"], Texts((await gateway.History(room, "bob", incarnation: incarnation)).Events));
    }

    // The fault of design 5.7: a removed member's sequence numbers must not start again below where their client is.
    [Fact]
    public async Task A_member_who_was_removed_and_joins_again_continues_above_their_old_position()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers("quick");
        string epoch = (await gateway.Sync(room, "alice", "a1", incarnation, null, -1)).Snapshot!.Epoch;
        await Say(gateway, room, "one");
        await Say(gateway, room, "two");
        await Say(gateway, room, "three");
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 3);
        long position = bob[^1].Seq;

        // Bob's connection goes, his grace period runs out, and he is removed while alice keeps the room active.
        // The fake gateway renews no lease, so alice's commands are what keeps it alive meanwhile.
        await gateway.Detach(room, "b1");
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!gateway.For("a1").Any(x => x.Type == Wire.Types.Presence && x.Data.GetProperty("status").GetString() == "left"))
        {
            Assert.True(DateTime.UtcNow < deadline, "Bob was not removed in time.");
            await gateway.Command(room, "alice", "a1", "members");
            await Task.Delay(50);
        }

        await Say(gateway, room, "four");

        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 3);
        Assert.Equal(Wire.Codes.Joined, back.Code);
        Assert.Equal(epoch, back.Snapshot!.Epoch);
        Assert.True(back.Snapshot.At > position, $"The snapshot is at {back.Snapshot.At}, not above the client's position {position}.");
        Assert.Equal(["four"], Texts(back.Snapshot.Missed));

        await Say(gateway, room, "five");
        bob = await gateway.WaitFor("b1", e => e.Count(x => x.Type == "said") == 4);
        Assert.Equal(back.Snapshot.At + 1, bob[^1].Seq);
    }

    // A snapshot at exactly the client's position would tell it that it has every event sent to its player. For a
    // player who was out of the room that is false, so the position after a new join is always ahead.
    [Fact]
    public async Task A_removed_member_who_had_seen_no_kept_event_comes_back_to_a_snapshot_that_is_ahead_of_them()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("quiet");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        long position = bob[^1].Seq;

        // Nothing is sent when bob is removed in this room type, so his stream ends where his client stands.
        await gateway.Detach(room, "b1");
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (FakeGateway.ReadJson((await gateway.Command(room, "alice", "a1", "members")).Data).GetArrayLength() != 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "Bob was not removed in time.");
            await Task.Delay(50);
        }

        await Say(gateway, room, "one");
        await Say(gateway, room, "two");

        // His client has no place to name: the room had kept nothing when it last heard of it.
        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2);
        Assert.Equal(2, back.Snapshot!.History);
        Assert.Null(back.Snapshot.After);
        Assert.True(back.Snapshot.At > position, $"The snapshot is at {back.Snapshot.At}, not above the client's position {position}.");

        // So the client asks with its place, 0, and gets what it missed.
        RoomReply asked = await gateway.Sync(room, "bob", "b1", back.Incarnation, back.Snapshot.Epoch, position, generation: 2, history: 0);
        Assert.Equal(Wire.Codes.Resynced, asked.Code);
        Assert.Equal(["one", "two"], Texts(asked.Snapshot!.Missed));
    }

    // ---------------------------------------------------------------- storage

    [Fact]
    public async Task History_survives_a_restart_of_the_room()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers("pcounter");
        await Say(gateway, room, "one");
        await Say(gateway, room, "two");
        await gateway.WaitFor("b1", e => e.Count == 2);
        await Reactivate(gateway, room);

        RoomReply back = await gateway.Join(room, "bob", "b1", create: false, generation: 2, incarnation: incarnation, history: 1);
        Assert.Equal(["two"], Texts(back.Snapshot!.Missed));
        Assert.Equal(2, back.Snapshot.History);

        // Positions carry on where the stored history ended.
        await Say(gateway, room, "three");
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["one", "two", "three"], Texts(page.Events));
        Assert.Equal([1L, 2L, 3L], Positions(page.Events));
    }

    [Fact]
    public async Task When_saving_fails_nothing_is_kept_and_the_position_is_not_used_up()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        await Say(gateway, room, "one");
        await gateway.WaitFor("b1", e => e.Count == 1);

        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "say", new SayRequest("lost"));
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        await Say(gateway, room, "two");
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 2);
        Assert.Equal([1L, 2L], bob.Select(e => e.History));
        Assert.Equal(["one", "two"], Texts((await gateway.History(room, "bob")).Events));
    }

    [Fact]
    public async Task A_full_block_is_stored_on_its_own_and_read_back_after_a_restart()
    {
        // Three events of 6,000 bytes fill a block of 16 KiB.
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        for (int i = 1; i <= 7; i++)
        {
            await Say(gateway, room, i.ToString(System.Globalization.CultureInfo.InvariantCulture), pad: 6000);
        }

        Assert.Equal(2, SharedTestStorage.BlockCount("pcounter", room.Id));
        await Reactivate(gateway, room);

        // A page holds 32 KiB: the five newest, then the two before them, across the open block and both stored ones.
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["3", "4", "5", "6", "7"], Texts(page.Events));
        Assert.Equal(3, page.Next);
        RoomReply first = await gateway.History(room, "bob", before: page.Next);
        Assert.Equal(["1", "2"], Texts(first.Events));
        Assert.Null(first.Next);
    }

    [Fact]
    public async Task A_block_that_cannot_be_stored_fails_the_command_and_the_next_one_seals_it()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        await Say(gateway, room, "1", pad: 6000);
        await Say(gateway, room, "2", pad: 6000);

        SharedTestStorage.FailBlockWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "say", new SayRequest("lost", 6000));
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailBlockWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(0, SharedTestStorage.BlockCount("pcounter", room.Id));
        await Say(gateway, room, "3", pad: 6000);
        Assert.Equal(1, SharedTestStorage.BlockCount("pcounter", room.Id));
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["1", "2", "3"], Texts(page.Events));
        Assert.Equal([1L, 2L, 3L], Positions(page.Events));
    }

    [Fact]
    public async Task A_block_left_by_a_save_that_failed_is_written_over()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        await Say(gateway, room, "1", pad: 6000);
        await Say(gateway, room, "2", pad: 6000);

        // The block is stored, then the record that would name it is refused, and the block cannot be deleted
        // either: it stays, named by nothing.
        SharedTestStorage.FailRecordWrites[room.Id] = true;
        SharedTestStorage.FailBlockClears[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "say", new SayRequest("lost", 6000));
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailRecordWrites.TryRemove(room.Id, out _);
            SharedTestStorage.FailBlockClears.TryRemove(room.Id, out _);
        }

        Assert.Equal(1, SharedTestStorage.BlockCount("pcounter", room.Id));

        // The next block has the same number. Storage refuses a write over a state the room has not read, so the
        // room reads it and writes again.
        await Say(gateway, room, "3", pad: 6000);
        Assert.Equal(1, SharedTestStorage.BlockCount("pcounter", room.Id));
        await Reactivate(gateway, room);
        Assert.Equal(["1", "2", "3"], Texts((await gateway.History(room, "bob")).Events));
    }

    [Fact]
    public async Task A_block_stored_by_a_command_whose_save_failed_is_deleted_also_when_it_was_the_rooms_first()
    {
        // The room has kept nothing yet, so its record has no history. One command keeps enough to fill a block.
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        SharedTestStorage.FailRecordWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "say-many", new BurstRequest(3, Pad: 6000));
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailRecordWrites.TryRemove(room.Id, out _);
        }

        // The block was stored before the record was refused. No record names it, so it is taken away at once:
        // a later close would have no history to find it by.
        Assert.Equal(0, SharedTestStorage.BlockCount("pcounter", room.Id));
        Assert.False(SharedTestStorage.HasHistory("pcounter", room.Id));
        Assert.Empty((await gateway.History(room, "bob")).Events!);

        // The room keeps events as if nothing had happened.
        await Say(gateway, room, "one");
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["one"], Texts(page.Events));
        Assert.Equal([1L], Positions(page.Events));
    }

    // A storage provider can save the record and then report a failure, a timeout for one. The block the record
    // names must not be taken away for it.
    [Fact]
    public async Task A_block_is_kept_when_the_save_that_named_it_was_reported_as_failed_but_had_been_saved()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        await Say(gateway, room, "1", pad: 6000);
        await Say(gateway, room, "2", pad: 6000);

        // The third event fills the block. The block is stored, the record that names it is stored, and then the
        // provider says the write failed.
        SharedTestStorage.FailAfterRecordWrites[room.Id] = true;
        try
        {
            RoomReply failed = await gateway.Command(room, "alice", "a1", "say", new SayRequest("3", 6000));
            Assert.Equal(Wire.Codes.NotCommitted, failed.Code);
        }
        finally
        {
            SharedTestStorage.FailAfterRecordWrites.TryRemove(room.Id, out _);
        }

        // The room reloaded the record that is in storage. It names the block, so the block is still there, with the
        // two events that were committed before and the one whose save the room was told had failed.
        Assert.Equal(1, SharedTestStorage.BlockCount("pcounter", room.Id));
        RoomReply page = await gateway.History(room, "bob");
        Assert.Equal(["1", "2", "3"], Texts(page.Events));

        await Reactivate(gateway, room);
        await Say(gateway, room, "4", pad: 6000);
        page = await gateway.History(room, "bob");
        Assert.Equal(["1", "2", "3", "4"], Texts(page.Events));
        Assert.Equal([1L, 2L, 3L, 4L], Positions(page.Events));
    }

    // A kept event for one player is theirs also when they are not in the room at the moment: a member who was
    // removed while away reads it when they come back. Nobody else ever does.
    [Fact]
    public async Task A_private_event_kept_while_its_player_was_out_of_the_room_is_read_by_them_alone_when_they_join()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "note", new WhisperRequest("carol", "for carol"))).Status);

        Assert.Empty((await gateway.History(room, "alice")).Events!);
        Assert.Empty((await gateway.History(room, "bob")).Events!);
        Assert.Equal(Wire.Codes.NotMember, (await gateway.History(room, "carol")).Code);

        await gateway.Join(room, "carol", "c1", create: false);
        Assert.Equal(["for carol"], Texts((await gateway.History(room, "carol")).Events));
        Assert.Empty((await gateway.History(room, "bob")).Events!);
    }

    [Fact]
    public async Task Blocks_that_hold_nothing_readable_are_deleted_and_closing_the_room_deletes_the_rest()
    {
        // This room type reads back ten events. Blocks of three: the first one is past reading at the thirteenth event.
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pshort");
        for (int i = 1; i <= 12; i++)
        {
            await Say(gateway, room, i.ToString(System.Globalization.CultureInfo.InvariantCulture), pad: 6000);
        }

        Assert.Equal(4, SharedTestStorage.BlockCount("pshort", room.Id));
        await Say(gateway, room, "13", pad: 6000);
        Assert.Equal(3, SharedTestStorage.BlockCount("pshort", room.Id));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        Assert.Equal(0, SharedTestStorage.BlockCount("pshort", room.Id));
        Assert.False(SharedTestStorage.Contains("pshort", room.Id));
    }

    [Fact]
    public async Task A_room_that_keeps_nothing_saves_no_history()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("pcounter");
        await gateway.Command(room, "alice", "a1", "add", new AddRequest(1));
        Assert.False(SharedTestStorage.HasHistory("pcounter", room.Id));
        Assert.Equal(0, SharedTestStorage.BlockCount("pcounter", room.Id));

        await Say(gateway, room, "one");
        Assert.True(SharedTestStorage.HasHistory("pcounter", room.Id));
    }
}
