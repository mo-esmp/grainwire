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
    public async Task A_room_whose_creation_was_stored_and_reported_as_failed_is_counted_once_its_creator_has_joined_again()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pshort");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        // The storage provider saves the record and then reports a failure, as after a timeout.
        SharedTestStorage.FailAfterRecordWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Join(room, "alice", "a1")).Code);
        }
        finally
        {
            SharedTestStorage.FailAfterRecordWrites.TryRemove(room.Id, out _);
        }

        // The record is stored and alice is a member in it: her second join creates nothing.
        Assert.Equal(Wire.Codes.Joined, (await gateway.Join(room, "alice", "a1")).Code);

        await UntilReports(recorder, "pshort", active: 1, online: 1);

        // Both joins were answered, one as not committed and one as no creation: neither counts the room as created.
        Assert.Equal(0, recorder.Sum("grainwire.room.created", (Type, "pshort")));
    }

    [Fact]
    public async Task The_creator_of_a_room_that_could_not_be_stored_is_counted_once_after_creating_it_again()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pmetrics");
        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Join(room, "alice", "a1")).Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        // Nothing is stored, so this join creates the room.
        Assert.Equal(Wire.Codes.Created, (await gateway.Join(room, "alice", "a1")).Code);

        RoomTable table = fixture.Node.App.Services.GetRequiredService<RoomTable>();
        await Until(() => table.TryGet(room.ToGrainId(), out RoomSummary? summary) && summary is { Members: 1, Online: 1 },
            "one member who is online");

        // The room ends inside its test, so that nothing of it is counted later in the numbers of another.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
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

    private const string Duration = "grainwire.room.command.duration";
    private const string Problems = "grainwire.room.problems";
    private const string Type = "grainwire.room.type";

    private static (string, string) Command(string name) => ("grainwire.command", name);

    private static (string, string) Outcome(string outcome) => ("grainwire.outcome", outcome);

    private static (string, string) Kind(string kind) => ("grainwire.problem.kind", kind);

    private static (string, string) Reason(string reason) => ("grainwire.departure.reason", reason);

    [Fact]
    public async Task One_scripted_run_gives_every_instrument_its_value_and_tags()
    {
        // A stored room with a short grace period and the default lease: renewing alice's lease while carol's grace
        // runs out would make the test depend on how long the process pauses.
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pshort-grace");
        (string, string) type = (Type, "pshort-grace");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        List<int> viewSizes = [];

        RoomReply alice = await gateway.Join(room, "alice", "a1");
        viewSizes.Add(alice.Snapshot!.View!.Length);
        RoomReply bob = await gateway.Join(room, "bob", "b1", create: false);
        viewSizes.Add(bob.Snapshot!.View!.Length);

        // The same member again, from another connection, is no new member.
        RoomReply again = await gateway.Join(room, "bob", "b2", create: false);
        viewSizes.Add(again.Snapshot!.View!.Length);
        Assert.Equal(1, recorder.Sum("grainwire.room.created", type));
        Assert.Equal(2, recorder.Sum("grainwire.room.joins", type));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
        Assert.Equal(ReplyStatus.Rejected, (await gateway.Command(room, "alice", "a1", "add-then-reject", new AddRequest(1))).Status);
        Assert.Equal(Wire.Codes.HandlerError, (await gateway.Command(room, "alice", "a1", "add-then-throw", new AddRequest(1))).Code);

        SharedTestStorage.FailWrites[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
        }

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "kick", new TargetRequest("bob"))).Status);

        RoomReply carol = await gateway.Join(room, "carol", "c1", create: false);
        viewSizes.Add(carol.Snapshot!.View!.Length);
        await gateway.Detach(room, "c1");
        await Until(() => recorder.Sum("grainwire.room.departures", type, Reason("grace_expired")) == 1, "carol's grace period to run out");

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);

        Assert.Equal(1, recorder.Sum("grainwire.room.created", type));
        Assert.Equal(3, recorder.Sum("grainwire.room.joins", type));
        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type, Reason("kicked")));
        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type, Reason("grace_expired")));
        Assert.Equal(2, recorder.Sum("grainwire.room.departures", type));
        Assert.Equal(1, recorder.Sum("grainwire.room.closed", type));

        Assert.Equal(1, recorder.Count(Duration, type, Command("add"), Outcome("ok")));
        Assert.Equal(1, recorder.Count(Duration, type, Command("add"), Outcome("error")));
        Assert.Equal(1, recorder.Count(Duration, type, Command("add-then-reject"), Outcome("rejected")));
        Assert.Equal(1, recorder.Count(Duration, type, Command("add-then-throw"), Outcome("error")));
        Assert.Equal(1, recorder.Count(Duration, type, Command("kick"), Outcome("ok")));
        Assert.Equal(1, recorder.Count(Duration, type, Command("close"), Outcome("ok")));
        Assert.Equal(6, recorder.Count(Duration, type));
        Assert.All(recorder.Of(Duration).Where(m => m.Tags[Type] == "pshort-grace"), m => Assert.True(m.Value >= 0));

        Assert.True(recorder.Count("grainwire.room.save.duration", type, Outcome("ok")) >= 1);
        Assert.Equal(1, recorder.Count("grainwire.room.save.duration", type, Outcome("error")));

        // Every snapshot built for a join, in the order they were built.
        Assert.Equal(viewSizes, recorder.Of("grainwire.room.snapshot.size").Where(m => m.Tags[Type] == "pshort-grace").Select(m => (int)m.Value));

        Assert.Equal(1, recorder.Sum(Problems, type, Kind("command")));
        Assert.Equal(1, recorder.Sum(Problems, type, Kind("save")));
        Assert.Equal(2, recorder.Sum(Problems, type));
    }

    [Fact]
    public async Task A_command_without_a_declared_handler_is_reported_as_OTHER()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("open");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "double")).Status);

        Assert.Equal(1, recorder.Count(Duration, (Type, "open"), Command("_OTHER"), Outcome("ok")));
        Assert.DoesNotContain(recorder.Of(Duration), m => m.Tags["grainwire.command"] == "double");
    }

    [Theory]
    [InlineData("forbidden role")]
    [InlineData("unknown name")]
    [InlineData("not a member")]
    [InlineData("stale room")]
    [InlineData("repeated id")]
    public async Task A_command_refused_before_it_runs_is_not_timed(string case_)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("tiny");
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        RoomReply first = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once");
        Assert.Equal(ReplyStatus.Ok, first.Status);
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        RoomReply refused = case_ switch
        {
            "forbidden role" => await gateway.Command(room, "bob", "b1", "kick", new TargetRequest("alice")),
            "unknown name" => await gateway.Command(room, "alice", "a1", "no-such-command"),
            "not a member" => await gateway.Command(room, "carol", "c1", "add", new AddRequest(1)),
            "stale room" => await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), incarnation: "another"),
            _ => await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "once"),
        };

        // The repeated command is answered from what the room remembers, and is no refusal.
        Assert.Equal(case_ == "repeated id", refused.Status == ReplyStatus.Ok);
        Assert.Equal(0, recorder.Count(Duration, (Type, "tiny")));
        Assert.Equal(0, recorder.Count(Problems, (Type, "tiny")));
    }

    [Fact]
    public async Task A_room_whose_snapshot_fails_counts_a_problem_and_logs_it()
    {
        LogCapture log = new("GrainWire.Tests.Support.BadSnapshot");
        await using TestNode own = await TestNode.StartSiloWithGateway(new TestClusterInfo(), primary: true, services: log.AddTo);
        using MetricRecorder recorder = new(own.App.Services, RoomMetrics.MeterName);
        FakeGateway gateway = new(own.Grains);

        // The caller still gets the exception: what the client is told stays as it was.
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.Join(Rooms.New("bad-snapshot"), "alice", "a1"));

        Assert.Equal(1, recorder.Sum(Problems, (Type, "bad-snapshot"), Kind("snapshot")));
        Assert.Equal(1, recorder.Sum(Problems, (Type, "bad-snapshot")));
        LogEntry entry = Assert.Single(log.Entries(), e => e.Level == LogLevel.Error);
        Assert.Equal(typeof(InvalidOperationException).FullName, entry.ExceptionType);
    }

    [Fact]
    public async Task An_unreadable_payload_is_a_rejected_command_and_no_problem_in_a_stored_room_without_a_copy_to_restore()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("payload-none");
        await gateway.Join(room, "alice", "a1");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        RoomReply reply = await gateway.Command(room, "alice", "a1", "anything", "nonsense");

        // The room reloaded and dropped the operation, which is no error of the room's.
        Assert.Equal(Wire.Codes.BadPayload, reply.Code);
        Assert.Equal(1, recorder.Count(Duration, (Type, "payload-none"), Command("_OTHER"), Outcome("rejected")));
        Assert.Equal(0, recorder.Count(Problems, (Type, "payload-none")));
    }

    [Fact]
    public async Task A_block_of_remembered_commands_that_cannot_be_written_is_a_save_problem_each_time_and_not_twice_when_it_fails_the_command()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter-small-dedup");
        (string, string) type = (Type, "pcounter-small-dedup");
        await gateway.Join(room, "alice", "a1");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        SharedTestStorage.FailDedupBlockWrites[room.Id] = true;
        try
        {
            // The open block holds 128 commands: the 129th is the first that would seal it.
            for (int i = 0; i < CommandDedupLog.BlockCommands; i++)
            {
                Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: $"c{i}")).Status);
            }

            Assert.Equal(0, recorder.Sum(Problems, type, Kind("save")));
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: "c128")).Status);
            Assert.Equal(1, recorder.Sum(Problems, type, Kind("save")));
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "touch", commandId: "c129")).Status);
            Assert.Equal(2, recorder.Sum(Problems, type, Kind("save")));

            // Up to four blocks' worth commit; the next one fails, and its failed write is counted once.
            for (int i = CommandDedupLog.BlockCommands + 2; i < CommandDedupLog.MaxUnsealedBlocks * CommandDedupLog.BlockCommands; i++)
            {
                await gateway.Command(room, "alice", "a1", "touch", commandId: $"c{i}");
            }

            double before = recorder.Sum(Problems, type, Kind("save"));
            RoomReply refused = await gateway.Command(room, "alice", "a1", "touch", commandId: "past-the-ceiling");
            Assert.Equal(Wire.Codes.NotCommitted, refused.Code);
            Assert.Equal(before + 1, recorder.Sum(Problems, type, Kind("save")));
            Assert.Equal(1, recorder.Count(Duration, type, Command("touch"), Outcome("error")));
        }
        finally
        {
            SharedTestStorage.FailDedupBlockWrites.TryRemove(room.Id, out _);
        }
    }

    public static TheoryData<string> AllCodes()
    {
        TheoryData<string> codes = [];
        foreach (System.Reflection.FieldInfo field in typeof(Wire.Codes).GetFields())
        {
            codes.Add((string)field.GetRawConstantValue()!);
        }

        return codes;
    }

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void Each_outcome_is_what_the_reply_means(string code)
    {
        bool failure = code is Wire.Codes.HandlerError or Wire.Codes.NotCommitted or Wire.Codes.Unavailable;

        Assert.Equal("ok", Outcomes.Of(RoomReply.Ok(code)));
        // A rejection is the room's answer whatever code the app gave it; only a failed reply can be an error.
        Assert.Equal("rejected", Outcomes.Of(RoomReply.Rejected(code)));
        Assert.Equal(failure ? "error" : "rejected", Outcomes.Of(RoomReply.Error(code)));
    }

    [Fact]
    public async Task A_listener_that_throws_changes_nothing_for_the_room()
    {
        await using TestNode own = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);
        IMeterFactory factory = own.App.Services.GetRequiredService<IMeterFactory>();
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RoomMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        int calls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("listener");
        });
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("listener");
        });
        listener.Start();
        FakeGateway gateway = new(own.Grains);
        RoomAddress room = Rooms.New("pcounter");

        Assert.Equal(Wire.Codes.Created, (await gateway.Join(room, "alice", "a1")).Code);
        Assert.Equal(Wire.Codes.Joined, (await gateway.Join(room, "bob", "b1", create: false)).Code);
        RoomReply added = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
        Assert.Equal(ReplyStatus.Ok, added.Status);
        await gateway.WaitFor("b1", e => e.Any(d => d.Type == "changed"));

        // The stored record holds the change: the room is loaded from storage again.
        using SharedTestStorage.RecordReads reads = SharedTestStorage.CountRecordReads(room.Id);
        await gateway.Command(room, "alice", "a1", "deactivate");
        await gateway.Command(room, "alice", "a1", "add", new AddRequest(0));
        await Until(() => reads.Count > 0, "the room to be loaded from storage again");
        RoomReply value = await gateway.Command(room, "alice", "a1", "add", new AddRequest(0));
        Assert.Equal(5, FakeGateway.Read<int>(value.Data));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "kick", new TargetRequest("bob"))).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);

        // The listener did hear the room, and threw each time: the test is not passing for a listener that heard nothing.
        Assert.True(Volatile.Read(ref calls) > 0);
    }

    private static async Task UntilCounted(string what, Func<double> count, double expected)
    {
        await Until(() => count() == expected, $"{expected} {what}");
    }

    [Theory]
    [InlineData("OnCreate")]
    [InlineData("OnJoin")]
    [InlineData("OnRejoin")]
    [InlineData("OnPresenceChanged")]
    [InlineData("OnPlayerLeft")]
    [InlineData("OnDeadline")]
    public async Task A_hook_that_throws_is_counted_as_a_hook_problem_once(string hook)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("hooky");
        (string, string) type = (Type, "hooky");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        if (hook == "OnCreate")
        {
            HookyRoom.Failing[room.Id] = hook;
            await gateway.Join(room, "alice", "a1");
        }
        else
        {
            await gateway.Join(room, "alice", "a1");
            await gateway.Join(room, "bob", "b1", create: false);
            HookyRoom.Failing[room.Id] = hook;
            switch (hook)
            {
                case "OnJoin":
                    await gateway.Join(room, "carol", "c1", create: false);
                    break;
                case "OnRejoin":
                    await gateway.Join(room, "bob", "b2", create: false);
                    break;
                case "OnPresenceChanged":
                case "OnPlayerLeft":
                    // The hook of a presence change runs for the detach; the one of a departure when the grace period ends.
                    await gateway.Detach(room, "b1");
                    break;
                default:
                    await gateway.Command(room, "alice", "a1", "schedule", new DelayRequest(20));
                    break;
            }
        }

        await UntilCounted($"hook problems for {hook}", () => recorder.Sum(Problems, type, Kind("hook")), 1);
        Assert.Equal(1, recorder.Sum(Problems, type));

        // Ends the room, and with it the grace period or the deadline that is still to come: nothing of this case
        // can be counted after the test, in the numbers of another. A room whose creation failed does not exist.
        if (hook != "OnCreate")
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        }
    }

    [Fact]
    public async Task Work_that_fails_through_ExecuteAsync_is_counted_as_an_execute_problem()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("hooky");
        (string, string) type = (Type, "hooky");
        await gateway.Join(room, "alice", "a1");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "execute-fail")).Status);

        await UntilCounted("execute problems", () => recorder.Sum(Problems, type, Kind("execute")), 1);
        Assert.Equal(1, recorder.Sum(Problems, type));

        // The room ends inside its test, so that nothing of it is counted later in the numbers of another.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task A_saved_state_that_cannot_be_read_back_after_a_failed_save_is_counted_as_a_reload_problem()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pmetrics");
        (string, string) type = (Type, "pmetrics");
        await gateway.Join(room, "alice", "a1");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        SharedTestStorage.FailWrites[room.Id] = true;
        SharedTestStorage.FailRecordReads[room.Id] = true;
        try
        {
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Code);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
            SharedTestStorage.FailRecordReads.TryRemove(room.Id, out _);
        }

        Assert.Equal(1, recorder.Sum(Problems, type, Kind("reload")));
        Assert.Equal(1, recorder.Sum(Problems, type, Kind("save")));
        Assert.Equal(2, recorder.Sum(Problems, type));
    }

    [Fact]
    public async Task A_block_of_kept_events_that_cannot_be_written_is_counted_as_a_save_problem()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pmetrics");
        (string, string) type = (Type, "pmetrics");
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await gateway.Command(room, "alice", "a1", "say", new SayRequest("1", 6000));
        await gateway.Command(room, "alice", "a1", "say", new SayRequest("2", 6000));
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        SharedTestStorage.FailBlockWrites[room.Id] = true;
        try
        {
            // The third event does not fit in the open block: sealing it is the write that fails.
            Assert.Equal(Wire.Codes.NotCommitted, (await gateway.Command(room, "alice", "a1", "say", new SayRequest("3", 6000))).Code);
        }
        finally
        {
            SharedTestStorage.FailBlockWrites.TryRemove(room.Id, out _);
        }

        Assert.True(recorder.Sum(Problems, type, Kind("save")) >= 1);
        Assert.Equal(recorder.Sum(Problems, type), recorder.Sum(Problems, type, Kind("save")));

        // The room ends inside its test, so that nothing of it is counted later in the numbers of another.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task An_in_memory_room_whose_last_member_ran_out_of_grace_counts_one_departure_and_one_close()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("hooky");
        (string, string) type = (Type, "hooky");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        await gateway.Join(room, "alice", "a1");

        await gateway.Detach(room, "a1");

        await UntilCounted("closed rooms", () => recorder.Sum("grainwire.room.closed", type), 1);
        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type, Reason("grace_expired")));
        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type));
    }

    [Fact]
    public async Task A_member_the_room_removes_counts_as_a_departure_with_the_reason_removed()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("hooky");
        (string, string) type = (Type, "hooky");
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "remove", new TargetRequest("bob"))).Status);

        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type, Reason("removed")));
        Assert.Equal(1, recorder.Sum("grainwire.room.departures", type));

        // The room ends inside its test, so that nothing of it is counted later in the numbers of another.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
    }

    [Fact]
    public async Task A_rejected_command_whose_commit_fails_on_its_own_is_an_error()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pnone-presence");
        await gateway.Join(room, "alice", "a1");
        await gateway.Detach(room, "a1");
        using MetricRecorder recorder = new(fixture.Node.App.Services, RoomMetrics.MeterName);
        PresenceThrowingRoom.Throwing[room.Id] = true;
        try
        {
            // The command comes from a connection the room does not know, so it brings alice online, and the hook
            // that runs for that fails in the commit, after the handler had rejected the command.
            RoomReply reply = await gateway.Command(room, "alice", "a2", "add-then-reject", new AddRequest(1));

            Assert.Equal("custom-code", reply.Code);
        }
        finally
        {
            PresenceThrowingRoom.Throwing.TryRemove(room.Id, out _);
        }

        Assert.Equal(1, recorder.Count(Duration, (Type, "pnone-presence"), Command("add-then-reject"), Outcome("error")));
    }
}
