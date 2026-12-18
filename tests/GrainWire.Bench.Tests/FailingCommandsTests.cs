namespace GrainWire.Bench.Tests;

public class FailingCommandsTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Failing_commands_without_a_reply_are_counted_apart_from_those_refused()
    {
        FailingCommands failing = new();
        using CancellationTokenSource stop = new();
        Func<Task<bool?>>[] replies =
        [
            () => Task.FromResult<bool?>(false),   // refused, as it should be
            () => Task.FromResult<bool?>(null),    // no reply
            () => Task.FromResult<bool?>(true),    // accepted
            () => throw new InvalidOperationException("The link is gone."),   // could not be sent: no reply either
            () => throw new TaskCanceledException("The reply's own limit ran out."),   // a cancellation stop did not ask for: no reply
        ];
        SendersThatCount senders = new(replies, timesEach: 3);

        Task run = failing.RunAsync(senders.Senders, TimeSpan.FromMilliseconds(10), stop.Token);
        await senders.Enough.WaitAsync(s_limit);
        await stop.CancelAsync();
        await run.WaitAsync(s_limit);

        Assert.Equal(senders.Calls(0), failing.Refused);
        Assert.Equal(senders.Calls(1) + senders.Calls(3) + senders.Calls(4), failing.Unanswered);
        Assert.Equal(senders.Calls(2), failing.Accepted);
        Assert.Equal(failing.Sent, failing.Refused + failing.Unanswered + failing.Accepted);
        Assert.All(Enumerable.Range(0, replies.Length), sender => Assert.True(senders.Calls(sender) >= 3, $"sender {sender} sent {senders.Calls(sender)}"));
    }

    /// <summary>Senders that count their calls; <see cref="Enough"/> completes once each has been called the times asked.</summary>
    private sealed class SendersThatCount
    {
        private readonly int[] _calls;
        private readonly int _timesEach;
        private readonly TaskCompletionSource _enough = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SendersThatCount(Func<Task<bool?>>[] replies, int timesEach)
        {
            _calls = new int[replies.Length];
            _timesEach = timesEach;
            Senders = [.. replies.Select((reply, i) => (Func<Task<bool?>>)(() => Count(i, reply)))];
        }

        public IReadOnlyList<Func<Task<bool?>>> Senders { get; }

        public Task Enough => _enough.Task;

        public int Calls(int sender) => Volatile.Read(ref _calls[sender]);

        private Task<bool?> Count(int sender, Func<Task<bool?>> reply)
        {
            Interlocked.Increment(ref _calls[sender]);
            if (Enumerable.Range(0, _calls.Length).All(i => Volatile.Read(ref _calls[i]) >= _timesEach))
            {
                _enough.TrySetResult();
            }

            return reply();
        }
    }
}
