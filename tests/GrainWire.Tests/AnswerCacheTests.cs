using GrainWire.Dashboard.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>Viewers of the same thing cost what one costs (design 6.4): the dashboard's answers, kept for a second.</summary>
public sealed class AnswerCacheTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Requests_for_the_same_thing_share_one_fetch()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();

        Task<string> first = cache.GetAsync("rooms|chess", fetches.Held);
        Task<string> second = cache.GetAsync("rooms|chess", fetches.Held);
        Task<string> other = cache.GetAsync("rooms|chat", fetches.Held);
        Assert.Equal(2, fetches.Count);
        Assert.False(first.IsCompleted);

        fetches.Release("answer");

        Assert.Equal("answer 1", await first.WaitAsync(s_wait));
        Assert.Equal("answer 1", await second.WaitAsync(s_wait));
        Assert.Equal("answer 2", await other.WaitAsync(s_wait));
        Assert.Equal("answer 1", await cache.GetAsync("rooms|chess", fetches.Held).WaitAsync(s_wait));
        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task An_answer_is_kept_for_1_second()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();

        Assert.Equal("1", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));

        // Kept from when it arrived, however long the fetch took.
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal("1", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("2", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        Assert.Equal("2", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task The_101st_question_pushes_out_the_oldest()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();
        Assert.Equal(100, AnswerCache.MaxAnswers);

        for (int i = 0; i <= AnswerCache.MaxAnswers; i++)
        {
            Assert.Equal($"{i + 1}", await cache.GetAsync($"question {i}", fetches.At).WaitAsync(s_wait));
        }

        // The second oldest and the newest are kept; the oldest was pushed out, and is fetched again.
        Assert.Equal("2", await cache.GetAsync("question 1", fetches.At).WaitAsync(s_wait));
        Assert.Equal("101", await cache.GetAsync("question 100", fetches.At).WaitAsync(s_wait));
        Assert.Equal(101, fetches.Count);
        Assert.Equal("102", await cache.GetAsync("question 0", fetches.At).WaitAsync(s_wait));
        Assert.Equal(102, fetches.Count);
    }

    [Fact]
    public async Task A_viewer_who_leaves_does_not_cancel_the_fetch_for_the_others()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();
        using CancellationTokenSource leaving = new();

        Task<string> leaves = cache.GetAsync("room|chess|game", fetches.Held).WaitAsync(leaving.Token);
        Task<string> stays = cache.GetAsync("room|chess|game", fetches.Held);
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaves.WaitAsync(s_wait));
        Assert.False(fetches.Token.IsCancellationRequested);
        Assert.False(stays.IsCompleted);
        fetches.Release("room");
        Assert.Equal("room 1", await stays.WaitAsync(s_wait));
        Assert.Equal(1, fetches.Count);
    }

    [Fact]
    public async Task A_failed_fetch_is_not_kept()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        int calls = 0;
        TaskCompletionSource<string> failing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<string> first = cache.GetAsync("overview", _ =>
        {
            calls++;
            return failing.Task;
        });
        Task<string> second = cache.GetAsync("overview", _ => Task.FromResult("never asked"));
        failing.SetException(new InvalidOperationException("The silo failed."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(s_wait));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(s_wait));
        Assert.Equal(1, calls);

        // Within the second, the next request asks again.
        Assert.Equal("asked again", await cache.GetAsync("overview", _ => Task.FromResult("asked again")).WaitAsync(s_wait));

        // So does one after a fetch that throws before it returns a task, or is cancelled.
        Task<string> throws = cache.GetAsync<string>("problems", _ => throw new InvalidOperationException("Cannot ask."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => throws.WaitAsync(s_wait));
        Task<string> cancelled = cache.GetAsync("rooms", _ => Task.FromCanceled<string>(new CancellationToken(canceled: true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(s_wait));
        Assert.Equal("problems", await cache.GetAsync("problems", _ => Task.FromResult("problems")).WaitAsync(s_wait));
        Assert.Equal("rooms", await cache.GetAsync("rooms", _ => Task.FromResult("rooms")).WaitAsync(s_wait));
    }

    /// <summary>Fetches that count themselves: answered at once with their number, or held until the test releases them.</summary>
    private sealed class Fetches
    {
        private readonly List<(TaskCompletionSource<string> Answer, int Number)> _held = [];

        public int Count { get; private set; }

        /// <summary>The token the last fetch was given.</summary>
        public CancellationToken Token { get; private set; }

        public Task<string> At(CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Count++;
            return Task.FromResult($"{Count}");
        }

        public Task<string> Held(CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Count++;
            TaskCompletionSource<string> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _held.Add((answer, Count));
            return answer.Task;
        }

        public void Release(string text)
        {
            foreach ((TaskCompletionSource<string> answer, int number) in _held)
            {
                answer.SetResult($"{text} {number}");
            }
        }
    }
}
