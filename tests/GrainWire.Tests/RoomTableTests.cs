using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>The table of the rooms active on a silo: which rooms are in it, and when they enter and leave.</summary>
public class RoomTableTests(SingleSiloFixture fixture) : IClassFixture<SingleSiloFixture>
{
    private RoomTable Table => fixture.Node.App.Services.GetRequiredService<RoomTable>();

    private FakeGateway NewGateway() => new(fixture.Node.Grains);

    private bool InTable(RoomAddress room) => Table.TryGet(room.ToGrainId(), out _);

    [Fact]
    public async Task A_created_room_is_in_the_table_and_a_probe_for_a_missing_one_is_not()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);

        Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? summary));
        Assert.Equal("counter", summary!.RoomType);
        Assert.Equal(room.Id, summary.RoomId);
        Assert.Equal(room.ToGrainId(), summary.Id);
        Assert.False(summary.Stored);
        Assert.False(summary.Creating);
        Assert.Equal(1, summary.Members);
        Assert.Equal(1, summary.Online);
        Assert.Contains(summary, Table.Rooms);

        RoomAddress missingForJoin = Rooms.New("counter");
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(missingForJoin, "alice", "a1", create: false)).Code);
        Assert.False(InTable(missingForJoin));

        RoomAddress missingForCommand = Rooms.New("counter");
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Command(missingForCommand, "alice", "a1", "add", new AddRequest(1))).Code);
        Assert.False(InTable(missingForCommand));
    }

    [Theory]
    [InlineData("counter", "create-denied")]
    [InlineData("counter", "create-throws")]
    [InlineData("counter", "join-rejected")]
    [InlineData("pcounter", "save-fails")]
    public async Task A_refused_creation_leaves_the_table(string type, string how)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        CreateOptions? options = how switch
        {
            "create-denied" => new CreateOptions(Deny: true),
            "create-throws" => new CreateOptions(Throw: true),
            _ => null,
        };
        JoinOptions? data = how == "join-rejected" ? new JoinOptions(Deny: true) : null;

        if (how == "save-fails")
        {
            SharedTestStorage.FailWrites[room.Id] = true;
        }

        try
        {
            RoomReply reply = await gateway.Join(room, "alice", "a1", options: options, data: data);
            Assert.NotEqual(ReplyStatus.Ok, reply.Status);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.False(InTable(room));
    }

    [Fact]
    public async Task A_room_whose_OnCreate_hangs_is_in_the_table_as_being_created_and_is_not_counted_as_active()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("open");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CounterRoomBase.HeldCreations[room.Id] = release;
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        (string, string) type = ("grainwire.room.type", "open");
        try
        {
            Task<RoomReply> join = gateway.Join(room, "alice", "a1", options: new CreateOptions(Hold: true));
            await Until(() => InTable(room), "the room to be listed while it is being created");

            Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? summary));
            Assert.True(summary!.Creating);
            recorder.Observe();
            Assert.Equal(0, recorder.Sum("grainwire.room.active", type));
            Assert.Equal(0, recorder.Sum("grainwire.room.members.online", type));

            release.SetResult();
            Assert.Equal(ReplyStatus.Ok, (await join.WaitAsync(TimeSpan.FromSeconds(15))).Status);

            Assert.False(summary.Creating);
            recorder.Observe();
            Assert.Equal(1, recorder.Sum("grainwire.room.active", type));
            Assert.Equal(1, recorder.Sum("grainwire.room.members.online", type));
        }
        finally
        {
            release.TrySetResult();
            CounterRoomBase.HeldCreations.TryRemove(room.Id, out _);
        }
    }

    [Theory]
    [InlineData("counter")]
    [InlineData("pcounter")]
    public async Task A_room_leaves_the_table_when_it_closes(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        await gateway.Join(room, "alice", "a1");
        Assert.True(InTable(room));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);

        await Until(() => !InTable(room), "the closed room to leave the table");
    }

    [Fact]
    public async Task A_room_leaves_the_table_when_it_deactivates()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        await gateway.Join(room, "alice", "a1");
        Assert.True(InTable(room));
        Assert.True(Table.TryGet(room.ToGrainId(), out RoomSummary? summary));
        Assert.True(summary!.Stored);

        await gateway.Command(room, "alice", "a1", "deactivate");

        await Until(() => !InTable(room), "the deactivated room to leave the table");
    }

    [Fact]
    public async Task A_room_leaves_the_table_when_its_last_member_leaves_it_empty_in_memory()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("quick");
        await gateway.Join(room, "alice", "a1");
        Assert.True(InTable(room));

        await gateway.Detach(room, "a1");

        await Until(() => !InTable(room), "the empty room to leave the table once the grace period ran out");
    }

    [Fact]
    public async Task A_room_leaves_the_table_when_OnActivateAsync_throws()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("fails-to-activate");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        Assert.True(InTable(room));
        await gateway.Command(room, "alice", "a1", "deactivate");
        await Until(() => !InTable(room), "the first activation to leave the table");

        // The second activation finds the saved room and lists it, and then fails to activate.
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.Command(room, "alice", "a1", "add", new AddRequest(1)).WaitAsync(TimeSpan.FromSeconds(30)));

        await Until(() => !InTable(room), "the activation that failed to leave the table");
    }

    [Fact]
    public void Reading_the_rooms_does_not_copy_the_table()
    {
        const int Rooms = 10_000;
        RoomTable table = new();
        for (int i = 0; i < Rooms; i++)
        {
            table.Add(new RoomSummary(new FakeGrainContext(new RoomAddress("counter", $"r{i}").ToGrainId()), "counter", stored: false, activeSince: 0));
        }

        Assert.Equal(Rooms, Count(table));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int read = Count(table);
        long after = GC.GetAllocatedBytesForCurrentThread();

        // A copy holds a reference for each room, 8 bytes of it or more.
        Assert.Equal(Rooms, read);
        Assert.InRange(after - before, 0, 1_000);
    }

    private static int Count(RoomTable table)
    {
        int count = 0;
        foreach (RoomSummary _ in table.Rooms)
        {
            count++;
        }

        return count;
    }

    [Fact]
    public void A_room_that_moves_to_another_activation_keeps_the_newer_summary()
    {
        RoomTable table = new();
        GrainId id = new RoomAddress("counter", "moving").ToGrainId();
        RoomSummary older = new(new FakeGrainContext(id), "counter", stored: true, activeSince: 0);
        RoomSummary newer = new(new FakeGrainContext(id), "counter", stored: true, activeSince: 0);

        table.Add(older);
        table.Add(newer);
        table.Remove(older);

        Assert.True(table.TryGet(id, out RoomSummary? found));
        Assert.Same(newer, found);

        table.Remove(newer);
        Assert.False(table.TryGet(id, out _));
        Assert.Empty(table.Rooms);
    }
}
