using GrainWire.Internal;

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
