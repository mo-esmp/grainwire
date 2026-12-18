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
    public async Task The_101st_question_pushes_out_the_answer_that_arrived_first_whenever_it_was_asked()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();

        // The first question asked gets its answer last, after the 99 others have theirs.
        Task<string> slowest = cache.GetAsync("question 0", fetches.Held);
        for (int i = 1; i < AnswerCache.MaxAnswers; i++)
        {
            Assert.Equal($"{i + 1}", await cache.GetAsync($"question {i}", fetches.At).WaitAsync(s_wait));
        }

        clock.Advance(TimeSpan.FromMilliseconds(500));
        fetches.Release("slow");
        Assert.Equal("slow 1", await slowest.WaitAsync(s_wait));

        Assert.Equal("101", await cache.GetAsync("question 100", fetches.At).WaitAsync(s_wait));

        // The answer that has just arrived stays; the one that arrived first went, and is fetched again.
        Assert.Equal("slow 1", await cache.GetAsync("question 0", fetches.At).WaitAsync(s_wait));
        Assert.Equal(101, fetches.Count);
        Assert.Equal("102", await cache.GetAsync("question 1", fetches.At).WaitAsync(s_wait));
    }

    [Fact]
    public async Task A_change_of_the_time_of_day_neither_keeps_an_answer_longer_nor_drops_it_sooner()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();
        Assert.Equal("1", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));

        // Set a minute forward, the answer is still the one that arrived a moment ago.
        clock.AdjustUtc(TimeSpan.FromMinutes(1));
        Assert.Equal("1", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));

        // Set two minutes back, it still goes a second after it arrived, by the timer and for a request.
        clock.AdjustUtc(-TimeSpan.FromMinutes(2));
        clock.Advance(AnswerCache.KeepFor);
        Assert.Equal(0, cache.Count);
        Assert.Equal("2", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        Assert.Equal(2, fetches.Count);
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

    [Fact]
    public async Task The_101st_question_asked_while_100_are_running_is_refused_without_a_fetch()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();
        Task<string>[] running = [.. Enumerable.Range(0, AnswerCache.MaxAnswers).Select(i => cache.GetAsync($"question {i}", fetches.Held))];

        Task<string> refused = cache.GetAsync("question 100", fetches.Held);

        await Assert.ThrowsAsync<AnswerCacheFullException>(() => refused.WaitAsync(s_wait));
        Assert.Equal(AnswerCache.MaxAnswers, fetches.Count);

        // A question already being asked still waits for its fetch.
        Assert.Same(running[7], cache.GetAsync("question 7", fetches.Held));

        // Once one has its answer, there is room again: the oldest answer goes, and the new question is asked.
        fetches.Release(50, "answer");
        Assert.Equal("answer 50", await running[49].WaitAsync(s_wait));
        Task<string> asked = cache.GetAsync("question 100", fetches.Held);
        Assert.Equal(AnswerCache.MaxAnswers + 1, fetches.Count);
        fetches.Release("late");
        Assert.Equal("late 101", await asked.WaitAsync(s_wait));
        Assert.Equal("late 1", await running[0].WaitAsync(s_wait));
    }

    [Fact]
    public async Task A_running_fetch_is_never_pushed_out()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();

        // The oldest question is still being asked; the 99 after it have their answers.
        Task<string> oldest = cache.GetAsync("question 0", fetches.Held);
        for (int i = 1; i < AnswerCache.MaxAnswers; i++)
        {
            Assert.Equal($"{i + 1}", await cache.GetAsync($"question {i}", fetches.At).WaitAsync(s_wait));
        }

        Assert.Equal("101", await cache.GetAsync("question 100", fetches.At).WaitAsync(s_wait));

        // The oldest answer went in its place; the running fetch is the same one.
        Assert.Same(oldest, cache.GetAsync("question 0", fetches.Held));
        Assert.Equal(101, fetches.Count);
        Assert.Equal("102", await cache.GetAsync("question 1", fetches.At).WaitAsync(s_wait));
        fetches.Release("first");
        Assert.Equal("first 1", await oldest.WaitAsync(s_wait));
    }

    [Fact]
    public async Task Answers_kept_too_long_are_dropped_before_any_fresh_one()
    {
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(clock);
        Fetches fetches = new();

        // The oldest question gets its answer last, after those of the 99 others are a second old.
        Task<string> oldest = cache.GetAsync("question 0", fetches.Held);
        for (int i = 1; i < AnswerCache.MaxAnswers; i++)
        {
            await cache.GetAsync($"question {i}", fetches.At).WaitAsync(s_wait);
        }

        clock.Advance(AnswerCache.KeepFor);
        fetches.Release("fresh");
        Assert.Equal("fresh 1", await oldest.WaitAsync(s_wait));

        // A new question drops the 99 kept too long, and keeps the oldest question's fresh answer.
        Assert.Equal("101", await cache.GetAsync("question 100", fetches.At).WaitAsync(s_wait));
        Assert.Equal("fresh 1", await cache.GetAsync("question 0", fetches.At).WaitAsync(s_wait));
        Assert.Equal(101, fetches.Count);
    }

    [Fact]
    public async Task A_new_question_drops_every_answer_kept_too_long_but_no_running_fetch()
    {
        // Its timers never fire, so that only the new question can drop the answers.
        FakeTimeProvider clock = new();
        using AnswerCache cache = new(new ClockWithoutTimers(clock));
        Fetches fetches = new();
        Task<string> running = cache.GetAsync("room|chess|stuck", fetches.Held);
        for (int i = 0; i < 10; i++)
        {
            await cache.GetAsync($"question {i}", fetches.At).WaitAsync(s_wait);
        }

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await cache.GetAsync("fresh", fetches.At).WaitAsync(s_wait);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(12, cache.Count);

        // Far from the bound, the ten answers a second old go; the fresh one and the running fetch stay.
        await cache.GetAsync("new", fetches.At).WaitAsync(s_wait);

        Assert.Equal(3, cache.Count);
        Assert.Same(running, cache.GetAsync("room|chess|stuck", fetches.Held));
        fetches.Release("late");
        Assert.Equal("late 1", await running.WaitAsync(s_wait));
    }

    [Fact]
    public async Task With_no_further_question_the_last_answers_go_after_a_second()
    {
        FakeTimeProvider clock = new();
        AnswerCache cache = new(clock);
        Fetches fetches = new();
        Task<string> running = cache.GetAsync("room|chess|stuck", fetches.Held);
        await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await cache.GetAsync("rooms", fetches.At).WaitAsync(s_wait);

        clock.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Equal(2, cache.Count);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(1, cache.Count);

        // The running fetch stays; once answered, it goes a second later too.
        Assert.Same(running, cache.GetAsync("room|chess|stuck", fetches.Held));
        fetches.Release("late");
        Assert.Equal("late 1", await running.WaitAsync(s_wait));
        clock.Advance(AnswerCache.KeepFor);
        Assert.Equal(0, cache.Count);

        // Disposing the cache disposes its timer.
        Assert.Equal("4", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        cache.Dispose();
        Assert.Equal(0, clock.Timers);
    }

    [Fact]
    public async Task A_fetch_asked_after_the_cache_is_disposed_is_given_a_cancelled_token()
    {
        AnswerCache cache = new(new FakeTimeProvider());
        cache.Dispose();
        Fetches fetches = new();

        Assert.Equal("1", await cache.GetAsync("overview", fetches.At).WaitAsync(s_wait));
        Assert.True(fetches.Token.IsCancellationRequested);
    }

    /// <summary>A clock that reads the time of another, and whose timers never fire.</summary>
    private sealed class ClockWithoutTimers(TimeProvider clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NeverTimer();

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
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

        /// <summary>Answers every fetch held and not answered yet with the text and its number.</summary>
        public void Release(string text)
        {
            foreach ((TaskCompletionSource<string> answer, int number) in _held)
            {
                answer.TrySetResult($"{text} {number}");
            }
        }

        /// <summary>Answers the held fetch of this number with the text and its number.</summary>
        public void Release(int number, string text) => _held.Single(held => held.Number == number).Answer.SetResult($"{text} {number}");
    }
}
