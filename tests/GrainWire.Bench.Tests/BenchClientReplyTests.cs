namespace GrainWire.Bench.Tests;

public class BenchClientReplyTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_command_that_cannot_be_sent_stops_waiting_for_its_reply_and_its_failure_reaches_the_caller()
    {
        // Never connected, so every publish fails: the run's failing senders count such a command as unanswered.
        await using BenchClient client = new("player", new Stats());

        for (int i = 0; i < 5; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => client.FailAsync("room").WaitAsync(s_limit));
        }

        Assert.Equal(0, client.WaitingReplies);
    }
}
