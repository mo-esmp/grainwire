namespace GrainWire.Bench.Tests;

public class DropsOptionsTests
{
    private static readonly DropsOptions s_defaults = new();

    [Fact]
    public void The_defaults_have_no_problem_and_make_1000_rooms_and_200_drops()
    {
        Assert.Null(s_defaults.Problem());
        Assert.Equal(1000, s_defaults.Rooms);
        Assert.Equal(200, s_defaults.Drops);
        Assert.Equal(2200, s_defaults.Connections);
    }

    [Fact]
    public void Players_that_do_not_fill_whole_rooms_are_refused()
    {
        Assert.NotNull((s_defaults with { Members = 3 }).Problem());
    }

    [Fact]
    public void An_odd_number_of_players_is_refused()
    {
        Assert.NotNull((s_defaults with { Players = 1999, Members = 1999 }).Problem());
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    public void A_drop_fraction_outside_0_to_1_is_refused(double fraction)
    {
        Assert.NotNull((s_defaults with { DropFraction = fraction }).Problem());
    }

    [Fact]
    public void A_run_too_short_for_its_drops_is_refused()
    {
        Assert.NotNull((s_defaults with { Seconds = 20, DropSeconds = 5 }).Problem());
    }

    [Fact]
    public void Rooms_larger_than_the_players_are_refused()
    {
        Assert.NotNull((s_defaults with { Players = 40, Members = 50 }).Problem());
    }

    [Theory]
    [InlineData(5000, 6)]
    [InlineData(40, 5)]
    public void The_window_starts_a_second_after_the_first_period_and_never_before_five_seconds(int periodMs, int startSeconds)
    {
        DropsOptions options = s_defaults with { PeriodMs = periodMs };
        Assert.Equal(TimeSpan.FromSeconds(startSeconds), options.WindowStart);
        Assert.Equal(TimeSpan.FromSeconds(60 - 5 - 10), options.WindowEnd);
    }
}
