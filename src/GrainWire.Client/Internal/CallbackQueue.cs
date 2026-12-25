namespace GrainWire.Client.Internal;

/// <summary>
/// Runs the app's handlers one at a time, in the order they were queued, on a thread-pool thread. Handlers are queued
/// under the client's lock, which fixes their order, and never run on the thread that queued them: not while that lock
/// is held, and not on the connection's receive path. However slow a handler is, the client keeps reading its
/// connection, so what waits for the app waits here, where it is counted, and not in the MQTT client's own buffers.
/// </summary>
/// <param name="limit">
/// How many calls may wait. The queue does not enforce it: callers ask <see cref="HasRoom"/> before they queue the
/// calls of a message that may be skipped, and queue the few that must not be lost (a closure, a state change) regardless.
/// </param>
/// <param name="maxBytes">How many bytes the messages those calls are for may have. The same holds for it.</param>
/// <param name="onError">Called with the exception of a handler that throws.</param>
internal sealed class CallbackQueue(int limit, long maxBytes, Action<Exception>? onError)
{
    private readonly Lock _sync = new();
    private readonly Queue<(Action Callback, int Size)> _queue = new();
    private long _bytes;
    private bool _running;

    /// <summary>How many calls wait. The one that is running is not counted.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>True once the app has worked off at least half of what may wait.</summary>
    public bool HasCaughtUp
    {
        get
        {
            lock (_sync)
            {
                return _queue.Count <= limit / 2 && _bytes <= maxBytes / 2;
            }
        }
    }

    /// <summary>
    /// Whether the handler calls of one more message may be queued: they fit under the limits, or nothing is waiting (so
    /// a message with more handlers than the limit is not held back for good).
    /// </summary>
    /// <param name="calls">How many calls there are.</param>
    /// <param name="size">How many bytes the message has.</param>
    public bool HasRoom(int calls, int size)
    {
        lock (_sync)
        {
            return _queue.Count == 0 || (_queue.Count + calls <= limit && _bytes + size <= maxBytes);
        }
    }

    /// <summary>What each call counts for when a message of <paramref name="size"/> bytes is shared by its calls.</summary>
    public static int Share(int size, int calls) => calls == 0 ? 0 : ((size - 1) / calls) + 1;

    /// <param name="callback">The call.</param>
    /// <param name="size">Its share of the bytes of the message it is for (<see cref="Share"/>).</param>
    public void Enqueue(Action callback, int size = 0)
    {
        lock (_sync)
        {
            _queue.Enqueue((callback, size));
            _bytes += size;
            if (_running)
            {
                return;
            }

            _running = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static queue => queue.Run(), this, preferLocal: false);
    }

    private void Run()
    {
        while (true)
        {
            Action callback;
            lock (_sync)
            {
                if (!_queue.TryDequeue(out (Action Callback, int Size) next))
                {
                    _running = false;
                    return;
                }

                callback = next.Callback;
                _bytes -= next.Size;
            }

            try
            {
                callback();
            }
            catch (Exception exception)
            {
                Report(exception);
            }
        }
    }

    private void Report(Exception exception)
    {
        try
        {
            onError?.Invoke(exception);
        }
        catch
        {
            // A failing error handler has nowhere left to report to.
        }
    }
}
