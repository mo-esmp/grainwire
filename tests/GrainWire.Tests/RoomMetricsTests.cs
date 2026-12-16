using System.Diagnostics.Metrics;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// The observable counters that read the table of active rooms. The tests of a class share a silo, and rooms stay
/// active behind them, so each test counts rooms of a room type that no other test of the class uses.
/// </summary>
public class RoomMetricsTests(SingleSiloFixture fixture) : IClassFixture<SingleSiloFixture>
{
    private const string Active = "grainwire.room.active";
    private const string Online = "grainwire.room.members.online";

    private FakeGateway NewGateway() => new(fixture.Node.Grains);

    private static async Task UntilReports(MetricRecorder recorder, string type, double active, double online)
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
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await UntilReports(recorder, "short-grace", active: 1, online: 2);

        await gateway.Detach(room, "b1");
        await UntilReports(recorder, "short-grace", active: 1, online: 1);

        // Bob's grace period runs out: he is removed, and he was not online anyway.
        RoomTable table = fixture.Node.App.Services.GetRequiredService<RoomTable>();
        await Until(() => table.TryGet(room.ToGrainId(), out RoomSummary? s) && s!.Members == 1, "bob to be removed");
        await UntilReports(recorder, "short-grace", active: 1, online: 1);

        await gateway.Command(room, "alice", "a1", "close");
        await UntilReports(recorder, "short-grace", active: 0, online: 0);

        // The type is still reported, as zero: a series that is no longer observed would keep its last value in some exporters.
        foreach (string instrument in new[] { Active, Online })
        {
            Assert.Contains(recorder.Of(instrument), m => m.Value == 0 && m.Tags["grainwire.room.type"] == "short-grace");
        }
    }

    [Fact]
    public async Task Both_instruments_are_published_when_the_silo_has_started_and_before_any_room_exists()
    {
        await using TestNode own = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);
        using MetricRecorder recorder = new(own.App.Services, RoomMetrics.MeterName);

        Assert.Contains(Active, recorder.Published);
        Assert.Contains(Online, recorder.Published);
        recorder.Observe();
        Assert.Empty(recorder.Of(Active));
        Assert.Empty(recorder.Of(Online));
    }

    [Fact]
    public async Task A_silo_without_AddGrainWire_reports_all_its_rooms_through_one_meter()
    {
        int activeInstruments = 0;
        double active = 0;
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RoomMetrics.MeterName && instrument.Meter.Scope is null)
            {
                if (instrument.Name == Active)
                {
                    Interlocked.Increment(ref activeInstruments);
                }

                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) =>
        {
            if (instrument.Name == Active)
            {
                active += value;
            }
        });
        listener.Start();

        TestClusterInfo cluster = new();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.UseOrleans(silo => silo.UseLocalhostClustering(cluster.PrimarySiloPort, Ports.Next(), null, cluster.ClusterId, cluster.ClusterId));
        using IHost host = builder.Build();
        await host.StartAsync();
        try
        {
            FakeGateway gateway = new(host.Services.GetRequiredService<IGrainFactory>());
            await gateway.Join(Rooms.New("counter"), "alice", "a1");
            await gateway.Join(Rooms.New("counter"), "bob", "b1");

            listener.RecordObservableInstruments();
            Assert.Equal(1, activeInstruments);
            Assert.Equal(2, active);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task A_member_who_is_kicked_while_online_is_no_longer_counted()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await UntilReports(recorder, "counter", active: 1, online: 2);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "kick", new TargetRequest("bob"))).Status);

        await UntilReports(recorder, "counter", active: 1, online: 1);
    }

    [Fact]
    public async Task A_failed_save_leaves_the_online_count_as_it_was()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await UntilReports(recorder, "pcounter", active: 1, online: 2);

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

        await UntilReports(recorder, "pcounter", active: 1, online: 2);
    }

    [Fact]
    public async Task Two_hosts_in_one_process_report_only_their_own_rooms()
    {
        // Two hosts of their own: the class's shared silo has rooms that other tests left active, of every type.
        await using TestNode first = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);
        await using TestNode other = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);
        using MetricRecorder mine = new(first.App.Services, RoomMetrics.MeterName);
        using MetricRecorder theirs = new(other.App.Services, RoomMetrics.MeterName);

        await new FakeGateway(other.Grains).Join(Rooms.New("counter"), "alice", "a1");

        await UntilReports(theirs, "counter", active: 1, online: 1);
        mine.Observe();
        Assert.Equal(0, mine.Sum(Active));
        Assert.Equal(0, mine.Sum(Online));
    }
}
