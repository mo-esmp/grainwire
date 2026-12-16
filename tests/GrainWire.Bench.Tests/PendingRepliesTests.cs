namespace GrainWire.Bench.Tests;

public class PendingRepliesTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_reply_answers_the_request_with_its_command_id()
    {
        PendingReplies replies = new();
        Task<bool> waiting = replies.Add("c1");

        Assert.True(replies.Complete("c1", ok: true));

        Assert.True(await waiting.WaitAsync(s_limit));
        Assert.False(replies.Complete("c1", ok: true));   // answered once
    }

    [Fact]
    public async Task Failing_all_answers_every_waiting_request_false_at_once()
    {
        // A link aborted under its requests gets no replies: the gateway answers on the connection that asked.
        PendingReplies replies = new();
        Task<bool> first = replies.Add("c1");
        Task<bool> second = replies.Add("c2");

        replies.FailAll();

        Assert.False(await first.WaitAsync(s_limit));
        Assert.False(await second.WaitAsync(s_limit));
        Assert.False(replies.Complete("c1", ok: true));
    }
}
