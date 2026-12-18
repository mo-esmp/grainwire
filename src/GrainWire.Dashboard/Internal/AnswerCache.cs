namespace GrainWire.Dashboard.Internal;

/// <summary>
/// Keeps the dashboard's answers for a moment, so that viewers of the same thing cost what one costs (design 6.4): an
/// answer is kept for <see cref="KeepFor"/> after it arrives, under its question, and requests for the same question that
/// arrive while it is being fetched wait for that one fetch. It keeps at most <see cref="MaxAnswers"/>, fetched or being
/// fetched; a new question past that pushes out the oldest. A fetch that fails is not kept: those waiting for it get its
/// failure, and the next request asks again.
/// </summary>
/// <param name="time">The clock of <see cref="KeepFor"/>.</param>
internal sealed class AnswerCache(TimeProvider time) : IDisposable
{
    /// <summary>The most answers kept, those being fetched included.</summary>
    public const int MaxAnswers = 100;

    /// <summary>How long an answer is kept after it arrives.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private long _order;

    /// <summary>
    /// The answer to <paramref name="question"/>: the one kept, the one being fetched, or a new fetch with
    /// <paramref name="ask"/>. The fetch is shared, so it is not cancelled when one who waits for it stops waiting: a
    /// viewer who leaves stops waiting with <c>WaitAsync</c> on the returned task. Its token is cancelled only when the
    /// cache is disposed, as the host stops.
    /// </summary>
    /// <typeparam name="T">The answer's type; a question is always asked for answers of the same type.</typeparam>
    /// <param name="question">The question, with everything that makes its answer differ.</param>
    /// <param name="ask">Fetches the answer.</param>
    /// <returns>The answer, or the failure of the fetch.</returns>
    /// <exception cref="InvalidCastException">The question was asked before for answers of another type.</exception>
    public Task<T> GetAsync<T>(string question, Func<CancellationToken, Task<T>> ask)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(ask);
        TaskCompletionSource<T> fetch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry entry;
        lock (_lock)
        {
            DateTimeOffset now = time.GetUtcNow();
            if (_entries.TryGetValue(question, out Entry? kept))
            {
                if (kept.AnsweredAt is not { } answeredAt || now - answeredAt < KeepFor)
                {
                    return (Task<T>)kept.Answer;
                }

                _entries.Remove(question);
            }

            MakeRoom(now);
            entry = new Entry(fetch.Task, ++_order);
            _entries.Add(question, entry);
        }

        _ = FetchAsync(question, entry, fetch, ask);
        return fetch.Task;
    }

    /// <summary>Cancels the fetches still running; a fetch asked for later is cancelled at once.</summary>
    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>Asks, then keeps the answer from now, or forgets the question when the fetch fails. Never throws.</summary>
    private async Task FetchAsync<T>(string question, Entry entry, TaskCompletionSource<T> fetch, Func<CancellationToken, Task<T>> ask)
    {
        T answer;
        try
        {
            answer = await ask(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException canceled)
        {
            Forget(question, entry);
            fetch.TrySetCanceled(canceled.CancellationToken);
            return;
        }
        catch (Exception failure)
        {
            Forget(question, entry);
            fetch.TrySetException(failure);
            return;
        }

        lock (_lock)
        {
            entry.AnsweredAt = time.GetUtcNow();
        }

        fetch.TrySetResult(answer);
    }

    // A question that was pushed out, and asked again since, has another entry, which is not this fetch's to forget.
    private void Forget(string question, Entry entry)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(question, out Entry? current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(question);
            }
        }
    }

    /// <summary>Under the lock: drops the answers kept too long, then the oldest while there is no room for one more.</summary>
    private void MakeRoom(DateTimeOffset now)
    {
        if (_entries.Count < MaxAnswers)
        {
            return;
        }

        foreach (KeyValuePair<string, Entry> kept in _entries)
        {
            if (kept.Value.AnsweredAt is { } answeredAt && now - answeredAt >= KeepFor)
            {
                _entries.Remove(kept.Key);
            }
        }

        while (_entries.Count >= MaxAnswers)
        {
            KeyValuePair<string, Entry> oldest = _entries.MinBy(static kept => kept.Value.Order);
            _entries.Remove(oldest.Key);
        }
    }

    /// <summary>A question's answer, fetched or being fetched.</summary>
    /// <param name="answer">The fetch's task.</param>
    /// <param name="order">When the question was asked, in the order of all questions: the lowest is the oldest.</param>
    private sealed class Entry(Task answer, long order)
    {
        public Task Answer { get; } = answer;

        public long Order { get; } = order;

        /// <summary>When the answer arrived; null while it is being fetched. Read and written under the lock.</summary>
        public DateTimeOffset? AnsweredAt { get; set; }
    }
}
