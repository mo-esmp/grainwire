using System.Reflection;
using System.Runtime.CompilerServices;
using GrainWire.Internal;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Xunit.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// With no listener the room's instruments cost a check. This is a collection of its own that never runs beside
/// another: a listener of another test that picks up this meter would make its instruments record.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MetricsAllocationCollection
{
    public const string Name = "metrics-allocation";
}

[Collection(MetricsAllocationCollection.Name)]
public sealed class MetricsAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void Reporting_allocates_nothing_when_nobody_listens()
    {
        RoomTable table = new();
        using RoomMetrics metrics = new(table);
        RoomSummary summary = new(new FakeGrainContext(new RoomAddress("chess", "r1").ToGrainId()), "chess", stored: false, activeSince: 1);
        table.Add(summary);
        CommandCounts counts = table.CommandsOf("chess", ["move"]);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        // Once first, so that the code is compiled and what it needs is created before the bytes are counted.
        Count(counts, 1);
        Report(metrics, table, summary, started, 1);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Count(counts, 10_000);
        Report(metrics, table, summary, started, 10_000);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.False(metrics.TimesCommands);
        Assert.False(metrics.TimesSaves);
    }

    [Fact]
    public void Reporting_what_the_gateway_does_allocates_nothing_when_nobody_listens()
    {
        using GatewayMetrics metrics = new();
        long arrivedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        ReportGateway(metrics, arrivedAt, 1);

        long before = GC.GetAllocatedBytesForCurrentThread();
        ReportGateway(metrics, arrivedAt, 10_000);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.False(metrics.TimesRequests);
    }

    [Fact]
    public void The_guard_around_the_instruments_allocates_nothing_when_nobody_listens()
    {
        using System.Diagnostics.Metrics.Meter meter = new("allocation-test");
        System.Diagnostics.Metrics.Counter<long> counter = meter.CreateCounter<long>("c");
        System.Diagnostics.Metrics.Histogram<double> histogram = meter.CreateHistogram<double>("h");
        KeyValuePair<string, object?> tag = new("a", "b");
        Guard(counter, histogram, tag, 1);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Guard(counter, histogram, tag, 10_000);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }

    /// <summary>
    /// A room's summary and its entry in the table, measured together as the design means it: 100,000 of them between
    /// two counts of the heap. The activations are made before the first count: Orleans has them anyway.
    /// </summary>
    [Fact]
    public void A_room_costs_at_most_256_bytes_in_the_table()
    {
        const int Rooms = 100_000;
        FakeGrainContext[] contexts = new FakeGrainContext[Rooms];
        for (int i = 0; i < Rooms; i++)
        {
            contexts[i] = new FakeGrainContext(new RoomAddress("chess", $"r{i}").ToGrainId());
        }

        // The heap is that of the whole process: what an earlier test left behind can go between two counts, and make the
        // rooms look smaller than nothing. That spoils one measurement, and the middle one of three is right.
        double[] measured = [BytesPerRoom(contexts), BytesPerRoom(contexts), BytesPerRoom(contexts)];
        output.WriteLine($"Bytes per room in the table: {string.Join(", ", measured.Select(bytes => $"{bytes:F1}"))}");
        double perRoom = measured.Order().ElementAt(1);

        Assert.InRange(perRoom, 1, 256);
    }

    // Not inlined: the table of one measurement is garbage by the next.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double BytesPerRoom(FakeGrainContext[] contexts)
    {
        RoomTable table = new();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        foreach (FakeGrainContext context in contexts)
        {
            table.Add(new RoomSummary(context, "chess", stored: true, activeSince: 1));
        }

        long after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(table);
        GC.KeepAlive(contexts);
        return (after - before) / (double)contexts.Length;
    }

    /// <summary>What a request was before it could be measured: its topic, its payload and the link to the next one.</summary>
    private sealed class PlainRequest(ClientTopic topic, byte[] payload)
    {
        public ClientTopic Topic { get; } = topic;

        public byte[] Payload { get; } = payload;

        public PlainRequest? Next { get; set; }
    }

    [Fact]
    public void A_request_that_nobody_measures_is_no_larger_than_one_that_could_not_be_measured()
    {
        Assert.True(ClientTopic.TryParse("rooms/chess/r1/cmd/move"u8, out ClientTopic topic));
        byte[] payload = [1];

        long plain = BytesOf(() => new PlainRequest(topic, payload));
        long unmeasured = BytesOf(() => new InboundRequest(topic, payload));

        Assert.True(plain > 0);
        Assert.Equal(plain, unmeasured);
    }

    private static long BytesOf(Func<object> create)
    {
        GC.KeepAlive(create());
        long before = GC.GetAllocatedBytesForCurrentThread();
        object created = create();
        long after = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(created);
        return after - before;
    }

    /// <summary>
    /// A local of an async method that is still needed after an await is a field of the object that .NET allocates
    /// when the method waits, for every call and whether or not anybody listens. So the methods that a command and a
    /// save wait in keep nothing of a measurement in a local: the request or the room has it. Delivery waits nowhere.
    /// </summary>
    [Theory]
    [InlineData(typeof(Gateway), "HandleAsync")]
    [InlineData(typeof(RoomGrain<>), "RunCommandAsync")]
    [InlineData(typeof(RoomGrain<>), "CommitAsync")]
    public void A_method_that_waits_keeps_nothing_of_a_measurement_while_it_waits(Type type, string method)
    {
        MethodInfo? found = type.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(found);
        AsyncStateMachineAttribute? machine = found.GetCustomAttribute<AsyncStateMachineAttribute>();
        Assert.NotNull(machine);

        // The compiler names the field of a local x "<x>5__1".
        string[] kept = [.. machine.StateMachineType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => field.Name.Contains(">5__", StringComparison.Ordinal))
            .Select(field => field.Name[1..field.Name.IndexOf('>', StringComparison.Ordinal)])];

        Assert.NotEmpty(kept);
        Assert.DoesNotContain(kept, name => name.Contains("started", StringComparison.OrdinalIgnoreCase)
            || name.Contains("arrived", StringComparison.OrdinalIgnoreCase)
            || name is "outcome" or "roomType" or "commandName");
    }

    private static void Guard(System.Diagnostics.Metrics.Counter<long> counter, System.Diagnostics.Metrics.Histogram<double> histogram,
        KeyValuePair<string, object?> tag, int times)
    {
        for (int i = 0; i < times; i++)
        {
            SafeInstruments.Add(counter, 1, tag);
            SafeInstruments.Add(counter, 1, tag, tag);
            SafeInstruments.Record(histogram, 1.5, tag);
            SafeInstruments.Record(histogram, 1.5, tag, tag);
            SafeInstruments.Record(histogram, 1.5, tag, tag, tag);
        }
    }

    private static void ReportGateway(GatewayMetrics metrics, long arrivedAt, int times)
    {
        for (int i = 0; i < times; i++)
        {
            metrics.Request("chess", "command", Outcomes.Ok, arrivedAt, arrivedAt);
            metrics.RequestRefused("not_joined");
            metrics.ConnectionRefused("bad_client_id");
            metrics.Delivered("chess", 3);
            metrics.BatchesDropped("chess", 1);
            _ = metrics.CountsDroppedBatches;
            _ = metrics.TimesRequests;
        }
    }

    private static void Count(CommandCounts counts, int times)
    {
        for (int i = 0; i < times; i++)
        {
            counts.Of("move").Add(Outcomes.Ok, 10);
            counts.Of("a name a client chose").Add(Outcomes.Rejected, 10);
        }
    }

    private static void Report(RoomMetrics metrics, RoomTable table, RoomSummary summary, long startedAt, int times)
    {
        for (int i = 0; i < times; i++)
        {
            summary.EnterTurn(TurnKind.Command, "move");
            _ = summary.TryGetTurn(out _, out _, out _);
            table.CountCommand(summary, rejected: i % 2 == 0, at: startedAt);
            summary.LeaveTurn();
            _ = summary.TryGetTurn(out _, out _, out _);
            metrics.Created("chess");
            metrics.Closed("chess");
            metrics.Joined("chess");
            metrics.Departed("chess", "kicked");
            metrics.Command("chess", "move", Outcomes.Ok, startedAt);
            metrics.Saved("chess", Outcomes.Error, startedAt);
            metrics.Snapshot("chess", 1_000);
            metrics.Problem("chess", ProblemKind.Save);
            _ = metrics.TimesCommands;
            _ = metrics.TimesSaves;
        }
    }
}
