using System.Text;
using GrainWire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Timers;

namespace GrainWire.Internal;

/// <summary>A room that a look can read. Implemented explicitly by <see cref="RoomGrain{TState}"/>; no grain interface.</summary>
internal interface IInspectedRoom
{
    /// <summary>
    /// Reads the room for a look. Called only by the tick of a <see cref="RoomLook"/>, in the room's own turn between its
    /// operations. It starts no operation and changes nothing: no lease, no connection, no event, no save, no activity.
    /// Its summary notes it as what has the turn (<see cref="TurnKind.Inspect"/>) while the room's code runs for it.
    /// </summary>
    /// <returns>The room, or null when it does not exist any more or has stopped.</returns>
    RoomDetails? Inspect();
}

/// <summary>
/// A look into one room (design 6.5). The room is not called: a call would wake a room that has gone to sleep, and
/// waking starts grace periods and deadlines that run its hooks. Instead a one-time grain timer is queued on the
/// activation its summary points to. Orleans gives the tick a turn like any other message, never forwards it to another
/// activation (it is local-only), and drops it when the activation is gone; it does not interleave with an operation, and
/// with <c>KeepAlive = false</c> it does not keep a watched room awake. One look waits in a room at a time: it stays on
/// the summary until its tick has run or the activation has ended, and everyone who asks meanwhile gets that one.
/// </summary>
internal sealed class RoomLook
{
    /// <summary>How long one who asks waits for the room's turn before the summary alone is answered.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>The largest serialized state that is sent, in bytes.</summary>
    public const int MaxStateBytes = 262_144;

    /// <summary>How long after a state that was too large the room's state is not serialized for a look again.</summary>
    public static readonly TimeSpan StateHold = TimeSpan.FromMinutes(1);

    /// <summary>The most members a look lists.</summary>
    public const int MaxMembers = 500;

    /// <summary>The most deadlines a look lists.</summary>
    public const int MaxDeadlines = 100;

    /// <summary>The most bytes, in UTF-8, of the texts of the members and deadlines a look lists together.</summary>
    public const int MaxListBytes = 262_144;

    /// <summary>The most characters of the error of a state that could not be shown.</summary>
    public const int MaxStateError = 500;

    // Due at once, once; queued behind the room's operation and not keeping the room awake.
    private static readonly GrainTimerCreationOptions s_tick = new()
    {
        DueTime = TimeSpan.Zero, Period = Timeout.InfiniteTimeSpan, KeepAlive = false, Interleave = false
    };

    // The latest due first, so that the queue of the soonest has the latest on top; equal times by name.
    private static readonly Comparer<(DateTimeOffset Due, string Name)> s_latestFirst =
        Comparer<(DateTimeOffset Due, string Name)>.Create(static (x, y) =>
        {
            int byDue = y.Due.CompareTo(x.Due);
            return byDue != 0 ? byDue : string.CompareOrdinal(y.Name, x.Name);
        });

    private readonly RoomSummary _summary;
    private readonly TaskCompletionSource<RoomDetails?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private IGrainTimer? _timer;
    private bool _ended;
    private bool _queued;

    private RoomLook(RoomSummary summary) => _summary = summary;

    /// <summary>
    /// The room as its tick read it, or null when the room did not exist any more or its activation ended first. Faults
    /// only when the look could not be queued or the room failed to read itself, which is a bug.
    /// </summary>
    public Task<RoomDetails?> Answer => _answer.Task;

    /// <summary>
    /// Whether the registration returned the tick's timer, so that the tick was queued on the activation. False while it
    /// has not returned, and when it threw, for example because the activation had ended and disposed its services.
    /// Only tests read it.
    /// </summary>
    public bool Queued => Volatile.Read(ref _queued);

    /// <summary>Looks into the room of <paramref name="summary"/>, sharing the look that waits there already, if any.</summary>
    /// <param name="summary">The room's summary, from the silo's table.</param>
    /// <param name="wait">How long to wait for the room's turn.</param>
    /// <returns>The room, or null when it is not active (any more).</returns>
    /// <exception cref="TimeoutException">The room did not get to the look within <paramref name="wait"/>; the look still waits.</exception>
    public static Task<RoomDetails?> At(RoomSummary summary, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return For(summary).Answer.WaitAsync(wait);
    }

    /// <summary>The look that waits in the room of <paramref name="summary"/>: the one there is, or a new one that is queued.</summary>
    /// <param name="summary">The room's summary.</param>
    /// <returns>The look.</returns>
    public static RoomLook For(RoomSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        while (true)
        {
            if (summary.Look is { } waiting)
            {
                return waiting;
            }

            RoomLook look = new(summary);
            if (summary.TryBeginLook(look))
            {
                look.Start();
                return look;
            }
        }
    }

    /// <summary>
    /// Reads what a room shows for a look, bounded: its state through its serializer, the deadlines due first and the
    /// first members. Called by the room, in its turn. Never throws for the room's own code: a state that cannot be read
    /// or serialized is answered as <see cref="LookOutcome.StateFailed"/>.
    /// </summary>
    /// <param name="row">The room's row, made in the same turn.</param>
    /// <param name="summary">The room's summary, which keeps when a state that was too large may be serialized again.</param>
    /// <param name="getState">What the room shows as its state (<c>GetInspectedState</c>); null shows none.</param>
    /// <param name="serializer">The room's serializer.</param>
    /// <param name="time">The room's clock.</param>
    /// <param name="deadlines">The room's deadlines.</param>
    /// <param name="members">The room's members, in their order.</param>
    /// <param name="runtime">A member's presence and number of attached connections in this activation, by player id.</param>
    /// <param name="keptEvents">How many kept events the room's record holds (<see cref="RoomDetails.KeptEvents"/>).</param>
    /// <returns>The room's details; the caller adds its problems.</returns>
    public static RoomDetails Read(RoomRow row, RoomSummary summary, Func<object?> getState, IRoomSerializer serializer, TimeProvider time,
        IReadOnlyDictionary<string, DateTimeOffset> deadlines, IReadOnlyCollection<MemberRecord> members,
        Func<string, (PresenceStatus Presence, int Connections)> runtime, long keptEvents)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(getState);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(deadlines);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(runtime);
        (LookOutcome outcome, byte[]? state, int stateBytes, string? error) = ReadState(summary, getState, serializer, time);

        // The deadlines first, then the members, from one budget of bytes, each row counted before it is made.
        int left = MaxListBytes;
        bool truncated = false;
        List<DeadlineRow> deadlineRows = new(Math.Min(deadlines.Count, MaxDeadlines));
        foreach ((DateTimeOffset due, string name) in Soonest(deadlines))
        {
            string cut = Cut(name, ref truncated);
            int bytes = Encoding.UTF8.GetByteCount(cut);
            if (bytes > left)
            {
                break;
            }

            left -= bytes;
            deadlineRows.Add(new DeadlineRow(cut, due));
        }

        List<MemberRow> memberRows = new(Math.Min(members.Count, MaxMembers));
        foreach (MemberRecord member in members)
        {
            if (memberRows.Count == MaxMembers)
            {
                break;
            }

            string player = Cut(member.Player, ref truncated);
            string? role = member.Role is null ? null : Cut(member.Role, ref truncated);
            int bytes = Encoding.UTF8.GetByteCount(player) + (role is null ? 0 : Encoding.UTF8.GetByteCount(role));
            if (bytes > left)
            {
                break;
            }

            left -= bytes;
            (PresenceStatus presence, int connections) = runtime(member.Player);
            memberRows.Add(new MemberRow(player, role, presence, member.JoinedAt, connections));
        }

        return new RoomDetails
        {
            Room = row,
            Outcome = outcome,
            State = state,
            StateBytes = stateBytes,
            StateError = error,
            Members = memberRows,
            MemberCount = members.Count,
            Deadlines = deadlineRows,
            DeadlineCount = deadlines.Count,
            Truncated = truncated || memberRows.Count < members.Count || deadlineRows.Count < deadlines.Count,
            KeptEvents = keptEvents,
        };
    }

    /// <summary>Queues the tick. It can run before the registration returns the timer: whoever comes second disposes it.</summary>
    private void Start()
    {
        IGrainContext context = _summary.Context;

        // The tick, or the end of the activation, after which the tick never runs. WhenAny lets go of Deactivated once the
        // answer is there, so that a room that lives long holds on to no look that has ended. Safe: the state is this look.
        _ = Task.WhenAny(Answer, context.Deactivated).ContinueWith(static (_, look) => ((RoomLook)look!).End(null, null), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        IGrainTimer timer;
        try
        {
            ITimerRegistry timers = context.ActivationServices.GetRequiredService<ITimerRegistry>();
            timer = timers.RegisterGrainTimer(context, static (look, _) => look.Tick(), this, s_tick);
        }
        catch (Exception ex)
        {
            // An activation that has ended has disposed its services: the room is not active. Anything else is a bug,
            // which everyone who waits for this look learns of.
            End(null, ex is ObjectDisposedException ? null : ex);
            return;
        }

        Volatile.Write(ref _queued, true);
        lock (_gate)
        {
            if (!_ended)
            {
                _timer = timer;
                return;
            }
        }

        timer.Dispose();
    }

    /// <summary>The tick, in the room's turn.</summary>
    private Task Tick()
    {
        try
        {
            End((_summary.Context.GrainInstance as IInspectedRoom)?.Inspect(), null);
        }
        catch (Exception ex)
        {
            End(null, ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Ends the look once: disposes its timer if the registration has returned it, takes the look off the summary, and
    /// gives everyone who waits the answer. Any thread may call it.
    /// </summary>
    private void End(RoomDetails? details, Exception? failure)
    {
        IGrainTimer? timer;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
        _summary.EndLook(this);
        if (failure is null)
        {
            _answer.TrySetResult(details);
        }
        else
        {
            _answer.TrySetException(failure);
        }
    }

    /// <summary>
    /// The state the room shows: none while one that was too large is held back, or what <paramref name="getState"/>
    /// gives, serialized, unless it fails or is too large.
    /// </summary>
    private static (LookOutcome Outcome, byte[]? State, int Bytes, string? Error) ReadState(RoomSummary summary, Func<object?> getState,
        IRoomSerializer serializer, TimeProvider time)
    {
        if (summary.IsStateHeld(time.GetUtcNow().UtcTicks, out int held))
        {
            return (LookOutcome.StateTooLarge, null, held, null);
        }

        byte[]? bytes;
        try
        {
            object? shown = getState();
            bytes = shown is null ? null : serializer.Serialize(shown);
        }
        catch (Exception ex)
        {
            return (LookOutcome.StateFailed, null, 0, ErrorOf(ex));
        }

        if (bytes is null)
        {
            return (LookOutcome.StateHidden, null, 0, null);
        }

        if (bytes.Length > MaxStateBytes)
        {
            // The serializer made the whole array before its length was known; the room waited for that, so not again soon.
            // The minute counts from now: the room's code and the serializer may have taken a long time.
            summary.HoldState(time.GetUtcNow().UtcTicks + StateHold.Ticks, bytes.Length);
            return (LookOutcome.StateTooLarge, null, bytes.Length, null);
        }

        return (LookOutcome.Ok, bytes, bytes.Length, null);
    }

    /// <summary>The <see cref="MaxDeadlines"/> deadlines due first, the soonest first, picked without sorting them all.</summary>
    private static (DateTimeOffset Due, string Name)[] Soonest(IReadOnlyDictionary<string, DateTimeOffset> deadlines)
    {
        PriorityQueue<string, (DateTimeOffset Due, string Name)> soonest = new(Math.Min(deadlines.Count, MaxDeadlines), s_latestFirst);
        foreach ((string name, DateTimeOffset due) in deadlines)
        {
            if (soonest.Count < MaxDeadlines)
            {
                soonest.Enqueue(name, (due, name));
            }
            else if (soonest.TryPeek(out _, out (DateTimeOffset Due, string Name) latest) && s_latestFirst.Compare((due, name), latest) > 0)
            {
                soonest.DequeueEnqueue(name, (due, name));
            }
        }

        // The queue gives the latest first.
        (DateTimeOffset Due, string Name)[] picked = new (DateTimeOffset, string)[soonest.Count];
        for (int i = picked.Length - 1; i >= 0; i--)
        {
            soonest.TryDequeue(out _, out picked[i]);
        }

        return picked;
    }

    /// <summary>
    /// The type and message of an exception, cut to <see cref="MaxStateError"/> characters. Never throws: a message that
    /// cannot be read is left out. Only what is kept is copied: a message can be of any length.
    /// </summary>
    private static string ErrorOf(Exception exception)
    {
        string message;
        try
        {
            message = exception.Message ?? "";
        }
        catch (Exception)
        {
            message = RoomProblem.UnreadableMessage;
        }

        Type type = exception.GetType();
        string typeName = type.FullName ?? type.Name;
        const string Separator = ": ";
        int fromType = Math.Min(typeName.Length, MaxStateError);
        int fromSeparator = Math.Min(Separator.Length, MaxStateError - fromType);
        int fromMessage = Math.Min(message.Length, MaxStateError - fromType - fromSeparator);
        string error = string.Concat(typeName.AsSpan(0, fromType), Separator.AsSpan(0, fromSeparator), message.AsSpan(0, fromMessage));

        // As a cut of the whole text would be: when something was left out, never between the two halves of a pair.
        bool cut = typeName.Length + Separator.Length + message.Length > MaxStateError;
        return cut && char.IsHighSurrogate(error[^1]) ? error[..^1] : error;
    }

    /// <summary>Cuts a text of a list to <see cref="RoomOrder.MaxText"/> characters, and notes when it did.</summary>
    private static string Cut(string text, ref bool truncated)
    {
        string cut = RoomOrder.Cut(text, RoomOrder.MaxText);
        truncated |= cut.Length != text.Length;
        return cut;
    }
}
