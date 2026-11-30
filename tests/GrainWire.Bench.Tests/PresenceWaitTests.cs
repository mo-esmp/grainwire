namespace GrainWire.Bench.Tests;

public class PresenceWaitTests
{
    [Fact]
    public void A_wait_that_saw_every_message_says_when_the_last_one_arrived()
    {
        PresenceWait wait = new(TimeSpan.FromSeconds(4.94), Arrived: 499_500, Expected: 499_500, TimedOut: false);

        Assert.True(wait.Complete);
        Assert.Equal(0, wait.Missing);
        Assert.Equal("all of them arrived, the last 4.9 s after the last join", wait.ToString());
    }

    [Fact]
    public void A_quiet_inbox_with_messages_missing_is_not_a_complete_delivery()
    {
        PresenceWait wait = new(TimeSpan.FromSeconds(0.2), Arrived: 4_934, Expected: 4_950, TimedOut: false);

        Assert.False(wait.Complete);
        Assert.Equal(16, wait.Missing);
        Assert.Equal("4,934 arrived, the last 0.2 s after the last join, and 16 never came", wait.ToString());
    }

    [Fact]
    public void A_wait_that_ran_out_says_so_and_is_not_a_delivery_time()
    {
        PresenceWait wait = new(TimeSpan.FromMinutes(2), Arrived: 300, Expected: 4_950, TimedOut: true);

        Assert.False(wait.Complete);
        Assert.Equal("300 had arrived after 120 s, when the wait ended with 4,650 still missing", wait.ToString());
    }

    [Fact]
    public async Task Waiting_for_nothing_ends_at_once_and_is_complete()
    {
        PresenceWait wait = await BenchClient.WaitForPresenceAsync(BenchClient.PresenceReceived, expected: 0, quiet: TimeSpan.FromSeconds(30), limit: TimeSpan.FromSeconds(30))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(wait.Complete);
        Assert.False(wait.TimedOut);
    }

    [Fact]
    public async Task Waiting_for_messages_that_never_come_ends_after_the_quiet_time_and_reports_them_missing()
    {
        PresenceWait wait = await BenchClient.WaitForPresenceAsync(BenchClient.PresenceReceived, expected: 3, quiet: TimeSpan.FromMilliseconds(100), limit: TimeSpan.FromSeconds(30))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(wait.Complete);
        Assert.False(wait.TimedOut);
        Assert.Equal(3, wait.Missing);
    }
}
