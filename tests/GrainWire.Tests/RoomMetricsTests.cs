using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests;

/// <summary>The observable counters that read the table of active rooms.</summary>
public class RoomMetricsTests(SingleSiloFixture fixture) : IClassFixture<SingleSiloFixture>
{
    private const string Active = "grainwire.room.active";
    private const string Online = "grainwire.room.members.online";

    private FakeGateway NewGateway() => new(fixture.Node.Grains);

    private static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }

    private static async Task Until(MetricRecorder recorder, string type, double active, double online)
    {
        (string, string) tag = ("grainwire.room.type", type);
        await Until(() =>
        {
            recorder.Observe();
            return recorder.Sum(Active, tag) == active && recorder.Sum(Online, tag) == online;
        }, $"{active} active rooms and {online} online members of type {type}");
    }

    [Fact]
    public async Task Active_rooms_and_online_members_are_reported_by_room_type()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("short-grace");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        Assert.All([Active, Online], name => Assert.Empty(recorder.Of(name)));

        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await Until(recorder, "short-grace", active: 1, online: 2);

        await gateway.Detach(room, "b1");
        await Until(recorder, "short-grace", active: 1, online: 1);

        // Bob's grace period runs out: he is removed, and he was not online anyway.
        RoomTable table = fixture.Node.App.Services.GetRequiredService<RoomTable>();
        await Until(() => table.TryGet(room.ToGrainId(), out RoomSummary? s) && s!.Members == 1, "bob to be removed");
        await Until(recorder, "short-grace", active: 1, online: 1);

        await gateway.Command(room, "alice", "a1", "close");
        await Until(recorder, "short-grace", active: 0, online: 0);
    }

    [Fact]
    public async Task A_member_who_is_kicked_while_online_is_no_longer_counted()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await Until(recorder, "counter", active: 1, online: 2);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "kick", new TargetRequest("bob"))).Status);

        await Until(recorder, "counter", active: 1, online: 1);
    }

    [Fact]
    public async Task A_failed_save_leaves_the_online_count_as_it_was()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await Until(recorder, "pcounter", active: 1, online: 2);

        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Code);

            // A third member who joins and cannot be saved is gone again, and was never counted for good.
            Assert.NotEqual(ReplyStatus.Ok, (await gateway.Join(room, "carol", "c1", create: false)).Status);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        await Until(recorder, "pcounter", active: 1, online: 2);
    }

    [Fact]
    public async Task Two_hosts_in_one_process_report_only_their_own_rooms()
    {
        await using TestNode other = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);
        using MetricRecorder mine = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        using MetricRecorder theirs = new(other.App.Services, RoomMetrics.MeterName);

        await new FakeGateway(other.Grains).Join(Rooms.New("counter"), "alice", "a1");

        await Until(theirs, "counter", active: 1, online: 1);
        mine.Observe();
        Assert.Equal(0, mine.Sum(Active));
        Assert.Equal(0, mine.Sum(Online));
    }
}
