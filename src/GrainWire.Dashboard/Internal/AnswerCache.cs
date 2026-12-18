namespace GrainWire.Dashboard.Internal;

/// <summary>
/// Keeps the dashboard's answers for a moment, so that viewers of the same thing cost what one costs (design 6.4): an
/// answer is kept for <see cref="KeepFor"/> after it arrives, under its question, and requests for the same question that
/// arrive while it is being fetched wait for that one fetch. It keeps at most <see cref="MaxAnswers"/> questions, fetched
/// or being fetched. An answer kept too long is dropped when a new question is asked, and by a timer once no question
/// comes, so that the host holds no answer much past <see cref="KeepFor"/>. At the bound, a new question pushes out the
/// oldest answer; a fetch still running is never dropped or pushed out, so when all the questions kept are being fetched,
/// a new one is not asked and fails with <see cref="AnswerCacheFullException"/>. A fetch that fails is not kept: those
/// waiting for it get its failure, and the next request asks again.
/// </summary>
/// <param name="time">
/// The clock of <see cref="KeepFor"/>, read as a timestamp, so that a change of the time of day does not make an old
/// answer look new; and the timer that drops the answers kept too long.
/// </param>
internal sealed class AnswerCache(TimeProvider time) : IDisposable
{
    /// <summary>The most questions kept, those being fetched included.</summary>
    public const int MaxAnswers = 100;

    /// <summary>How long an answer is kept after it arrives.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // Never disposed: its token is read by fetches asked after Dispose too, which it must then cancel.
    private readonly CancellationTokenSource _stopping = new();
    private long _order;

    // Made with the first answer and disposed with the cache. Armed while an answer is kept: it fires when the earliest
    // of them has been kept too long. Read and written under the lock.
    private ITimer? _sweep;
    private bool _sweepArmed;
    private bool _disposed;

    /// <summary>
    /// The answer to <paramref name="question"/>: the one kept, the one being fetched, or a new fetch with
    /// <paramref name="ask"/>. The fetch is shared, so it is not cancelled when one who waits for it stops waiting: a
    /// viewer who leaves stops waiting with <c>WaitAsync</c> on the returned task. Its token is cancelled only when the
    /// cache is disposed, as the host stops.
    /// </summary>
    /// <typeparam name="T">The answer's type; a question is always asked for answers of the same type.</typeparam>
    /// <param name="question">The question, with everything that makes its answer differ.</param>
    /// <param name="ask">Fetches the answer.</param>
    /// <returns>
    /// The answer, or the failure of the fetch; or, for a question not kept while <see cref="MaxAnswers"/> are all being
    /// fetched, <see cref="AnswerCacheFullException"/> at once, without asking.
    /// </returns>
    /// <exception cref="InvalidCastException">The question was asked before for answers of another type.</exception>
    public Task<T> GetAsync<T>(string question, Func<CancellationToken, Task<T>> ask)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(ask);
        TaskCompletionSource<T> fetch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry entry;
        lock (_lock)
        {
            long now = time.GetTimestamp();
            if (_entries.TryGetValue(question, out Entry? kept))
            {
                if (kept.AnsweredAt is not { } answeredAt || time.GetElapsedTime(answeredAt, now) < KeepFor)
                {
                    return (Task<T>)kept.Answer;
                }

                _entries.Remove(question);
            }

            DropExpired(now);
            if (!MakeRoom())
            {
                return Task.FromException<T>(new AnswerCacheFullException());
            }

            entry = new Entry(fetch.Task);
            _entries.Add(question, entry);
        }

        _ = FetchAsync(question, entry, fetch, ask);
        return fetch.Task;
    }

    /// <summary>The questions kept now, fetched or being fetched.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Whether the cache was disposed, as the host stops: the fetches it cancelled then end in
    /// <see cref="OperationCanceledException"/>, which is not a failure of the question.
    /// </summary>
    public bool Stopping => _stopping.IsCancellationRequested;

    /// <summary>
    /// Cancels the fetches still running, and stops the timer; a fetch asked for later is given a cancelled token, and its
    /// answer stays until a question drops it.
    /// </summary>
    public void Dispose()
    {
        ITimer? sweep;
        lock (_lock)
        {
            _disposed = true;
            sweep = _sweep;
            _sweep = null;
        }

        sweep?.Dispose();
        _stopping.Cancel();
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
            entry.AnsweredAt = time.GetTimestamp();
            entry.Order = ++_order;
            if (!_sweepArmed && !_disposed)
            {
                _sweep ??= CreateSweep();
                _sweep.Change(KeepFor, Timeout.InfiniteTimeSpan);
                _sweepArmed = true;
            }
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

    /// <summary>The timer, not armed yet.</summary>
    private ITimer CreateSweep()
    {
        // Safe: the timer's state is this cache.
        TimerCallback sweep = static cache => ((AnswerCache)cache!).Sweep();
        if (ExecutionContext.IsFlowSuppressed())
        {
            return time.CreateTimer(sweep, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        // Without the fetch's execution context, which the timer would keep for as long as the host runs, and with it the
        // first viewer's request.
        using AsyncFlowControl flow = ExecutionContext.SuppressFlow();
        return time.CreateTimer(sweep, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// The timer's callback: drops the answers kept too long, and is armed again for the earliest of those left, or left
    /// unarmed when none is left, until the next answer arrives.
    /// </summary>
    private void Sweep()
    {
        lock (_lock)
        {
            if (_disposed || _sweep is null)
            {
                return;
            }

            long now = time.GetTimestamp();
            long? earliest = DropExpired(now);
            _sweepArmed = earliest is not null;
            if (earliest is { } answeredAt)
            {
                // At least a millisecond, so that a clock that has not moved past the due time yet does not spin the timer.
                TimeSpan due = KeepFor - time.GetElapsedTime(answeredAt, now);
                _sweep.Change(due > TimeSpan.FromMilliseconds(1) ? due : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>
    /// Under the lock: drops every answer kept too long, looking at <see cref="MaxAnswers"/> questions at most; a fetch
    /// still running is never dropped.
    /// </summary>
    /// <param name="now">A timestamp of <see cref="TimeProvider.GetTimestamp"/>.</param>
    /// <returns>The timestamp of the earliest answer left, or null when no answer is left.</returns>
    private long? DropExpired(long now)
    {
        long? earliest = null;

        // Removing while enumerating is allowed for Dictionary since .NET Core 3.0: it does not invalidate the enumerator.
        foreach (KeyValuePair<string, Entry> kept in _entries)
        {
            if (kept.Value.AnsweredAt is not { } answeredAt)
            {
                continue;
            }

            if (time.GetElapsedTime(answeredAt, now) >= KeepFor)
            {
                _entries.Remove(kept.Key);
            }
            else if (earliest is null || answeredAt < earliest)
            {
                earliest = answeredAt;
            }
        }

        return earliest;
    }

    /// <summary>
    /// Under the lock, after <see cref="DropExpired"/>: makes room for one more question, if there is none, by pushing out
    /// the answer that arrived first. A fetch still running is never pushed out.
    /// </summary>
    /// <returns>False when every question kept is being fetched, so that there is no room.</returns>
    private bool MakeRoom()
    {
        if (_entries.Count < MaxAnswers)
        {
            return true;
        }

        string? oldest = null;
        long oldestOrder = long.MaxValue;
        foreach (KeyValuePair<string, Entry> kept in _entries)
        {
            if (kept.Value.AnsweredAt is not null && kept.Value.Order < oldestOrder)
            {
                (oldest, oldestOrder) = (kept.Key, kept.Value.Order);
            }
        }

        return oldest is not null && _entries.Remove(oldest);
    }

    /// <summary>A question's answer, fetched or being fetched.</summary>
    /// <param name="answer">The fetch's task.</param>
    private sealed class Entry(Task answer)
    {
        public Task Answer { get; } = answer;

        /// <summary>
        /// When the answer arrived, in the order of all answers: the lowest arrived first. Set with
        /// <see cref="AnsweredAt"/>, and read and written under the lock.
        /// </summary>
        public long Order { get; set; }

        /// <summary>
        /// When the answer arrived, as a timestamp of <see cref="TimeProvider.GetTimestamp"/>; null while it is being
        /// fetched. Read and written under the lock.
        /// </summary>
        public long? AnsweredAt { get; set; }
    }
}

/// <summary>
/// The answer of <see cref="AnswerCache.GetAsync"/> to a new question while the cache holds <see cref="AnswerCache.MaxAnswers"/>
/// questions whose fetches are all still running: the question is not asked.
/// </summary>
internal sealed class AnswerCacheFullException()
    : Exception($"{AnswerCache.MaxAnswers} questions are being asked of the cluster at once; this one was not asked.");
