namespace GrainWire.Bench.Tests;

public class DropScheduleTests
{
    private static readonly TimeSpan s_start = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan s_end = TimeSpan.FromSeconds(45);

    [Fact]
    public void A_schedule_drops_distinct_players_inside_the_window_in_time_order()
    {
        IReadOnlyList<PlannedDrop> plan = DropSchedule.Plan(players: 2000, drops: 200, s_start, s_end, seed: 7);

        Assert.Equal(200, plan.Count);
        Assert.Equal(200, plan.Select(drop => drop.Player).Distinct().Count());
        Assert.All(plan, drop => Assert.InRange(drop.Player, 0, 1999));
        Assert.All(plan, drop => Assert.InRange(drop.At, s_start, s_end));
        Assert.Equal(plan.OrderBy(drop => drop.At), plan);
    }

    [Fact]
    public void The_same_seed_gives_the_same_schedule()
    {
        Assert.Equal(DropSchedule.Plan(2000, 200, s_start, s_end, seed: 7), DropSchedule.Plan(2000, 200, s_start, s_end, seed: 7));
    }

    [Fact]
    public void No_drops_make_an_empty_schedule()
    {
        Assert.Empty(DropSchedule.Plan(2000, 0, s_start, s_end, seed: 7));
    }
}
