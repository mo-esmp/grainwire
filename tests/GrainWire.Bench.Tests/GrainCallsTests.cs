using GrainWire.Protocol;

namespace GrainWire.Bench.Tests;

public class GrainCallsTests
{
    [Fact]
    public void The_difference_of_two_readings_is_the_calls_between_them()
    {
        GrainCalls before = new(new Dictionary<string, long> { ["Join"] = 3 });
        GrainCalls after = new(new Dictionary<string, long> { ["Join"] = 5, ["Detach"] = 2 });

        GrainCalls used = after - before;

        Assert.Equal(2, used["Join"]);
        Assert.Equal(2, used["Detach"]);
        Assert.Equal(4, used.Total);
    }

    [Fact]
    public void A_method_never_called_counts_zero()
    {
        Assert.Equal(0, new GrainCalls(new Dictionary<string, long>())["Sync"]);
    }

    [Fact]
    public void Calls_to_the_room_grain_are_counted_by_method()
    {
        GrainCallCounter counter = new();

        counter.Count(typeof(IRoomGrain), "Join");
        counter.Count(typeof(IRoomGrain), "Join");
        counter.Count(typeof(IRoomGrain), "Detach");

        Assert.Equal(2, counter.Read()["Join"]);
        Assert.Equal(1, counter.Read()["Detach"]);
    }

    [Fact]
    public void Calls_to_other_grain_interfaces_are_not_counted()
    {
        GrainCallCounter counter = new();

        counter.Count(typeof(IDisposable), "Join");

        Assert.Empty(counter.Read());
    }
}
