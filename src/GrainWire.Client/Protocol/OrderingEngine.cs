namespace GrainWire.Client.Protocol;

/// <summary>
/// Turns what arrives from the network (possibly late, twice, out of order, or not at all) into what the app may see:
/// a snapshot, then that player's events in order, each exactly once. It does no I/O and owns no timers: callers pass
/// in the current time and act on the returned actions. That keeps it testable against any network behaviour.
/// </summary>
/// <remarks>
/// Times are milliseconds on any clock that never goes backwards, such as <see cref="Environment.TickCount64"/>.
/// An engine is not thread-safe: one room has one engine, used by one caller at a time.
/// </remarks>
public sealed class OrderingEngine
{
    private const int MaxRetired = 16;
    private readonly long _gapWait;
    private readonly long _syncInterval;
    private readonly long _syncRetry;
    private readonly int _maxBuffered;
    private readonly long _maxBufferedBytes;
    private readonly List<EventEnvelope> _buffer = [];
    private long _bufferedBytes;
    private readonly List<(string Incarnation, string Epoch)> _retired = [];
    private SnapshotEnvelope? _refused;
    private string? _incarnation;
    private string? _epoch;
    private long _position;
    private bool _hasBaseline;
    private long? _waitingSince;
    private long? _lastSyncAt;
    private long _lastActivityAt;

    // The client's place in the room's history: the position of the newest kept event applied, or of the newest
    // snapshot applied, whichever is later. It belongs to the incarnation the client follows.
    private long _history;

    // The lowest position of a kept event that was applied here but never given to the app (see HistoryNotGiven).
    private long? _notGivenFrom;

    // A snapshot that was held back because applying it could have skipped kept events (see ReceiveSnapshot).
    private SnapshotEnvelope? _held;

    public OrderingEngine(OrderingOptions options, long now)
    {
        ArgumentNullException.ThrowIfNull(options);
        _gapWait = (long)options.GapWait.TotalMilliseconds;
        _syncInterval = (long)options.SyncInterval.TotalMilliseconds;
        _syncRetry = (long)options.SyncRetry.TotalMilliseconds;
        _maxBuffered = options.MaxBuffered;
        _maxBufferedBytes = options.MaxBufferedBytes;
        _lastActivityAt = now;
    }

    /// <summary>What the client has processed so far; sent with a sync request.</summary>
    public StreamPosition Current => new(_incarnation, _epoch, _position, HistoryToSend);

    /// <summary>True once a snapshot has been processed.</summary>
    public bool Ready => _hasBaseline;

    /// <summary>
    /// Says that the app was not given the kept events from history position <paramref name="from"/> on, although
    /// they were applied here: the caller dropped their handler calls. The place the client names to the server goes
    /// back to just before them, and stays there until a snapshot's catch-up has brought them again.
    /// </summary>
    /// <param name="from">The position of the first kept event the app was not given.</param>
    public void HistoryNotGiven(long from)
    {
        if (_notGivenFrom is not { } known || from < known)
        {
            _notGivenFrom = from;
        }
    }

    /// <summary>Call when a snapshot should have arrived (after a successful join) but may have been lost.</summary>
    public void ExpectBaseline(long now)
    {
        if (!_hasBaseline)
        {
            _waitingSince ??= now;
        }
    }

    public IReadOnlyList<OrderingAction> ReceiveSnapshot(SnapshotEnvelope snapshot, long now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _lastActivityAt = now;
        _refused = null;
        if (_hasBaseline)
        {
            if (IsCurrentStream(snapshot.Incarnation, snapshot.Epoch))
            {
                // An older baseline of the stream we are already following would move the app backwards.
                if (snapshot.At < _position)
                {
                    return [];
                }
            }
            else if (_retired.Contains((snapshot.Incarnation, snapshot.Epoch)))
            {
                // A stream the client has left does not come back, so this snapshot was on its way for a long time.
                // Following it would show the app an old state, and events it already has a second time. It is kept
                // for the one case in which the server says otherwise (see ConfirmResynced).
                _refused = snapshot;
                return [];
            }

            if (CouldHideKeptEvents(snapshot))
            {
                // Held back, and the room is asked with the place; its answer carries the catch-up (see ConfirmInSync
                // for the other answer).
                _held = snapshot;
                _lastSyncAt = now;
                return [SyncAction.Instance];
            }
        }

        return Accept(snapshot, now);
    }

    public IReadOnlyList<OrderingAction> ReceiveEvent(EventEnvelope @event, long now)
    {
        ArgumentNullException.ThrowIfNull(@event);
        _lastActivityAt = now;

        // Before any snapshot, or from another epoch or incarnation: it can only be placed once a snapshot arrives.
        if (!_hasBaseline || !IsCurrentStream(@event.Incarnation, @event.Epoch))
        {
            Hold(@event);
            _waitingSince ??= now;
            return [];
        }

        if (@event.Seq <= _position)
        {
            return [];
        }

        if (@event.Seq == _position + 1)
        {
            _position = @event.Seq;
            Reached(@event);
            List<OrderingAction> actions = [new EventAction(@event)];
            Drain(actions);
            UpdateWaiting(now);
            return actions;
        }

        // A gap. Hold the event and give the missing ones a moment to arrive.
        Hold(@event);
        _waitingSince ??= now;
        return [];
    }

    /// <summary>The server answered a sync with "in-sync": this stream is the current one and nothing up to the position is missing.</summary>
    /// <returns>
    /// What to apply. Empty, unless a snapshot was held back for the answer to this sync and can be applied now.
    /// </returns>
    public IReadOnlyList<OrderingAction> ConfirmInSync(long now)
    {
        _lastActivityAt = now;

        // Anything held from another epoch or incarnation is stale, because the server just confirmed which stream is
        // current. Keeping it would make the client ask for a sync again and again. Later events of this stream were sent
        // after the server answered, so they stay: the ones before them arrive, or the next sync brings a snapshot.
        DropUnusable();

        // A snapshot was held back because kept events might have been missed. The server says the client has every
        // event sent to it, so none was: the events in between arrived while the sync was on its way. The snapshot's
        // history position is then the client's place, and the snapshot is applied unless it is older than where the
        // client is by now. Not so while the app is owed kept events it was not given (HistoryNotGiven): "in sync"
        // speaks of what arrived here, not of what reached the app, and applying the snapshot would write the debt
        // off. The held snapshot is dropped, and the caller's next snapshot, asked for with the place, pays it.
        SnapshotEnvelope? held = _held;
        _held = null;
        if (held is not null && _notGivenFrom is null && IsCurrentStream(held.Incarnation, held.Epoch))
        {
            if (held.At >= _position)
            {
                return Accept(held, now);
            }

            _history = Math.Max(_history, held.History ?? 0);
        }

        UpdateWaiting(now);
        return [];
    }

    /// <summary>
    /// The server answered a sync with "resynced": just before, it sent a snapshot of the stream that is current, and
    /// the reply says which one. If that very snapshot was refused because it belongs to a stream the client had left,
    /// the client was wrong about which of the two streams is over (it had followed a late snapshot of an epoch it had
    /// never seen), and the snapshot is applied after all.
    /// </summary>
    /// <param name="incarnation">The reply's <c>ri</c>, or null when it has none.</param>
    /// <param name="epoch">The reply's <c>se</c>, or null when it has none.</param>
    /// <param name="at">The reply's <c>at</c>, or null when it has none.</param>
    /// <param name="now">The current time.</param>
    public IReadOnlyList<OrderingAction> ConfirmResynced(string? incarnation, string? epoch, long? at, long now)
    {
        // That a refused snapshot arrived after the sync was sent does not make it the answer: the answer can be lost,
        // and a late snapshot of the stream that really is over can arrive in its place. So it has to be the snapshot
        // the reply names, and a reply that names none (an older server) overrides nothing. Only the last snapshot to
        // arrive is kept.
        if (_refused is not { } snapshot || snapshot.Incarnation != incarnation || snapshot.Epoch != epoch || snapshot.At != at)
        {
            return [];
        }

        if (CouldHideKeptEvents(snapshot))
        {
            // The sync named no place, since the client has seen no kept event. The next one does, and Tick sends it.
            _held = snapshot;
            _refused = null;
            return [];
        }

        return Accept(snapshot, now);
    }

    /// <summary>Call regularly. Returns a <see cref="SyncAction"/> when the client should check itself against the server.</summary>
    public IReadOnlyList<OrderingAction> Tick(long now)
    {
        bool behind = (_held is not null || (_waitingSince is { } since && now - since >= _gapWait)) && (_lastSyncAt is not { } retried || now - retried >= _syncRetry);
        bool idle = _hasBaseline && now - _lastActivityAt >= _syncInterval && (_lastSyncAt is not { } synced || now - synced >= _syncInterval);
        if (!behind && !idle)
        {
            return [];
        }

        _lastSyncAt = now;
        return [SyncAction.Instance];
    }

    /// <summary>
    /// True for a snapshot without a catch-up whose history has moved past the client's place: the room did not know
    /// that place. Kept events may have been missed, unless the snapshot is of the stream the client follows, at the
    /// very position the client has reached, and the app was given all of it: then every event sent to this player is
    /// here already.
    /// </summary>
    private bool CouldHideKeptEvents(SnapshotEnvelope snapshot) =>
        snapshot.Incarnation == _incarnation && snapshot.After is null && (snapshot.History ?? 0) > Place
        && !(snapshot.Epoch == _epoch && snapshot.At == _position && _notGivenFrom is null);

    private bool IsCurrentStream(string incarnation, string epoch) => incarnation == _incarnation && epoch == _epoch;

    /// <summary>
    /// The place to name to the server, or null when there is nothing to tell it: the client has seen no kept event
    /// and waits for no catch-up. A room that keeps nothing therefore never sees a place.
    /// </summary>
    private long? HistoryToSend => Place > 0 || _held is not null || _notGivenFrom is not null ? Place : null;

    /// <summary>The position of the last kept event the app was given.</summary>
    private long Place => _notGivenFrom is { } from ? Math.Min(from - 1, _history) : _history;

    private void Reached(EventEnvelope @event)
    {
        if (@event.History is { } position && position > _history)
        {
            _history = position;
        }
    }

    private List<OrderingAction> Accept(SnapshotEnvelope snapshot, long now)
    {
        // The place belongs to an incarnation: a room created again under the same id starts its history over.
        bool known = _hasBaseline && snapshot.Incarnation == _incarnation;
        long place = known ? Place : 0;

        // Of the catch-up, the app gets what it does not have yet. Events may be missing between the place and the
        // catch-up when the room says so, or when the catch-up was computed from a later place than the client's.
        List<HistoryEvent>? replayed = null;
        bool gap = false;
        if (snapshot.After is { } after)
        {
            gap = snapshot.Gap || after > place;
            foreach (HistoryEvent missed in snapshot.Missed)
            {
                if (missed.Position > place)
                {
                    (replayed ??= []).Add(missed);
                }
            }
        }

        // The app is still owed what it was not given beyond the snapshot's own history: a snapshot that was on its way
        // for a long time says nothing of it. Only another incarnation writes it off.
        long covered = snapshot.History ?? 0;
        _notGivenFrom = known && covered < _history && _notGivenFrom is { } from ? Math.Max(from, covered + 1) : null;
        _history = Math.Max(known ? _history : 0, covered);
        _held = null;

        if (_hasBaseline && !IsCurrentStream(snapshot.Incarnation, snapshot.Epoch))
        {
            // The stream the client leaves here is over. Only the last few are remembered: a snapshot is not on its
            // way for as long as it takes a room to restart that often.
            _retired.Add((_incarnation!, _epoch!));
            if (_retired.Count > MaxRetired)
            {
                _retired.RemoveAt(0);
            }
        }

        _retired.Remove((snapshot.Incarnation, snapshot.Epoch));
        _refused = null;
        _incarnation = snapshot.Incarnation;
        _epoch = snapshot.Epoch;
        _position = snapshot.At;
        _hasBaseline = true;
        DropUnusable();

        List<OrderingAction> actions = [new SnapshotAction(snapshot) { Replayed = replayed ?? [], HistoryGap = gap, Place = place }];
        Drain(actions);
        UpdateWaiting(now);
        if (_notGivenFrom is not null)
        {
            // Asked at once: the caller takes a snapshot for the end of what it skipped, and would not ask by itself.
            _lastSyncAt = now;
            actions.Add(SyncAction.Instance);
        }

        return actions;
    }

    private void DropUnusable()
    {
        if (_buffer.RemoveAll(held => !IsCurrentStream(held.Incarnation, held.Epoch) || held.Seq <= _position) > 0)
        {
            _bufferedBytes = _buffer.Sum(held => (long)held.Size);
        }
    }

    private void RemoveAt(int index)
    {
        _bufferedBytes -= _buffer[index].Size;
        _buffer.RemoveAt(index);
    }

    private void Hold(EventEnvelope @event)
    {
        foreach (EventEnvelope held in _buffer)
        {
            if (held.Incarnation == @event.Incarnation && held.Epoch == @event.Epoch && held.Seq == @event.Seq)
            {
                return;
            }
        }

        _buffer.Add(@event);
        _bufferedBytes += @event.Size;
        while (_buffer.Count > _maxBuffered || (_bufferedBytes > _maxBufferedBytes && _buffer.Count > 1))
        {
            RemoveAt(0);
        }
    }

    private void Drain(List<OrderingAction> actions)
    {
        while (true)
        {
            int index = _buffer.FindIndex(held => IsCurrentStream(held.Incarnation, held.Epoch) && held.Seq == _position + 1);
            if (index < 0)
            {
                return;
            }

            EventEnvelope next = _buffer[index];
            RemoveAt(index);
            _position = next.Seq;
            Reached(next);
            actions.Add(new EventAction(next));
        }
    }

    private void UpdateWaiting(long now)
    {
        if (_buffer.Count == 0)
        {
            _waitingSince = null;
        }
        else
        {
            _waitingSince ??= now;
        }
    }
}
