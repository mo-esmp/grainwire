using GrainWire.Internal;
using GrainWire.Server.Internal;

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
public sealed class MetricsAllocationTests
{
    [Fact]
    public void Reporting_allocates_nothing_when_nobody_listens()
    {
        using RoomMetrics metrics = new(new RoomTable());
        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        // Once first, so that the code is compiled and what it needs is created before the bytes are counted.
        Report(metrics, started, 1);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Report(metrics, started, 10_000);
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
            metrics.BatchDropped("chess/room-1");
            _ = metrics.TimesRequests;
        }
    }

    private static void Report(RoomMetrics metrics, long startedAt, int times)
    {
        for (int i = 0; i < times; i++)
        {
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
