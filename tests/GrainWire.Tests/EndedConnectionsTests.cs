using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Tests;

public class EndedConnectionsTests
{
    private static readonly DateTimeOffset s_start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_end_covers_the_generation_named_and_older_ones_but_not_a_newer_one()
    {
        EndedConnections ended = new();
        ended.Add(new ConnectionId("tab", 5), s_start);

        Assert.True(ended.Contains(new ConnectionId("tab", 5), s_start));
        Assert.True(ended.Contains(new ConnectionId("tab", 4), s_start));
        Assert.False(ended.Contains(new ConnectionId("tab", 6), s_start));
        Assert.False(ended.Contains(new ConnectionId("other", 5), s_start));
    }

    [Fact]
    public void The_late_end_of_an_older_connection_does_not_hide_the_end_of_a_newer_one()
    {
        EndedConnections ended = new();
        ended.Add(new ConnectionId("tab", 5), s_start);
        ended.Add(new ConnectionId("tab", 4), s_start);

        Assert.True(ended.Contains(new ConnectionId("tab", 5), s_start));
    }

    [Fact]
    public void An_end_is_forgotten_after_its_lifetime_counted_from_the_last_time_it_was_told()
    {
        EndedConnections ended = new();
        DateTimeOffset again = s_start + (EndedConnections.Lifetime / 2);
        ended.Add(new ConnectionId("once", 1), s_start);
        ended.Add(new ConnectionId("twice", 1), s_start);
        ended.Add(new ConnectionId("twice", 1), again);

        DateTimeOffset later = s_start + EndedConnections.Lifetime + TimeSpan.FromTicks(1);
        Assert.False(ended.Contains(new ConnectionId("once", 1), later));
        Assert.False(ended.DropExpired(later));
        Assert.True(ended.Contains(new ConnectionId("twice", 1), later));

        Assert.True(ended.DropExpired(again + EndedConnections.Lifetime + TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void At_the_bound_the_oldest_end_is_forgotten()
    {
        EndedConnections ended = new();
        for (int i = 0; i <= EndedConnections.MaxEntries; i++)
        {
            ended.Add(new ConnectionId("tab" + i, 1), s_start.AddMilliseconds(i));
        }

        DateTimeOffset now = s_start.AddMilliseconds(EndedConnections.MaxEntries);
        Assert.False(ended.Contains(new ConnectionId("tab0", 1), now));
        Assert.True(ended.Contains(new ConnectionId("tab1", 1), now));
        Assert.True(ended.Contains(new ConnectionId("tab" + EndedConnections.MaxEntries, 1), now));
    }

    [Fact]
    public void A_connection_that_is_attached_again_can_end_again()
    {
        EndedConnections ended = new();
        ended.Add(new ConnectionId("tab", 1), s_start);
        ended.Forget("tab");
        Assert.False(ended.Contains(new ConnectionId("tab", 1), s_start));

        // The end it was forgotten for is still waiting for its turn to go, and must not take this one with it.
        ended.Add(new ConnectionId("tab", 1), s_start.AddSeconds(1));
        Assert.False(ended.DropExpired(s_start + EndedConnections.Lifetime + TimeSpan.FromTicks(1)));
        Assert.True(ended.Contains(new ConnectionId("tab", 1), s_start + EndedConnections.Lifetime + TimeSpan.FromTicks(1)));
    }
}
