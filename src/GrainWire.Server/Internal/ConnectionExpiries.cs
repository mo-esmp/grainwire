namespace GrainWire.Server.Internal;

/// <summary>
/// Closes connections when their token expires, with one timer for the whole gateway: a connection holds no timer
/// of its own, only its close time (<see cref="GatewayConnection.ClosesAt"/>). The connections wait in a queue
/// ordered by close time, and the timer is armed for the earliest. Both are made when the first connection with an
/// expiry is added, so a gateway whose authenticator never gives one has neither. When the last of them ends, the
/// queue is let go and the timer disarmed; the next one makes a new queue.
/// <para>
/// A connection that ends for another reason is not looked for in the queue: its entry is skipped when it comes
/// due. So that the queue stays bounded when many short connections have long tokens, it is rebuilt from the open
/// entries once it holds more than twice the open connections plus <see cref="CompactionSlack"/>, whether a
/// connection arrives or leaves; it never holds much more than twice the connections with an expiry that are open.
/// </para>
/// <para>
/// The lock is held for one change to the queue and the timer, never across <c>close</c>.
/// </para>
/// </summary>
/// <param name="time">The clock, and the source of the timer.</param>
/// <param name="close">
/// Takes a connection whose time has come and that has not ended yet, to close it. It runs on the timer's thread, at
/// most one call at a time, so it must return at once: the next connection waits for it. The gateway's hands the
/// connection to the thread pool and closes it there, because the close calls into MqttWire, where a metrics listener
/// can run. It must not throw: the timer's callback has nobody to throw to.
/// </param>
internal sealed class ConnectionExpiries(TimeProvider time, Action<GatewayConnection> close) : IDisposable
{
    /// <summary>The reason string of the DISCONNECT that closes a connection whose token has expired.</summary>
    public const string Expired = "The token has expired.";

    /// <summary>Entries of closed connections the queue may hold beyond twice the open ones before it is rebuilt.</summary>
    internal const int CompactionSlack = 1024;

    /// <summary>How many connections one round of the timer takes out of the queue before it closes them.</summary>
    internal const int Batch = 256;

    // A timer takes a due time of at most about 49 days; a close time further away is reached in steps of this.
    private static readonly long s_longestWait = TimeSpan.FromDays(1).Ticks;

    // The timer's state is always the instance that made it.
    private static readonly TimerCallback s_fire = static state => ((ConnectionExpiries)state!).Fire();

    private readonly Lock _gate = new();
    private PriorityQueue<GatewayConnection, long>? _queue;
    private ITimer? _timer;

    // The connections of one round, taken under the lock and closed outside it. Reused: one round runs at a time.
    private GatewayConnection?[]? _due;

    // When the timer fires next, in UTC ticks; long.MaxValue when it is not armed.
    private long _armedFor = long.MaxValue;

    // Connections that were added and have not ended yet. Their entries may already be out of the queue.
    private int _open;
    private bool _firing;
    private bool _disposed;

    /// <summary>True once a connection has been added: the timer exists. For the tests.</summary>
    internal bool IsStarted
    {
        get
        {
            lock (_gate)
            {
                return _timer is not null;
            }
        }
    }

    /// <summary>Entries in the queue, those of connections that have ended included. For the tests.</summary>
    internal int Queued
    {
        get
        {
            lock (_gate)
            {
                return _queue?.Count ?? 0;
            }
        }
    }

    /// <summary>
    /// Adds a connection whose <see cref="GatewayConnection.ClosesAt"/> is set. Call it once per connection, when it
    /// is admitted, and <see cref="Closed"/> once when it ends. Nothing is added once the gateway has stopped.
    /// </summary>
    public void Add(GatewayConnection connection)
    {
        long closesAt = connection.ClosesAt;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _queue ??= new PriorityQueue<GatewayConnection, long>();
            _timer ??= CreateTimer();
            if (_queue.Count >= (2L * _open) + CompactionSlack)
            {
                CompactLocked();
            }

            _queue.Enqueue(connection, closesAt);
            _open++;

            // A round that is running arms the timer itself when it ends.
            if (!_firing && closesAt < _armedFor)
            {
                ArmLocked(time.GetUtcNow().UtcTicks);
            }
        }
    }

    /// <summary>
    /// Tells the queue that a connection <see cref="Add"/> took has ended. Call it after the connection reads as
    /// closed (<see cref="GatewayConnection.IsClosed"/>). Its entry stays until it comes due or the queue is rebuilt;
    /// the bound is kept here too, so that connections that leave and are not followed by new ones do not stay
    /// referenced until their tokens would have expired.
    /// </summary>
    public void Closed()
    {
        lock (_gate)
        {
            if (_open > 0)
            {
                _open--;
            }

            if (_queue is null)
            {
                return;
            }

            if (_open == 0)
            {
                // Every entry is of a connection that has ended. A round that is running reads the queue anew under
                // the lock, finds none, and arms nothing; the next Add makes a new queue.
                _queue = null;
                if (!_firing)
                {
                    ArmLocked(0);
                }
            }
            else if (_queue.Count >= (2L * _open) + CompactionSlack)
            {
                CompactLocked();
            }
        }
    }

    /// <summary>Stops the timer. Connections that are still open are no longer closed for their expiry.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _queue = null;
        }
    }

    private ITimer CreateTimer()
    {
        // The timer would otherwise carry the ExecutionContext of whichever connection came first, its HTTP request
        // included, for as long as the gateway runs.
        if (ExecutionContext.IsFlowSuppressed())
        {
            return time.CreateTimer(s_fire, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return time.CreateTimer(s_fire, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The timer's callback: closes every connection that has come due, a round at a time, then arms the timer for the next.</summary>
    private void Fire()
    {
        lock (_gate)
        {
            if (_disposed || _firing)
            {
                return;
            }

            _firing = true;
            _armedFor = long.MaxValue;
        }

        try
        {
            while (CloseRound())
            {
            }
        }
        finally
        {
            lock (_gate)
            {
                _firing = false;
                if (!_disposed)
                {
                    ArmLocked(time.GetUtcNow().UtcTicks);
                }
            }
        }
    }

    /// <summary>Takes up to <see cref="Batch"/> due connections that are still open out of the queue, and closes them.</summary>
    /// <returns>True when a full round was taken, so more may be due.</returns>
    private bool CloseRound()
    {
        GatewayConnection?[] due;
        int count = 0;
        bool full;
        lock (_gate)
        {
            if (_disposed || _queue is null)
            {
                return false;
            }

            due = _due ??= new GatewayConnection?[Batch];
            long now = time.GetUtcNow().UtcTicks;
            while (count < due.Length && _queue.TryPeek(out GatewayConnection? next, out long closesAt) && closesAt <= now)
            {
                _queue.Dequeue();
                if (!next.IsClosed)
                {
                    due[count++] = next;
                }
            }

            full = count == due.Length;
        }

        for (int i = 0; i < count; i++)
        {
            // The first count slots were filled above, under the lock.
            close(due[i]!);

            // The buffer outlives the round: it must not keep a closed connection alive.
            due[i] = null;
        }

        return full;
    }

    /// <summary>Arms the timer for the earliest entry, or disarms it when there is no queue or it is empty.</summary>
    /// <param name="now">The clock in UTC ticks; not read when there is nothing to arm for.</param>
    private void ArmLocked(long now)
    {
        if (_timer is null)
        {
            return;
        }

        if (_queue is null || !_queue.TryPeek(out _, out long closesAt))
        {
            _armedFor = long.MaxValue;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        long wait = Math.Clamp(closesAt - now, 0, s_longestWait);
        _armedFor = now + wait;
        _timer.Change(TimeSpan.FromTicks(wait), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Rebuilds the queue from the entries of connections that are still open, in one pass that orders them anew.</summary>
    private void CompactLocked()
    {
        // Add calls it after making the queue, and Closed only when there is one.
        PriorityQueue<GatewayConnection, long> queue = _queue!;
        int open = 0;
        foreach ((GatewayConnection connection, long _) in queue.UnorderedItems)
        {
            if (!connection.IsClosed)
            {
                open++;
            }
        }

        // A connection can end between the two passes, never open again: the second finds as many or fewer.
        (GatewayConnection, long)[] kept = new (GatewayConnection, long)[open];
        int count = 0;
        foreach ((GatewayConnection connection, long closesAt) in queue.UnorderedItems)
        {
            if (count < kept.Length && !connection.IsClosed)
            {
                kept[count++] = (connection, closesAt);
            }
        }

        // A new queue rather than the old one cleared: the old one's array may have grown far past what is open.
        _queue = new PriorityQueue<GatewayConnection, long>(new ArraySegment<(GatewayConnection, long)>(kept, 0, count));
    }
}
