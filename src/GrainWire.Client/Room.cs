using System.Collections.Immutable;
using System.Text.Json;
using GrainWire.Client.Internal;
using GrainWire.Client.Protocol;

namespace GrainWire.Client;

/// <summary>
/// A room this client has joined. Events arrive in order, each exactly once; after a reconnect or a lost message the
/// room catches up through a fresh snapshot. See <see cref="Room{TView}"/> for the view.
/// </summary>
/// <remarks>
/// Handlers are called one at a time, in order, on a thread-pool thread, and may call back into the room. A handler
/// that takes long holds up the calls after it. When too many wait (<see cref="GrainWireClientOptions.MaxPendingHandlerCalls"/>),
/// the room skips ahead: it calls no handlers until the app has caught up, and then carries on from a fresh snapshot.
/// </remarks>
public abstract class Room
{
    private const long SnapshotRetryMs = 2_000;
    private static readonly TimeSpan s_housekeepingTimeout = TimeSpan.FromSeconds(5);

    // Everything below is guarded by the client's lock. Methods named ...Locked expect the caller to hold it.
    private readonly OrderingEngine _engine;
    private readonly byte[]? _joinData;

    private readonly Dictionary<string, ImmutableArray<Action<JsonElement, EventMeta>>> _eventHandlers =
        new(StringComparer.Ordinal);

    private readonly List<ReadyWaiter> _readyWaiters = [];
    private ImmutableArray<Action<string, JsonElement, EventMeta>> _anyHandlers = [];
    private ImmutableArray<Action<PresenceChange>> _presenceHandlers = [];
    private ImmutableArray<Action<ClosedInfo>> _closedHandlers = [];
    private List<Action>? _rejoinWaiters;
    private IReadOnlyList<Member> _members = [];

    // The least those members take in a message.
    private long _membersSize;
    private Member? _you;
    private RoomClosedReason? _closedReason;
    private bool _attached;

    // A snapshot came while the connection was not joined yet: the server has accepted the join, and its reply is next.
    private bool _accepted;
    private bool _joinedOnce;
    private TaskCompletionSource? _syncing;
    private TimeSpan _rejoinDelay;
    private long? _nextRejoinAt;

    // True while the app's handlers are too far behind for this room's calls to be queued (see CanCallHandlersLocked).
    private bool _skipping;
    private long? _snapshotAskedAt;

    // Where GetHistoryAsync continues without a position: the page ends before this history position. It is the
    // oldest kept event the app has been given in the incarnation named beside it.
    private long _pageBefore;
    private string? _pageIncarnation;

    // Counts the times a snapshot set _pageBefore anew. A page that was asked for before such a reset says nothing
    // about where the pages continue after it.
    private int _pageResets;

    // The end of the line of GetHistoryAsync calls that page without a position. Each one waits for the one before
    // it, so that it reads _pageBefore after that one has moved it: two at once would ask for the same page.
    private Task _paging = Task.CompletedTask;

    // The engine asked for a sync while this connection was not joined (a snapshot was held back in the middle of a
    // join). The sync goes out as soon as the join is over.
    private bool _syncOnceJoined;

    private protected Room(GrainWireClient client, string type, string id, byte[]? joinData)
    {
        Client = client;
        Type = type;
        Id = id;
        Key = $"{type}/{id}";
        _joinData = joinData;
        _rejoinDelay = client.Options.ReconnectDelay;
        _engine = new OrderingEngine(
            new OrderingOptions
            {
                GapWait = client.Options.GapWait,
                SyncInterval = client.Options.SyncInterval,
                MaxBufferedBytes = client.Options.MaxWaitingBytes,
            },
            GrainWireClient.Now);
    }

    /// <summary>The room type, as in <c>[RoomType("chess")]</c> on the server.</summary>
    public string Type { get; }

    /// <summary>The room id.</summary>
    public string Id { get; }

    /// <summary>The room's name on the wire: <c>type/id</c>.</summary>
    public string Key { get; }

    /// <summary>The members of the room, kept up to date from presence events.</summary>
    public IReadOnlyList<Member> Members
    {
        get
        {
            lock (Client.Gate)
            {
                return _members;
            }
        }
    }

    /// <summary>This player's own membership (role, status).</summary>
    public Member? You
    {
        get
        {
            lock (Client.Gate)
            {
                return _you;
            }
        }
    }

    /// <summary>True once the room has ended for this client: it left, was kicked or removed, or the room closed or was lost.</summary>
    public bool IsClosed => ClosedReason is not null;

    /// <summary>Why the room ended for this client, or null while it is open.</summary>
    public RoomClosedReason? ClosedReason
    {
        get
        {
            lock (Client.Gate)
            {
                return _closedReason;
            }
        }
    }

    private protected GrainWireClient Client { get; }

    private protected IReadOnlyList<Member> MembersLocked => _members;

    private protected Member? YouLocked => _you;

    /// <summary>Whether the last snapshot applied told of a gap in the kept events. A handler added later is told too.</summary>
    private protected bool HistoryGapLocked { get; private set; }

    /// <summary>Calls <paramref name="handler"/> for every app event with this name, in order. Dispose the result to stop.</summary>
    public IDisposable On<TData>(string name, Action<TData, EventMeta> handler)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        JsonSerializerOptions json = Client.Options.SerializerOptions!;
        Action<JsonElement, EventMeta> wrapped = (data, meta) =>
            handler(Payloads.Deserialize<TData>(data, json)!, meta);
        lock (Client.Gate)
        {
            _eventHandlers[name] = _eventHandlers.GetValueOrDefault(name, []).Add(wrapped);
        }

        return new Subscription(() =>
        {
            lock (Client.Gate)
            {
                if (!_eventHandlers.TryGetValue(name, out ImmutableArray<Action<JsonElement, EventMeta>> handlers))
                {
                    return;
                }

                handlers = handlers.Remove(wrapped);
                if (handlers.IsEmpty)
                {
                    _eventHandlers.Remove(name);
                }
                else
                {
                    _eventHandlers[name] = handlers;
                }
            }
        });
    }

    /// <summary>Calls <paramref name="handler"/> for every app event with this name, in order. Dispose the result to stop.</summary>
    public IDisposable On<TData>(string name, Action<TData> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return On<TData>(name, (data, _) => handler(data));
    }

    /// <summary>Calls <paramref name="handler"/> for every app event, in order, with the event's name and raw data.</summary>
    public IDisposable OnAny(Action<string, JsonElement, EventMeta> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (Client.Gate)
        {
            _anyHandlers = _anyHandlers.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (Client.Gate)
            {
                _anyHandlers = _anyHandlers.Remove(handler);
            }
        });
    }

    /// <summary>Calls <paramref name="handler"/> when a member joins, drops ("reconnecting"), comes back ("online"), leaves, or changes role.</summary>
    public IDisposable OnPresence(Action<PresenceChange> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (Client.Gate)
        {
            _presenceHandlers = _presenceHandlers.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (Client.Gate)
            {
                _presenceHandlers = _presenceHandlers.Remove(handler);
            }
        });
    }

    /// <summary>Calls <paramref name="handler"/> once when the room ends for this client: closed, kicked, removed, or lost on the server.</summary>
    public IDisposable OnClosed(Action<ClosedInfo> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (Client.Gate)
        {
            _closedHandlers = _closedHandlers.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (Client.Gate)
            {
                _closedHandlers = _closedHandlers.Remove(handler);
            }
        });
    }

    /// <summary>
    /// Sends a command and waits for the outcome. Completes with the handler's return value once the command has
    /// committed.
    /// </summary>
    /// <param name="name">The command name, as in <c>[OnMessage("move")]</c> on the server.</param>
    /// <param name="data">The command payload, serialized as JSON.</param>
    /// <param name="timeout">
    /// How long to wait for a reply, at most 5 minutes. Defaults to <see cref="GrainWireClientOptions.RequestTimeout"/>.
    /// </param>
    /// <param name="cancellationToken">Stops waiting and re-sending. A command that was already sent may still be applied.</param>
    /// <exception cref="RejectedException">The room refused the command.</exception>
    /// <exception cref="RoomException">The command could not be processed.</exception>
    /// <exception cref="OutcomeUnknownException">
    /// No reply arrived in time, or before the client was closed. Until then the command is re-sent with the same command
    /// id, so it cannot run twice.
    /// </exception>
    /// <exception cref="RoomClosedException">The room is closed for this client.</exception>
    /// <exception cref="NotConnectedException">There is no connection right now.</exception>
    /// <exception cref="NotSentException">
    /// The server does not take the command as it is: its MQTT QoS, its size, or data that the connection's format cannot
    /// carry. It was not sent, and nothing changed.
    /// </exception>
    public async Task<TResult> RequestAsync<TResult>(string name, object? data = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        JsonElement result = await RequestCoreAsync(name, data, timeout, cancellationToken).ConfigureAwait(false);
        return Payloads.Deserialize<TResult>(result, Client.Options.SerializerOptions!)!;
    }

    /// <summary>Sends a command and waits until it has committed, ignoring any return value. See <see cref="RequestAsync{TResult}"/>.</summary>
    public Task RequestAsync(string name, object? data = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RequestCoreAsync(name, data, timeout, cancellationToken);

    /// <summary>Sends a command without waiting for a reply. Nothing reports whether it was applied.</summary>
    /// <exception cref="RoomClosedException">The room is closed for this client.</exception>
    /// <exception cref="NotConnectedException">
    /// It was not sent: there is no connection right now, or there is a new one and the room has not been joined again
    /// on it yet. That can be so while <see cref="GrainWireClient.State"/> is <see cref="ConnectionState.Connected"/>,
    /// also in a handler of <see cref="GrainWireClient.StateChanged"/>. A request waits for the room instead.
    /// </exception>
    /// <exception cref="NotSentException">
    /// The server does not take the command as it is: its MQTT QoS, its size, or data that the connection's format cannot
    /// carry.
    /// </exception>
    public void Send(string name, object? data = null)
    {
        Wire.EnsureName(name, nameof(name));
        byte[]? dataJson = Payloads.Serialize(data, Client.Options.SerializerOptions!);
        lock (Client.Gate)
        {
            EnsureOpenLocked();

            // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
            if (!TakesCommandsLocked)
            {
                throw Client.QoSRefusedLocked ?? (Exception)new NotConnectedException("The room has not been joined again yet.");
            }

            byte[] payload = ClientPayload.Command(GrainWireClient.NewCommandId(), _engine.Current.Incarnation,
                dataJson, noReply: true);
            if (!Client.TryPublishLocked(Wire.RoomTopic(Key, Wire.CommandPrefix + name), payload, out NotSentException? never)
                && never is not null)
            {
                throw never;
            }
        }
    }

    /// <summary>
    /// Reads a page of the events the room keeps (<c>keep: true</c> on the server), backwards. A page holds the kept
    /// events that were sent to this player, oldest first; they are returned, not passed to the event handlers.
    /// </summary>
    /// <remarks>
    /// Without <paramref name="before"/> the pages follow one another: the first call returns the kept events just
    /// before the ones this room has given the app since it joined, and each further call the page before that, so
    /// nothing is returned twice. After a snapshot with <see cref="SnapshotInfo.HistoryGap"/> the calls start again
    /// just before the events that were replayed with it.
    /// </remarks>
    /// <param name="limit">The most events to return, 1 to 100. The server returns 50 when it is null, and fewer when their payloads are large.</param>
    /// <param name="before">Return events before this history position (<see cref="EventMeta.History"/>, <see cref="HistoryEvent.Position"/>). Null continues where the last call without it ended.</param>
    /// <param name="cancellationToken">Stops waiting for the reply.</param>
    /// <returns>The page, and whether older kept events may still be read.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not 1 to 100, or <paramref name="before"/> is less than 1.</exception>
    /// <exception cref="RoomClosedException">The room is closed for this client.</exception>
    /// <exception cref="NotConnectedException">There is no connection.</exception>
    /// <exception cref="RoomException">The room could not answer.</exception>
    /// <exception cref="OutcomeUnknownException">No reply arrived in time.</exception>
    public async Task<HistoryPage> GetHistoryAsync(int? limit = null, long? before = null, CancellationToken cancellationToken = default)
    {
        if (limit is { } count)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(count, 1, nameof(limit));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 100, nameof(limit));
        }

        if (before is { } position)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(position, 1, nameof(before));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (before is not null)
        {
            // A page from a position the app names depends on no other page.
            return await ReadHistoryAsync(limit, before, cancellationToken).ConfigureAwait(false);
        }

        // Pages without a position follow one another, so the calls take turns. This call's turn is over when its
        // own request is, and the turn before it: a call that gives up while it waits must not let the one behind it
        // go ahead of a request that is still on its way.
        TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (Client.Gate)
        {
            previous = _paging;
            _paging = turn.Task;
        }

        try
        {
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await ReadHistoryAsync(limit, null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = previous.ContinueWith(
                static (_, state) => ((TaskCompletionSource)state!).TrySetResult(), turn, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task<HistoryPage> ReadHistoryAsync(int? limit, long? before, CancellationToken cancellationToken)
    {
        TaskCompletionSource<HistoryPage> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingRequest pending;
        lock (Client.Gate)
        {
            EnsureOpenLocked();
            string? incarnation = _engine.Current.Incarnation;

            // Sent like a command: again under the same id until it is answered, and held back while the room is not joined.
            bool continues = before is null && incarnation is not null && _pageIncarnation == incarnation;
            long? from = continues ? _pageBefore : before;
            int resets = _pageResets;
            pending = Client.RequestLocked(RequestKind.Command, Key, Wire.History,
                commandId => ClientPayload.History(commandId, incarnation, from, limit), null,
                (reply, error) =>
                {
                    Exception? failure = reply is null ? error : InterpretLocked(reply);
                    if (failure is OperationCanceledException cancelled)
                    {
                        completion.TrySetCanceled(cancelled.CancellationToken);
                        return;
                    }

                    if (failure is not null)
                    {
                        completion.TrySetException(failure);
                        return;
                    }

                    // reply is not null here: a null reply always comes with its error, which was handled above.
                    // A snapshot that set the starting point anew while this page was on its way wins: the page
                    // is returned, and does not move where the next ones continue.
                    IReadOnlyList<HistoryEvent> events = reply!.Events ?? [];
                    if (continues && _pageResets == resets)
                    {
                        _pageBefore = reply.Next ?? (events.Count > 0 ? events[0].Position : _pageBefore);
                    }

                    completion.TrySetResult(new HistoryPage(events, reply.Next is not null));
                }, this)!;
        }

        using (cancellationToken.Register(() =>
                   Client.Abandon(pending, new OperationCanceledException(cancellationToken))))
        {
            return await completion.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Checks this room against the server now, instead of waiting for the next automatic check.</summary>
    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        Task over;
        lock (Client.Gate)
        {
            EnsureOpenLocked();
            over = RunSyncLocked();
        }

        await over.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops following the room on this connection. The player stays a member until the server's grace period ends.</summary>
    public async Task LeaveAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Client.Gate)
        {
            if (_closedReason is not null)
            {
                return;
            }

            CloseLocked(RoomClosedReason.Left, null, notify: false);
            PendingRequest? pending = Client.RequestLocked(RequestKind.Leave, Key, Wire.Leave, ClientPayload.Leave,
                s_housekeepingTimeout, (_, _) => done.TrySetResult());
            if (pending is null)
            {
                done.TrySetResult();
            }
        }

        await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- driven by the client

    /// <summary>
    /// True once the server has accepted a join, also while the first snapshot is still on its way. The user channel
    /// is joined on every connection from the moment the app has asked for it.
    /// </summary>
    internal bool NeedsRejoinLocked => _closedReason is null && !_attached && (_joinedOnce || IsUserChannel);

    /// <summary>
    /// True for the user channel (<see cref="GrainWireClient.User"/>): a room that never ends for the client. Whatever
    /// takes it away on the server, the client joins it again, and the server creates it anew if it has to.
    /// </summary>
    internal bool IsUserChannel { get; init; }

    // The user channel was taken away on the server: its place is no use in the channel that replaces it.
    private bool _channelPlaceLost;

    /// <summary>True while a join that failed waits to be tried again on this connection.</summary>
    internal bool RejoinIsScheduledLocked => _nextRejoinAt is not null;

    /// <summary>True while the gateway of the current connection knows this connection is in the room.</summary>
    internal bool IsAttachedLocked => _attached;

    /// <summary>
    /// True when the server takes a command from this connection now, as far as the client knows. A handler that is
    /// given the snapshot of a join can send at once: the snapshot comes before the reply.
    /// </summary>
    internal bool TakesCommandsLocked => _attached || _accepted;

    internal RoomClosedReason? ClosedReasonLocked => _closedReason;

    internal void JoinedLocked(long now)
    {
        _attached = true;
        _channelPlaceLost = false;
        _joinedOnce = true;
        _rejoinDelay = Client.Options.ReconnectDelay;
        _nextRejoinAt = null;
        _engine.ExpectBaseline(now);

        // What waited for the room goes out now, under its original command ids.
        Client.SendWaitingCommandsLocked(Key);
        if (_syncOnceJoined)
        {
            _syncOnceJoined = false;
            RunSyncLocked();
        }
    }

    /// <summary>
    /// Calls <paramref name="done"/> once the first snapshot has been processed: with a <see cref="RoomClosedException"/>
    /// when the room closes first, and with an <see cref="OutcomeUnknownException"/> when no snapshot arrives by
    /// <paramref name="deadline"/>.
    /// </summary>
    /// <returns>What waits for that, or null when <paramref name="done"/> was called already.</returns>
    internal ReadyWaiter? WhenReadyLocked(long deadline, string commandId, Action<Exception?> done)
    {
        if (_engine.Ready)
        {
            done(null);
        }
        else if (_closedReason is { } reason)
        {
            done(new RoomClosedException(reason));
        }
        else
        {
            ReadyWaiter waiter = new(deadline, commandId, done);
            _readyWaiters.Add(waiter);
            return waiter;
        }

        return null;
    }

    /// <summary>
    /// For the user channel. Completes once the first snapshot has been processed, so that a page of history asked for
    /// next continues from it. Fails at once with <see cref="NotConnectedException"/> when there is no connection or its
    /// server offers no channel, and with <see cref="OutcomeUnknownException"/> (command id "") when no snapshot arrives
    /// within the request timeout.
    /// </summary>
    internal async Task WhenReadyAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadyWaiter? waiter;
        lock (Client.Gate)
        {
            if (!Client.HasUserChannelLocked)
            {
                throw Client.IsConnectedLocked ? new NotConnectedException("This server does not offer the user channel.") : new NotConnectedException();
            }

            waiter = WhenReadyLocked(GrainWireClient.Now + (long)Client.Options.RequestTimeout.TotalMilliseconds, "", error =>
            {
                if (error is null)
                {
                    ready.TrySetResult();
                }
                else
                {
                    ready.TrySetException(error);
                }
            });
        }

        try
        {
            await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (waiter is not null)
        {
            // Without this, calls that were given up would pile up here until the snapshot arrives.
            lock (Client.Gate)
            {
                _readyWaiters.Remove(waiter);
            }

            throw;
        }
    }

    internal void ExpireWaitersLocked(long now)
    {
        if (_readyWaiters.Count == 0)
        {
            return;
        }

        foreach (ReadyWaiter waiter in _readyWaiters.ToArray())
        {
            if (now >= waiter.Deadline && _readyWaiters.Remove(waiter))
            {
                waiter.Done(new OutcomeUnknownException(waiter.CommandId));
            }
        }
    }

    internal void FailWaitersLocked(Exception error)
    {
        ReadyWaiter[] waiters = [.. _readyWaiters];
        _readyWaiters.Clear();
        foreach (ReadyWaiter waiter in waiters)
        {
            waiter.Done(error);
        }
    }

    internal void DisconnectedLocked()
    {
        _syncOnceJoined = false; // the reconnect joins again, and that join names the place
        DetachLocked();
        _nextRejoinAt = null; // the reconnect joins again
    }

    /// <summary>
    /// Joins again after a reconnect. The server keeps the seat and sends a fresh snapshot. <paramref name="then"/> is
    /// called when the attempt is over, whatever its outcome. An attempt that fails for a passing reason is repeated
    /// from <see cref="TickLocked"/>. One that fails because the connection will never take the join
    /// (<see cref="NotSentException"/>) is not repeated on that connection; the next connection joins again.
    /// </summary>
    internal void RejoinLocked(Action? then)
    {
        // A server that does not offer the user channel would refuse its join: the channel waits for one that does.
        if (_closedReason is not null || (IsUserChannel && !Client.HasUserChannelLocked))
        {
            then?.Invoke();
            return;
        }

        if (_rejoinWaiters is { } inFlight)
        {
            if (then is not null)
            {
                inFlight.Add(then);
            }

            return;
        }

        List<Action> waiters = [];
        if (then is not null)
        {
            waiters.Add(then);
        }

        _rejoinWaiters = waiters;

        // The room is told where this client is in its history, so that the snapshot of the join carries the kept
        // events it missed. A client that has seen no kept event names no place.
        StreamPosition position = _engine.Current;
        (string? incarnation, long? place) = (position.Incarnation, position.History);
        if (IsUserChannel)
        {
            // The user channel always names a place, so that it gets every notice kept while it was away. Without one
            // (a new client, or a channel that was taken away) it is 0: everything the channel still keeps.
            if (_channelPlaceLost || incarnation is null)
            {
                incarnation = null;
                place = 0;
            }
            else
            {
                place ??= 0;
            }
        }

        PendingRequest? pending = Client.RequestLocked(RequestKind.Join, Key, Wire.Join,
            commandId => ClientPayload.Join(commandId, create: false, null, _joinData, incarnation, place), null, (reply, error) =>
            {
                if (error is NotSentException)
                {
                    // This connection will never take the join: its QoS or its size is more than the server accepts, or
                    // its data cannot be put into the connection's format.
                    // Another try on it could not succeed, and each one would make a new request only to fail it.
                    // The room stays as it is, and the next connection, whose server may accept more, joins again.
                }
                else if (reply is null)
                {
                    // No reply in time. If the connection is gone, the reconnect joins again; if it is up, a later tick does.
                    RetryRejoinLaterLocked();
                }
                else if (reply.Status == ReplyStatus.Ok)
                {
                    JoinedLocked(GrainWireClient.Now);
                }
                else if (reply.Code == Wire.RoomNotFound)
                {
                    CloseLocked(RoomClosedReason.Lost, null, notify: true);
                }
                else if (reply.Status == ReplyStatus.Rejected || reply.Code == Wire.NotMember)
                {
                    CloseLocked(RoomClosedReason.Removed, reply.Reason, notify: true);
                }
                else
                {
                    // "unavailable" and the like: the room could not be reached just now (a silo is recovering, say).
                    RetryRejoinLaterLocked();
                }

                FinishRejoinLocked(waiters);
            });

        if (pending is null)
        {
            FinishRejoinLocked(waiters);
        }
    }

    /// <summary>
    /// The gateway answered a command with "not-joined": it does not know this connection is in the room. Joins again,
    /// unless a join is already waiting for its next try. The room's commands are sent again once it is back.
    /// </summary>
    internal void NotJoinedLocked()
    {
        if (_closedReason is null)
        {
            // Detached, so that a join which fails for a passing reason is tried again (see RetryRejoinLaterLocked).
            DetachLocked();
            if (_nextRejoinAt is not null)
            {
                return;
            }
        }

        RejoinLocked(null);
    }

    internal void ReceiveLocked(InboxEnvelope envelope, long now)
    {
        if (_closedReason is not null)
        {
            return;
        }

        switch (envelope)
        {
            case ClosedEnvelope closed:
                CloseLocked(closed.Reason, closed.Message, notify: true);
                break;
            case SnapshotEnvelope snapshot:
                _accepted |= Client.IsConnectedLocked;
                ApplyLocked(_engine.ReceiveSnapshot(snapshot, now));
                break;
            case EventEnvelope @event:
                ApplyLocked(_engine.ReceiveEvent(@event, now));
                break;
        }
    }

    internal void TickLocked(long now)
    {
        if (_closedReason is not null)
        {
            return;
        }

        if (!_attached)
        {
            // A join that failed for a passing reason is tried again while the connection stays up. Without this the
            // room would stay detached, and silently stale, until the connection happened to drop.
            if (_nextRejoinAt is { } due && now >= due)
            {
                _nextRejoinAt = null;
                RejoinLocked(null);
            }

            return;
        }

        // The app has caught up with what was queued: get the state as it is now, and carry on from there.
        if (_skipping && _syncing is null && Client.Callbacks.HasCaughtUp &&
            (_snapshotAskedAt is not { } askedAt || now - askedAt >= SnapshotRetryMs))
        {
            _snapshotAskedAt = now;
            RunSyncLocked(fresh: true);
        }

        if (_engine.Tick(now).Count > 0)
        {
            RunSyncLocked();
        }
    }

    /// <summary>Whether the handler calls of a snapshot may be queued. A snapshot is where a room that was skipping carries on.</summary>
    private bool CanCallSnapshotHandlersLocked(int calls, int size)
    {
        _skipping = !Client.Callbacks.HasRoom(Math.Max(calls, 1), size);
        return !_skipping;
    }

    internal void CloseLocked(RoomClosedReason reason, string? message, bool notify)
    {
        if (_closedReason is not null)
        {
            return;
        }

        if (IsUserChannel)
        {
            // Every player has a channel, so one that is gone (lost with its silo, say) is joined again, which creates
            // it anew. Its handlers stay. Its place belonged to the channel that is gone: the next join asks for the new
            // one's kept notices from the start.
            DetachLocked();
            _channelPlaceLost = true;
            RetryRejoinLaterLocked();
            return;
        }

        _closedReason = reason;
        DetachLocked();
        Client.ForgetLocked(this);
        FailWaitersLocked(new RoomClosedException(reason));
        if (notify && reason != RoomClosedReason.Left)
        {
            ClosedInfo info = new(reason, message);
            foreach (Action<ClosedInfo> handler in _closedHandlers)
            {
                Client.Callbacks.Enqueue(() => handler(info));
            }
        }
    }

    /// <summary>
    /// Called with every snapshot the ordering engine accepts, after the member list has been replaced. The
    /// implementation calls <see cref="BeginSnapshotCallsLocked"/> before it queues its snapshot handlers.
    /// </summary>
    private protected abstract void SnapshotAppliedLocked(SnapshotAction action, SnapshotInfo info);

    /// <summary>
    /// Whether the handler calls of a snapshot may be queued, together with those of the kept events that are replayed
    /// before it. When they may, the replayed events' calls are queued here, so they run before the snapshot's. When
    /// they may not, the room keeps skipping, and the replayed events count as not given to the app: the next
    /// snapshot brings them again.
    /// </summary>
    /// <param name="snapshotHandlers">How many snapshot handlers the caller is about to queue.</param>
    /// <param name="action">The snapshot and what is replayed before it.</param>
    /// <param name="share">What each of those calls counts for in the queue.</param>
    private protected bool BeginSnapshotCallsLocked(int snapshotHandlers, SnapshotAction action, out int share)
    {
        int calls = snapshotHandlers;
        foreach (HistoryEvent replayed in action.Replayed)
        {
            calls += _eventHandlers.GetValueOrDefault(replayed.Name, []).Length + _anyHandlers.Length;
        }

        share = CallbackQueue.Share(action.Snapshot.Size, calls);
        if (!CanCallSnapshotHandlersLocked(calls, action.Snapshot.Size))
        {
            // Only what this snapshot brought and the app did not get is owed. A snapshot that replayed nothing and
            // told of no gap leaves no debt: naming an older place for it would replay events the client never missed.
            if (action.Replayed.Count > 0 || action.HistoryGap)
            {
                _engine.HistoryNotGiven(action.Place + 1);
            }

            return false;
        }

        foreach (HistoryEvent replayed in action.Replayed)
        {
            QueueEventHandlersLocked(replayed.Name, replayed.Data, new EventMeta(0, replayed.Position, Replayed: true), share);
        }

        return true;
    }

    private async Task<JsonElement> RequestCoreAsync(string name, object? data, TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        Wire.EnsureName(name, nameof(name));
        if (timeout is { } patience)
        {
            GrainWireClientOptions.EnsurePatience(patience, nameof(timeout));
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[]? dataJson = Payloads.Serialize(data, Client.Options.SerializerOptions!);
        TaskCompletionSource<JsonElement> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingRequest pending;
        lock (Client.Gate)
        {
            EnsureOpenLocked();
            string? incarnation = _engine.Current.Incarnation;
            pending = Client.RequestLocked(RequestKind.Command, Key, Wire.CommandPrefix + name,
                commandId => ClientPayload.Command(commandId, incarnation, dataJson, noReply: false), timeout,
                (reply, error) =>
                {
                    Exception? failure = reply is null ? error : InterpretLocked(reply);
                    if (failure is OperationCanceledException cancelled)
                    {
                        completion.TrySetCanceled(cancelled.CancellationToken);
                    }
                    else if (failure is not null)
                    {
                        completion.TrySetException(failure);
                    }
                    else
                    {
                        completion.TrySetResult(reply!.Data);
                    }
                }, this)!;
        }

        using (cancellationToken.Register(() =>
                   Client.Abandon(pending, new OperationCanceledException(cancellationToken))))
        {
            return await completion.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the handler calls of one event may be queued. When the app's handlers are so far behind that they may
    /// not, the room starts skipping: it keeps following its stream, so <see cref="Members"/>, <see cref="You"/> and
    /// the view stay current, but calls no handlers until a snapshot can be handed to the app
    /// (<see cref="CanCallSnapshotHandlersLocked"/>). What the app sees is what it sees after a reconnect: events, then
    /// a snapshot that carries the effects of the events it missed, then the events after it.
    /// </summary>
    /// <param name="calls">How many calls there are.</param>
    /// <param name="size">How many bytes the event has.</param>
    private bool CanCallHandlersLocked(int calls, int size)
    {
        if (_skipping)
        {
            return false;
        }

        if (calls == 0 || Client.Callbacks.HasRoom(calls, size))
        {
            return true;
        }

        _skipping = true;
        return false;
    }

    /// <param name="fresh">Ask for a snapshot even when the client has every event.</param>
    /// <returns>Completes when the sync is over, whatever its outcome. All who ask while one is under way share it.</returns>
    private Task RunSyncLocked(bool fresh = false)
    {
        if (_closedReason is not null || !_attached)
        {
            return Task.CompletedTask;
        }

        if (_syncing is not null)
        {
            return _syncing.Task;
        }

        TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _syncing = over;
        StreamPosition position = _engine.Current;
        long seq = _engine.Ready && !fresh ? position.Seq : -1;
        PendingRequest? pending = Client.RequestLocked(RequestKind.Sync, Key, Wire.Sync,
            commandId => ClientPayload.Sync(commandId, position.Incarnation, position.Epoch, seq, position.History),
            s_housekeepingTimeout, (reply, _) =>
            {
                if (reply is not null)
                {
                    if (reply.Status == ReplyStatus.Ok)
                    {
                        if (reply.Code == Wire.InSync)
                        {
                            ApplyLocked(_engine.ConfirmInSync(GrainWireClient.Now));
                        }
                        else if (reply.Code == Wire.Resynced)
                        {
                            ApplyLocked(_engine.ConfirmResynced(reply.Incarnation, reply.Epoch, reply.At, GrainWireClient.Now));
                        }
                    }
                    else if (reply.Code == Wire.RoomNotFound)
                    {
                        CloseLocked(RoomClosedReason.Lost, null, notify: true);
                    }
                    else if (reply.Code == Wire.NotMember)
                    {
                        CloseLocked(RoomClosedReason.Removed, null, notify: true);
                    }
                    else if (reply.Code == Wire.NotJoined)
                    {
                        DetachLocked();
                        RejoinLocked(null);
                    }
                }

                // No reply: the engine asks again.
                FinishSyncLocked();
            });

        if (pending is null)
        {
            FinishSyncLocked();
        }
        else if (pending.MayHaveArrived)
        {
            ClientMetrics.Synced();
        }

        return over.Task;
    }

    private void FinishSyncLocked()
    {
        _syncing?.TrySetResult();
        _syncing = null;
    }

    private void DetachLocked()
    {
        _attached = false;
        _accepted = false;
    }

    /// <summary>Schedules another join, a little later each time (with jitter, so many clients do not all return at once).</summary>
    private void RetryRejoinLaterLocked()
    {
        if (_closedReason is not null || _attached)
        {
            return;
        }

        _nextRejoinAt = GrainWireClient.Now +
                        (long)(_rejoinDelay.TotalMilliseconds * (0.75 + (Random.Shared.NextDouble() * 0.5)));
        _rejoinDelay = _rejoinDelay * 2 < Client.Options.MaxReconnectDelay
            ? _rejoinDelay * 2
            : Client.Options.MaxReconnectDelay;
    }

    private void FinishRejoinLocked(List<Action> waiters)
    {
        if (ReferenceEquals(_rejoinWaiters, waiters))
        {
            _rejoinWaiters = null;
        }

        foreach (Action waiter in waiters.ToArray())
        {
            waiter();
        }
    }

    private void ApplyLocked(IReadOnlyList<OrderingAction> actions)
    {
        foreach (OrderingAction action in actions)
        {
            switch (action)
            {
                case SnapshotAction { Snapshot: { } snapshot } snapshotAction:
                    _members = Array.AsReadOnly(snapshot.Members.ToArray());
                    _membersSize = _members.Sum(SizeOf);
                    _you = snapshot.You;
                    ReadyWaiter[] waiters = [.. _readyWaiters];
                    _readyWaiters.Clear();
                    foreach (ReadyWaiter waiter in waiters)
                    {
                        waiter.Done(null);
                    }

                    // Pages of history asked for without a position end before what the app has been given: after a
                    // first snapshot, a new incarnation or a gap, that is where this snapshot's events begin.
                    if (_pageIncarnation != snapshot.Incarnation || snapshotAction.HistoryGap)
                    {
                        _pageResets++;
                        _pageIncarnation = snapshot.Incarnation;
                        _pageBefore = snapshotAction.Replayed.Count > 0
                            ? snapshotAction.Replayed[0].Position
                            : (snapshot.History ?? 0) + 1;
                    }

                    HistoryGapLocked = snapshotAction.HistoryGap;
                    SnapshotAppliedLocked(snapshotAction, new SnapshotInfo(_members, _you, snapshotAction.HistoryGap));
                    break;
                case EventAction { Event: { } @event }:
                    DeliverLocked(@event);
                    break;
                case SyncAction:
                    // The engine held a snapshot back and wants the room asked now. If a sync is already on its way,
                    // the engine asks again on a later tick. In the middle of a join the gateway would refuse a sync,
                    // so it waits for the join to end.
                    if (_attached)
                    {
                        RunSyncLocked();
                    }
                    else
                    {
                        _syncOnceJoined = true;
                    }

                    break;
            }
        }
    }

    private void DeliverLocked(EventEnvelope @event)
    {
        if (@event.Type == Wire.Presence)
        {
            if (InboxParser.Presence(@event.Data) is not { } presence)
            {
                return;
            }

            KeepMemberLocked(new Member(presence.Player, presence.Role, presence.Status));
            if (_you is { } you && you.Player == presence.Player)
            {
                _you = you with { Role = presence.Role, Status = presence.Status };
            }

            if (CanCallHandlersLocked(_presenceHandlers.Length, @event.Size))
            {
                int part = CallbackQueue.Share(@event.Size, _presenceHandlers.Length);
                foreach (Action<PresenceChange> handler in _presenceHandlers)
                {
                    Client.Callbacks.Enqueue(() => handler(presence), part);
                }
            }

            return;
        }

        if (@event.Type.StartsWith('$'))
        {
            return;
        }

        string name = @event.Type;
        int calls = _eventHandlers.GetValueOrDefault(name, []).Length + _anyHandlers.Length;
        if (!CanCallHandlersLocked(calls, @event.Size))
        {
            // The app does not get this event. If the room keeps it, the app is owed it: the engine then names a
            // place before it, and the snapshot the room carries on from replays it.
            if (@event.History is { } position)
            {
                _engine.HistoryNotGiven(position);
            }

            return;
        }

        QueueEventHandlersLocked(name, @event.Data, new EventMeta(@event.Seq, @event.History), CallbackQueue.Share(@event.Size, calls));
    }

    /// <summary>
    /// Takes a member's new state into the list. A snapshot lists every member, so a list that would not fit in the
    /// largest message the client accepts is none that a room can have: the member is left out of it then, until a
    /// snapshot has them.
    /// </summary>
    private void KeepMemberLocked(Member changed)
    {
        List<Member> members = new(_members.Count + 1);
        foreach (Member member in _members)
        {
            if (member.Player == changed.Player)
            {
                _membersSize -= SizeOf(member);
            }
            else
            {
                members.Add(member);
            }
        }

        if (changed.Status != MemberStatus.Left && _membersSize + SizeOf(changed) <= Client.Options.MaxIncomingMessageBytes)
        {
            _membersSize += SizeOf(changed);
            members.Add(changed);
        }

        _members = members.AsReadOnly();
    }

    /// <summary>The least a member takes in a message: 20 bytes and the texts, in any format.</summary>
    private static long SizeOf(Member member) => 20L + member.Player.Length + (member.Role?.Length ?? 0);

    private void QueueEventHandlersLocked(string name, JsonElement data, EventMeta meta, int share)
    {
        foreach (Action<JsonElement, EventMeta> handler in _eventHandlers.GetValueOrDefault(name, []))
        {
            Client.Callbacks.Enqueue(() => handler(data, meta), share);
        }

        foreach (Action<string, JsonElement, EventMeta> handler in _anyHandlers)
        {
            Client.Callbacks.Enqueue(() => handler(name, data, meta), share);
        }
    }

    /// <summary>Returns the error a command's reply stands for, or null when it succeeded. Some errors also mean the room is gone.</summary>
    private Exception? InterpretLocked(ReplyEnvelope reply)
    {
        if (reply.Status == ReplyStatus.Error)
        {
            if (reply.Code is Wire.RoomNotFound or Wire.StaleRoom)
            {
                CloseLocked(RoomClosedReason.Lost, null, notify: true);
            }
            else if (reply.Code == Wire.NotMember)
            {
                CloseLocked(RoomClosedReason.Removed, null, notify: true);
            }
        }

        return GrainWireClient.ToException(reply);
    }

    private void EnsureOpenLocked()
    {
        if (_closedReason is { } reason)
        {
            throw new RoomClosedException(reason);
        }

        if (!Client.IsConnectedLocked)
        {
            throw new NotConnectedException();
        }
    }
}
