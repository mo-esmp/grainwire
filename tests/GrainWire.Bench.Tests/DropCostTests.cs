namespace GrainWire.Bench.Tests;

public class DropCostTests
{
    private static readonly ProcessCounters s_none = new(0, 0, 0, 0, 0);

    private static PairReading Reading(int drops, long join = 0, long detach = 0, long presence = 0, double siloCpuMs = 0, long lost = 0) =>
        new(drops, new GrainCalls(new Dictionary<string, long> { ["Join"] = join, ["Detach"] = detach }), presence,
            Snapshots: 0, SnapshotBytes: 0, CaughtUp: 0, Lost: lost, Silo: s_none with { CpuMs = siloCpuMs }, Gateways: s_none);

    private static double Value(IReadOnlyList<Figure> figures, string name) => Assert.Single(figures, figure => figure.Name == name).Value;

    [Fact]
    public void A_drops_cost_is_the_difference_from_the_control_divided_by_the_drops()
    {
        IReadOnlyList<Figure> figures = DropCost.PerDrop(Reading(100, join: 300, detach: 300, presence: 700), Reading(0, presence: 100), roomsPerPlayer: 3);

        Assert.Equal(3, Value(figures, "Join per drop"));
        Assert.Equal(1, Value(figures, "Join per room left"));
        Assert.Equal(3, Value(figures, "Detach per drop"));
        Assert.Equal(6, Value(figures, "Grain calls per drop"));
        Assert.Equal(6, Value(figures, "Presence events per drop"));
        Assert.Equal(2, Value(figures, "Presence events per room left"));
    }

    [Fact]
    public void CPU_per_drop_subtracts_the_controls_CPU()
    {
        IReadOnlyList<Figure> figures = DropCost.PerDrop(Reading(200, siloCpuMs: 5000), Reading(0, siloCpuMs: 3000), roomsPerPlayer: 1);

        Assert.Equal(10, Value(figures, "Silo CPU per drop (ms)"));
    }

    [Fact]
    public void Lost_events_per_drop_subtract_what_the_control_lost()
    {
        IReadOnlyList<Figure> figures = DropCost.PerDrop(Reading(10, lost: 25), Reading(0, lost: 5), roomsPerPlayer: 1);

        Assert.Equal(2, Value(figures, "Lost events per drop"));
    }

    [Fact]
    public void A_run_without_drops_reports_no_per_drop_figure()
    {
        Assert.Empty(DropCost.PerDrop(Reading(0), Reading(0), roomsPerPlayer: 1));
    }

    [Fact]
    public void A_surplus_in_one_room_does_not_hide_a_loss_in_another()
    {
        // A command whose reply was lost at a drop can still have committed: its event arrives but was never counted as owed.
        long lost = DropCost.Lost([(Owed: 10, Received: 12), (Owed: 10, Received: 7)]);

        Assert.Equal(3, lost);
    }

    [Fact]
    public void Noise_per_drop_is_the_spread_of_the_controls_divided_by_the_drops()
    {
        Assert.Equal(2, DropCost.NoisePerDrop([5000, 5400, 5200], drops: 200));
        Assert.Equal(0, DropCost.NoisePerDrop([5000], drops: 0));
    }
}
