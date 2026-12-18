namespace GrainWire.Bench.Tests;

public class FailingCommandsTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Failing_commands_without_a_reply_are_counted_apart_from_those_refused()
    {
        FailingCommands failing = new();
        using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(500));
        Func<Task<bool?>>[] senders =
        [
            () => Task.FromResult<bool?>(false),   // refused, as it should be
            () => Task.FromResult<bool?>(null),    // no reply
            () => Task.FromResult<bool?>(true),    // accepted
            () => throw new InvalidOperationException("The link is gone."),   // could not be sent: no reply either
        ];
        await failing.RunAsync(senders, TimeSpan.FromMilliseconds(50), stop.Token).WaitAsync(s_limit);

        Assert.True(failing.Refused > 0);
        Assert.True(failing.Unanswered > failing.Refused, "both the silent sender and the throwing one have no reply");
        Assert.True(failing.Accepted > 0);
        Assert.Equal(failing.Sent, failing.Refused + failing.Unanswered + failing.Accepted);
    }
}
