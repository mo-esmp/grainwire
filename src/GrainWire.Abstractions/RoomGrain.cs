using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Serialization;
using Orleans.Storage;

namespace GrainWire;

/// <summary>
/// Base class for a room: one grain owns the state of one room and changes it one command at a time.
/// Derive from it, add <see cref="RoomTypeAttribute"/>, and write handlers marked with <see cref="OnMessageAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// Everything a handler sends (<see cref="Broadcast"/>, <see cref="SendTo"/>, <see cref="Kick"/> ...) is held back until
/// the command has committed. If the handler calls <see cref="Reject"/> or throws, the state is restored and nothing is sent.
/// </para>
/// <para>
/// How the class is put together:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Durable vs. runtime data.</b> <see cref="RoomRecord{TState}"/> (reached through <c>Record</c>) holds what survives a
/// restart when the room has storage: the app state, members and roles, deadlines and the de-duplication log. Presence,
/// attached connections, sequence numbers, timers and gateway leases live only in the activation and are rebuilt by
/// <c>ReconcileRuntime</c>.
/// </description></item>
/// <item><description>
/// <b>Operations.</b> Every entry point (a gateway call, a timer, <see cref="ExecuteAsync"/>) runs as one
/// <c>Operation</c>: <c>Begin</c> → work → <c>CommitAsync</c> → <c>End</c>. Orleans runs one turn at a time, so at most
/// one operation exists and <c>_op</c> points at it.
/// </description></item>
/// <item><description>
/// <b>Scopes.</b> App code (handlers and hooks) runs through <c>Guarded</c>, which gives it a fresh <c>Scope</c> (an outbox
/// of events, role changes, removals, deadline changes and a close flag) and a way back to the old state. The scope is
/// merged into the operation only if the code succeeds.
/// </description></item>
/// <item><description>
/// <b>Commit, then publish.</b> <c>CommitAsync</c> applies the scope to the record, saves it, and only after a
/// successful save stamps the events with sequence numbers and pushes them to gateways.
/// </description></item>
/// <item><description>
/// <b>Kept events.</b> An event sent with <c>keep: true</c> gets a history position in <c>CommitAsync</c> and is
/// added to the record's <see cref="RoomHistory"/> before the save, so it is kept exactly when its command commits.
/// A room that keeps nothing has no history: the record's field stays null and <c>_history</c> is never created.
/// </description></item>
/// <item><description>
/// <b>Incarnation and epoch.</b> The incarnation is a new id each time the room is created, so a client can tell a
/// closed-and-recreated room from the one it knew. The epoch is a new id on every activation; per-member sequence
/// numbers restart with it, so a client's position is (incarnation, epoch, seq).
/// </description></item>
/// </list>
/// </remarks>
/// <typeparam name="TState">
/// The type of the room's state. It must be a class with a parameterless constructor, and it must be serializable
/// when the room type has a storage provider.
/// </typeparam>
public abstract class RoomGrain<TState> : Grain, IRoomGrain, IInspectedRoom, ICommandRoom where TState : class, new()
{
    private const string StateName = "grainwire-room";
    private static readonly IReadOnlyDictionary<string, string> s_noClaims = new Dictionary<string, string>();

    private readonly RoomTypeInfo _info;
    private readonly RoomOptions _options;
    private readonly IRoomSerializer _serializer;
    private readonly DeepCopier _copier;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    // Exactly one of these holds the record: _storage when the room type has a storage provider, else _memory.
    private readonly IPersistentState<RoomRecord<TState>>? _storage;
    private RoomRecord<TState> _memory = new();

    // Not durable, by design: a new stream epoch and fresh presence on every activation.
    private readonly string _epoch = NewId();

    // Ranks this epoch against the room's other epochs for gateways (see DeliveryBatch.EpochOrder). It starts from the
    // clock, and is raised when a gateway reports an epoch ranked at or above it, because clocks differ between silos.
    private long _epochOrder;

    // Non-durable state of this activation. All keyed by plain strings (player id, client id, gateway id, deadline
    // name) with case-sensitive ordinal comparison.

    // Per member: presence, stream position, grace timer and attached connections.
    private readonly Dictionary<string, MemberRuntime> _runtime = new(StringComparer.Ordinal);

    // Reverse index: MQTT client id -> the player it is attached as.
    private readonly Dictionary<string, string> _connectionOwner = new(StringComparer.Ordinal);

    // Gateways that have talked to this room recently: where to deliver events and when they last checked in.
    private readonly Dictionary<string, GatewayLease> _gateways = new(StringComparer.Ordinal);

    // Connections that ended a short while ago, so that a lease renewal made before does not attach them again. Null
    // while there is none.
    private EndedConnections? _ended;

    // Armed Orleans timers for the deadlines in Record.Deadlines, and how often each one's hook has failed in a row.
    private readonly Dictionary<string, IGrainTimer> _deadlineTimers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _deadlineFailures = new(StringComparer.Ordinal);

    // Last batch number sent to each gateway (see Send).
    private readonly Dictionary<string, long> _batchNumbers = new(StringComparer.Ordinal);

    // One above the highest sequence number a member had reached when they were removed in this activation. A new
    // member's stream starts here, so a player who comes back gets a snapshot that is ahead of the position their
    // client still holds for this epoch. At or below it, a client ignores the snapshot as an old one; exactly at
    // it, a client takes the snapshot for proof that it missed nothing, and it missed everything sent while the
    // player was out.
    private long _seqFloor;

    // Keeps and reads the room's events. Created when the room first keeps or reads one, never before.
    private RoomHistoryLog? _history;

    // Seals and looks up the commands the room remembers for retries. Created when the room first needs it.
    private CommandDedupLog? _commands;

    // Whether the last failed commit put the record back as storage has it: false when it could not be read back.
    private bool _rolledBack;

    // The operation currently running, or null between operations.
    private Operation? _op;

    // The command that is running through the step around every command, from before its first step until the room
    // has waited for all of it; null otherwise, and always in a room without such a step.
    private CommandContext? _command;

    // The table of the rooms active on this silo and this activation's entry in it, and the silo's problems.
    private readonly RoomTable _table;
    private readonly RoomSummary _summary;
    private readonly RoomMetrics _metrics;
    private readonly ProblemLog _problems;

    // The silo's counters of this room type's commands, shared with its other rooms.
    private readonly CommandCounts _commandCounts;

    // When the running command began, and when the running save did, or 0 when nobody listened to its duration then.
    // Kept here and not in a local of the async methods, where it would cost every command and save its bytes. One
    // operation runs at a time, so there is never more than one of each.
    private long _commandStartedAt;
    private long _saveStartedAt;

    // How many members are online. Changed where a member's status changes, and counted again only where the
    // runtime is rebuilt anyway (ReconcileRuntime and Teardown), so that nothing walks the members for it.
    private int _online;

    /// <summary>
    /// Creates the room grain: reads the room type's <see cref="RoomOptions"/>, the serializer and the clock from the
    /// activation services, and sets up storage when the room type has a storage provider.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The class has no <see cref="RoomTypeAttribute"/>, is reentrant, or has an invalid or duplicate command handler.
    /// </exception>
    protected RoomGrain()
    {
        // Reflection data is cached per class; this also throws if the class is not a valid room grain.
        _info = RoomTypeInfo.For(GetType());

        // A parameterless constructor keeps derived rooms simple, so services come from the activation instead of
        // constructor injection. Options are named by room type, so each room type can be configured separately.
        IServiceProvider services = GrainContext.ActivationServices;
        _options = services.GetService<IOptionsMonitor<RoomOptions>>()?.Get(_info.RoomType) ?? new RoomOptions();
        _serializer = services.GetService<IRoomSerializer>() ?? new JsonRoomSerializer();
        _copier = services.GetRequiredService<DeepCopier>();
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        _epochOrder = _time.GetUtcNow().UtcTicks;
        _log = services.GetRequiredService<ILoggerFactory>().CreateLogger(GetType());

        // Not kept: asked for again at each line. Asked for here so that a silo without AddGrainWire whose app set a key
        // that is too short fails the activation, as AddGrainWire fails the host, rather than a line later.
        _ = LogIds.For(services);
        if (_options.StorageProvider is { } provider)
        {
            // Created by hand rather than with [PersistentState] because the provider name comes from options.
            _storage = services.GetRequiredService<IPersistentStateFactory>()
                .Create<RoomRecord<TState>>(GrainContext, new PersistentStateAttribute(StateName, provider));
        }

        // A silo without AddGrainWire shares one table, one set of metrics and one log of problems in the process, as
        // options and serializer fall back.
        _table = services.GetService<RoomTable>() ?? FallbackInspection.Table;
        _metrics = services.GetService<RoomMetrics>() ?? FallbackInspection.Metrics;
        _problems = services.GetService<ProblemLog>() ?? FallbackInspection.Problems;
        _commandCounts = _table.CommandsOf(_info.RoomType, _info.Handlers.Keys);

        _summary = new RoomSummary(GrainContext, _info.RoomType, stored: _storage is not null, activeSince: _time.GetUtcNow().UtcTicks);

        // Starts after stored state is loaded and before OnActivateAsync. Stops, even when the activation fails, when
        // the room has been deactivated.
        GrainContext.ObservableLifecycle.Subscribe(GetType().FullName!, GrainLifecycleStage.SetupState + 1,
            OnRoomActivating, OnRoomStopped);
    }

    // ---------------------------------------------------------------- what handlers can use

    /// <summary>
    /// The room's state. Changes made by a handler are kept only if the command commits.
    /// </summary>
    protected TState State
    {
        get => Record.State;
        set => Record.State = value;
    }

    /// <summary>
    /// The room type name given to <see cref="RoomTypeAttribute"/>.
    /// </summary>
    protected string RoomType => _info.RoomType;

    /// <summary>
    /// The id of this room (the second topic segment after <c>rooms/</c>).
    /// </summary>
    protected string RoomId => this.GetPrimaryKeyString();

    /// <summary>
    /// How log lines name rooms (<see cref="GrainWireLogOptions"/>). Asked for at each line rather than kept in a field:
    /// lines are rare, and every room in memory would pay for the field.
    /// </summary>
    private protected LogIds LogIds => LogIds.For(GrainContext.ActivationServices);

    /// <summary>This room's address, for its log lines.</summary>
    private protected RoomAddress LogAddress => new(RoomType, RoomId);

    /// <summary>
    /// The id of this creation of the room, new each time the room is created at the same address; null before the
    /// room is created (in <see cref="OnCreate"/>) and after it is closed. Server code that keeps it (for example
    /// with the game in its database) can pass it to <see cref="IRoomCommands.SendAsync"/>, so that a command, and
    /// any retry of it, never reaches a later room created at the same address.
    /// </summary>
    protected string? Incarnation => Record.Incarnation;

    /// <summary>
    /// The current UTC time from the registered <see cref="TimeProvider"/>. Use it instead of the system clock so tests can control time.
    /// </summary>
    protected DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>
    /// The members of the room with their roles and presence.
    /// </summary>
    protected IReadOnlyList<RoomMember> Members
    {
        get
        {
            List<RoomMember> list = new(Record.Members.Count);
            foreach (MemberRecord member in Record.Members.Values)
            {
                list.Add(ToRoomMember(member));
            }

            return list;
        }
    }

    /// <summary>
    /// Finds one member of the room.
    /// </summary>
    /// <param name="player">The player to look for.</param>
    /// <returns>The member, or <see langword="null"/> when the player is not a member.</returns>
    protected RoomMember? FindMember(PlayerId player) =>
        Record.Members.TryGetValue(player.Value, out MemberRecord? member) ? ToRoomMember(member) : null;

    /// <summary>
    /// Decides whether <see cref="CreateContext.Creator"/> may create this room. Default: allow.
    /// </summary>
    /// <param name="context">Who is creating the room and the settings they chose.</param>
    /// <returns>Whether the room may be created.</returns>
    protected virtual Task<CreateResult> OnCreate(CreateContext context) => Task.FromResult(CreateResult.Allow());

    /// <summary>
    /// Decides whether a new player may join, and with which role. Default: accept without a role.
    /// </summary>
    /// <param name="context">Who is joining and the join data they sent.</param>
    /// <returns>Whether the player is accepted, and with which role.</returns>
    protected virtual Task<JoinResult> OnJoin(JoinContext context) => Task.FromResult(JoinResult.Accept());

    /// <summary>
    /// Re-checks access when an existing member comes back (bans, revoked invites). The role is kept. Default: accept.
    /// </summary>
    /// <param name="context">Who is rejoining and the join data they sent.</param>
    /// <returns>Whether the member may come back.</returns>
    protected virtual Task<JoinResult> OnRejoin(JoinContext context) => Task.FromResult(JoinResult.Accept());

    /// <summary>
    /// Called when a member goes online or starts reconnecting. Other members are told automatically.
    /// </summary>
    /// <param name="player">The member whose presence changed.</param>
    /// <param name="status">The new presence.</param>
    protected virtual Task OnPresenceChanged(PlayerId player, PresenceStatus status) => Task.CompletedTask;

    /// <summary>
    /// Called when a member's grace period ran out, just before they are removed.
    /// </summary>
    /// <param name="player">The member who is leaving.</param>
    /// <param name="reason">Why the member is leaving.</param>
    protected virtual Task OnPlayerLeft(PlayerId player, LeaveReason reason) => Task.CompletedTask;

    /// <summary>
    /// Called when a deadline set with <see cref="Schedule(string, DateTimeOffset)"/> is due.
    /// </summary>
    /// <param name="name">The name the deadline was scheduled with.</param>
    protected virtual Task OnDeadline(string name) => Task.CompletedTask;

    /// <summary>
    /// Handles a command that has no <see cref="OnMessageAttribute"/> handler, for rooms whose commands are not known
    /// when the class is written (for example because the rules live elsewhere). Default: no such command.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It runs like any handler: after the room has checked that the sender is a member of this room, only once per
    /// command id, and with commit-then-publish and rollback. A declared handler always wins over it.
    /// </para>
    /// <para>
    /// Two things are up to the override. <b>Roles</b>: no <see cref="OnMessageAttribute.Roles"/> check applies, so
    /// call <see cref="Reject"/> (for example with the code <c>forbidden</c>) for senders who may not send it.
    /// <b>Unknown names</b>: any member can send any command name, so treat the name as untrusted and call
    /// <see cref="UnknownCommand"/> (or the base method) for the ones the room does not have.
    /// </para>
    /// </remarks>
    /// <param name="name">The command name the client sent.</param>
    /// <param name="player">The player who sent it.</param>
    /// <param name="data">The command payload.</param>
    /// <returns>The reply data for the sender, or <see langword="null"/> for none.</returns>
    /// <exception cref="RoomUnknownCommandException">The default: the room has no such command.</exception>
    protected virtual Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => throw new RoomUnknownCommandException(name);

    /// <summary>
    /// Runs around every command of the room: override it for what every command needs, such as a limit for each
    /// player, a check, or an entry in a log. Call <paramref name="next"/> with <paramref name="command"/> to run the
    /// handler. Default: runs the handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It runs inside the command, where the handler runs: after the room has checked the sender (membership, the
    /// handler's <see cref="OnMessageAttribute.From"/> and <see cref="OnMessageAttribute.Roles"/>, the room's
    /// incarnation) and found that the command is not a retry it has answered before, and before the room commits. So
    /// <see cref="Reject"/> here is a handler's: nothing is kept or sent. What it sends is sent only if the command
    /// commits, and what it changes in <see cref="State"/> is undone with the command. Fields of the room class are
    /// not part of the state: they are not undone, and they are lost when the room is deactivated.
    /// </para>
    /// <para>
    /// Every command that runs goes through it: a member's and one from server code (the sender is then
    /// <see cref="PlayerId.Server"/>), with a declared handler or through <see cref="OnCommand"/>. Joins, the other
    /// hooks, deadlines and <see cref="ExecuteAsync"/> do not. The command filters added with
    /// <see cref="GrainWireSiloBuilder.AddCommandFilter{TFilter}()"/> run before it, around it. A room that does
    /// not override it, of a type with no filter, runs its handlers as if there were no such step.
    /// </para>
    /// <para>
    /// A step that does not call <paramref name="next"/> ends the command without its handler: the command succeeds
    /// with what the step returned. Reject before calling <paramref name="next"/> where you can: a room with
    /// <see cref="RollbackMode.None"/> trusts a rejection to have changed nothing, and does not trust one made after
    /// the handler ran.
    /// </para>
    /// <para>
    /// Await what <paramref name="next"/> returns: the command is not over while the handler runs. When the step
    /// returns or throws before that, the room still waits for the handler before it commits or undoes anything.
    /// </para>
    /// </remarks>
    /// <param name="command">The command: its name, sender and data.</param>
    /// <param name="next">
    /// Runs the handler and returns what it returned. An exception of the handler comes out of it. Call it at most
    /// once: a second call throws <see cref="InvalidOperationException"/>.
    /// </param>
    /// <returns>The reply data for the sender, or <see langword="null"/> for none: usually what <paramref name="next"/> returned.</returns>
    protected virtual Task<object?> AroundCommand(CommandContext command, Func<CommandContext, Task<object?>> next) => next(command);

    /// <summary>
    /// What <paramref name="viewer"/> is allowed to see of the room. Default: the whole state.
    /// </summary>
    /// <param name="viewer">The player the snapshot is built for.</param>
    /// <returns>The object sent to the viewer as the room view, or <see langword="null"/> for none.</returns>
    protected virtual object? GetSnapshot(PlayerId viewer) => State;

    /// <summary>
    /// What an operator who looks into the room in the live room view sees as its state. Default: the whole state, private
    /// content included, such as hidden cards or the private messages of a chat room. Return a copy without what the
    /// operator must not see, or <see langword="null"/> to show none.
    /// </summary>
    /// <remarks>
    /// It runs in the room's own turn, between its operations, and is serialized with the room's
    /// <see cref="IRoomSerializer"/>. It must not change the state, and it cannot send anything. An exception it throws is
    /// shown to the operator in place of the state; it does not affect the room and is not counted as a problem. A state
    /// whose serialized form is over 256 KB is not shown, only its size, and is not serialized for a look again for a
    /// minute.
    /// </remarks>
    /// <returns>The object shown as the room's state, or <see langword="null"/> for none.</returns>
    protected virtual object? GetInspectedState() => State;

    RoomDetails? IInspectedRoom.Inspect()
    {
        // Starts no operation and changes no activity: it reads, between the room's operations. A room that has closed is
        // not active, as if it had not been there. One that is stopping never gets here: Orleans runs no tick once it has
        // begun to stop the activation (RoomLook).
        RoomRecord<TState> record = Record;
        if (!record.Exists)
        {
            return null;
        }

        // The row first, as the room was before the look. Then the look has the turn: GetInspectedState and the
        // serializer run in it, commands wait behind them, and one that hangs shows as a stuck room.
        RoomRow row = RoomOrder.Row(_summary, GrainContext.Address.SiloAddress ?? SiloAddress.Zero, Environment.TickCount64);

        // Those the record holds, past their age or not: telling them apart would take the sealed blocks from storage.
        long keptEvents = record.History is { } history ? Math.Max(0, history.Head - history.First + 1) : 0;
        _summary.EnterTurn(TurnKind.Inspect, null);
        try
        {
            return RoomLook.Read(row, _summary, GetInspectedState, _serializer, _time, record.Deadlines, record.Members.Values,
                player => _runtime.TryGetValue(player, out MemberRuntime? runtime)
                    ? (runtime.Status, runtime.Connections.Count)
                    : (PresenceStatus.Reconnecting, 0),
                keptEvents);
        }
        finally
        {
            _summary.LeaveTurn();
        }
    }

    /// <summary>
    /// Sends an event to every member (optionally all but one) once the current command has committed.
    /// </summary>
    /// <param name="name">The event name. It must be a valid segment and may not start with a dollar sign.</param>
    /// <param name="data">The event payload, or <see langword="null"/> for none.</param>
    /// <param name="except">A member who does not get the event, for example the sender.</param>
    /// <param name="keep">
    /// True to keep the event in the room's history: a member who was away gets it when they come back, and members
    /// can page back to it, for as long as <see cref="RoomOptions.History"/> keeps it. A member can read every kept
    /// broadcast that did not except them, also one from before they joined.
    /// </param>
    /// <exception cref="InvalidOperationException">Called outside a command, hook or <see cref="ExecuteAsync"/>.</exception>
    protected void Broadcast(string name, object? data = null, PlayerId? except = null, bool keep = false)
    {
        CurrentScope().Events.Add(new OutEvent
        {
            Type = EventName(name), Data = _serializer.Serialize(data), Except = except?.Value, Keep = keep
        });
    }

    /// <summary>
    /// Sends an event to one member once the current command has committed.
    /// </summary>
    /// <param name="player">The member who gets the event.</param>
    /// <param name="name">The event name. It must be a valid segment and may not start with a dollar sign.</param>
    /// <param name="data">The event payload, or <see langword="null"/> for none.</param>
    /// <param name="keep">
    /// True to keep the event in the room's history, where only <paramref name="player"/> can read it. See
    /// <see cref="Broadcast"/>. It is kept for the player also when they are not a member at the moment, which
    /// sends nothing now: they read it when they join, as a member who was away reads what was kept meanwhile.
    /// </param>
    /// <exception cref="InvalidOperationException">Called outside a command, hook or <see cref="ExecuteAsync"/>.</exception>
    protected void SendTo(PlayerId player, string name, object? data = null, bool keep = false)
    {
        CurrentScope().Events.Add(new OutEvent
        {
            Type = EventName(name), Data = _serializer.Serialize(data), Only = player.Value, Keep = keep
        });
    }

    /// <summary>
    /// Ends the current command with a rejection. Nothing the handler did is kept or sent.
    /// </summary>
    /// <param name="reason">A message for the sender.</param>
    /// <param name="code">An optional machine-readable code the client can act on.</param>
    /// <exception cref="RoomRejectedException">Always thrown.</exception>
    [DoesNotReturn]
    protected void Reject(string reason, string? code = null) => throw new RoomRejectedException(reason, code);

    /// <summary>
    /// Ends the current command as one the room does not have. The sender gets the same <c>unknown-command</c> error as
    /// for a command with no handler, and nothing the handler did is kept or sent. For use in <see cref="OnCommand"/>.
    /// </summary>
    /// <param name="name">The command name.</param>
    /// <exception cref="RoomUnknownCommandException">Always thrown.</exception>
    [DoesNotReturn]
    protected void UnknownCommand(string name) => throw new RoomUnknownCommandException(name);

    /// <summary>
    /// Changes a member's role when the current command commits.
    /// </summary>
    /// <param name="player">The member whose role changes.</param>
    /// <param name="role">The new role, or <see langword="null"/> for none.</param>
    protected void SetRole(PlayerId player, string? role) => CurrentScope().RoleChanges.Add((player.Value, role));

    /// <summary>
    /// Removes a member when the current command commits and tells their connections why.
    /// </summary>
    /// <param name="player">The member to remove.</param>
    /// <param name="reason">A message shown to the removed member.</param>
    protected void Kick(PlayerId player, string? reason = null) =>
        CurrentScope().Removals.Add(new Removal(player.Value, Wire.ClosedReasons.Kicked, reason));

    /// <summary>
    /// Removes a member when the current command commits (for example because they resigned their seat).
    /// </summary>
    /// <param name="player">The member to remove.</param>
    protected void RemoveMember(PlayerId player) =>
        CurrentScope().Removals.Add(new Removal(player.Value, Wire.ClosedReasons.Removed, null));

    /// <summary>
    /// Closes the room for everyone and deletes it when the current command commits.
    /// </summary>
    /// <param name="reason">A message shown to every member.</param>
    protected void CloseRoom(string? reason = null)
    {
        Scope scope = CurrentScope();
        scope.Close = true;
        scope.CloseMessage = reason;
    }

    /// <summary>
    /// Sets (or moves) a named deadline. It survives restarts when the room is persistent. <see cref="OnDeadline"/> runs when it is due.
    /// </summary>
    /// <param name="name">The deadline's name. Scheduling the same name again moves it.</param>
    /// <param name="dueAt">When the deadline is due.</param>
    protected void Schedule(string name, DateTimeOffset dueAt) => CurrentScope().DeadlineChanges.Add((name, dueAt));

    /// <summary>
    /// Sets (or moves) a named deadline that falls due after a delay from <see cref="Now"/>.
    /// </summary>
    /// <param name="name">The deadline's name. Scheduling the same name again moves it.</param>
    /// <param name="delay">How long from now the deadline is due.</param>
    protected void Schedule(string name, TimeSpan delay) => Schedule(name, Now + delay);

    /// <summary>
    /// Cancels a named deadline when the current command commits. Does nothing if there is no such deadline.
    /// </summary>
    /// <param name="name">The name the deadline was scheduled with.</param>
    protected void CancelSchedule(string name) => CurrentScope().DeadlineChanges.Add((name, null));

    /// <summary>
    /// Runs <paramref name="action"/> as one committed room operation. Use it from your own grain methods or timers so that
    /// state changes and events get the same commit-then-publish treatment as command handlers.
    /// </summary>
    /// <param name="action">The work to run. It may change <see cref="State"/> and send events.</param>
    /// <returns>A task that completes once the operation has committed.</returns>
    /// <exception cref="RoomNotCommittedException">The change could not be saved and was rolled back.</exception>
    protected async Task ExecuteAsync(Func<Task> action)
    {
        // Already inside an operation (called from a handler or hook): the action simply becomes part of it and is
        // committed or rolled back together with the code that called it.
        if (_op is not null)
        {
            await action();
            return;
        }

        // Otherwise (a custom grain method or timer) it gets its own operation, and failures surface to the caller.
        Operation op = Begin(TurnKind.Execute);
        try
        {
            Exception? failure = await Guarded(action);
            if (failure is not null)
            {
                RecordProblem(ProblemKind.Execute, nameof(ExecuteAsync), failure);
                throw failure;
            }

            op.NeedsSave = true;
            if (!await CommitAsync(op))
            {
                throw new RoomNotCommittedException();
            }
        }
        finally
        {
            End();
        }
    }

    // ---------------------------------------------------------------- gateway-facing operations

    /// <inheritdoc />
    async Task<RoomReply> IRoomGrain.Join(JoinRequest request)
    {
        // Every gateway call renews that gateway's lease and refreshes its observer reference.
        TouchGateway(request.Gateway, request.Known);
        if (request.Player.IsServer)
        {
            // Reserved for commands from server code. The gateway refuses a connection that carries it; the room
            // checks again, as it does everything a gateway sends.
            if (!Record.Exists)
            {
                DeactivateOnIdle();
            }

            return RoomReply.Rejected(Wire.Codes.JoinRejected, "This player id is reserved.");
        }

        string player = request.Player.Value;
        IReadOnlyDictionary<string, string> claims = (IReadOnlyDictionary<string, string>?)request.Claims ?? s_noClaims;
        Operation op = Begin(Record.Exists ? TurnKind.Join : TurnKind.Create);
        try
        {
            bool created = false;
            bool joined = false;
            if (!Record.Exists)
            {
                // Calling a grain always activates it, so a missing room shows up as an empty record. Deactivate
                // rather than keep an empty activation around.
                if (!request.Create)
                {
                    DeactivateOnIdle();
                    return RoomReply.Error(Wire.Codes.RoomNotFound);
                }

                // Listed from here: OnCreate and the creator's OnJoin can hang, and the room is then worth a look.
                _summary.Creating = true;
                _table.Add(_summary);
                CreateResult? creation = null;
                Exception? createFailure = await Guarded(async () =>
                    creation = await OnCreate(new CreateContext(request.Player, claims, Payload(request.Options))));
                if (createFailure is not null || creation is not { Allowed: true })
                {
                    DeactivateOnIdle();
                    return createFailure is not null
                        ? FailureReply(createFailure, Wire.Codes.CreateDenied, nameof(OnCreate), ProblemKind.Hook, player)
                        : RoomReply.Rejected(Wire.Codes.CreateDenied, creation?.Reason);
                }

                // The room exists in memory from here on, but is only saved together with the creator's join below.
                // A new incarnation id tells clients this is not an earlier room that had the same id.
                Record.Exists = true;
                Record.Incarnation = NewId();
                Record.CreatedAt = Now;
                created = true;
                op.NeedsSave = true;
            }

            JoinContext context = new(request.Player, claims, Payload(request.Data), created);
            if (Record.Members.ContainsKey(player))
            {
                // Already a member (a reconnect, another tab, or a join after a restart). The role is kept; the room
                // is only asked again if it overrides OnRejoin, otherwise the member is simply let back in.
                if (_info.OverridesOnRejoin)
                {
                    JoinResult? rejoin = null;
                    Exception? failure = await Guarded(async () => rejoin = await OnRejoin(context));
                    if (failure is not null)
                    {
                        return FailureReply(failure, Wire.Codes.JoinRejected, nameof(OnRejoin), ProblemKind.Hook, player);
                    }

                    if (rejoin is not { Accepted: true })
                    {
                        return RoomReply.Rejected(Wire.Codes.JoinRejected, rejoin?.Reason);
                    }

                    op.NeedsSave = true;
                }
            }
            else
            {
                // A new member: the capacity check comes first so OnJoin never sees a join that could not succeed.
                RoomReply? refusal = null;
                JoinResult? join = null;
                if (Record.Members.Count >= _options.MaxMembers)
                {
                    refusal = RoomReply.Rejected(Wire.Codes.RoomFull, "The room is full.");
                }
                else
                {
                    Exception? failure = await Guarded(async () => join = await OnJoin(context));
                    if (failure is not null)
                    {
                        refusal = FailureReply(failure, Wire.Codes.JoinRejected, nameof(OnJoin), ProblemKind.Hook, player);
                    }
                    else if (join is not { Accepted: true })
                    {
                        refusal = RoomReply.Rejected(Wire.Codes.JoinRejected, join?.Reason);
                    }
                }

                if (refusal is not null)
                {
                    // A room whose creator may not join is never created: nothing was saved, so just forget it.
                    if (created)
                    {
                        UndoCreate();
                    }

                    return refusal;
                }

                Record.Members[player] = new MemberRecord { Player = player, Role = join!.Role, JoinedAt = Now };
                _runtime[player] = new MemberRuntime { Status = PresenceStatus.Online, Seq = _seqFloor };
                _online++;
                joined = true;

                // Tells the other members (not the joiner) that someone arrived.
                op.Current.Events.Add(PresenceEvent(player, PresenceStatus.Online, join.Role));
                op.NeedsSave = true;
            }

            // Bind this connection to the member so it receives the room's events from now on.
            Attach(request.Connection, player, request.Gateway.Id.Value);
            if (!await CommitAsync(op))
            {
                return RoomReply.Error(Wire.Codes.NotCommitted);
            }

            if (created)
            {
                _summary.Creating = false;
                _metrics.Created(RoomType);
            }

            if (joined)
            {
                _metrics.Joined(RoomType);
            }

            // The summary shows the committed room now, not at the end of the turn: GetSnapshot and the serializer below
            // can hang, and the room is then worth a look as what it is.
            UpdateTable();

            // The joiner gets a full snapshot; its stream position (At) is where the events it receives next continue.
            // A client that followed this incarnation before says how far it got in the room's history, and the
            // snapshot then carries what it missed.
            RoomReply reply = RoomReply.Ok(created ? Wire.Codes.Created : Wire.Codes.Joined);
            reply.Incarnation = Record.Incarnation;
            reply.Snapshot = await BuildSnapshotAsync(player,
                CatchUpPlace(request.Incarnation, request.History));

            // A close notice from before this join, a kick for example, can still be on its way to the gateway and
            // reach it after this reply. Its batch is at or below this mark, and the gateway does not deliver it.
            reply.BatchEpoch = new KnownEpoch(_epoch, _epochOrder);
            reply.BatchNumber = _batchNumbers.GetValueOrDefault(request.Gateway.Id.Value);
            return reply;
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc />
    Task<RoomReply> IRoomGrain.Command(CommandRequest request)
    {
        TouchGateway(request.Gateway);
        return RunCommandAsync(request, CommandOrigin.Member);
    }

    /// <inheritdoc />
    Task<RoomReply> IRoomGrain.ServerCommand(ServerCommandRequest request) =>
        RunCommandAsync(ToCommand(request, request.CommandId, request.Incarnation), CommandOrigin.Server);

    /// <inheritdoc />
    Task IRoomGrain.PostServerCommand(ServerCommandRequest request)
    {
        // The usual answer for a notice to a room nobody has open (an inbox of a user who is away): nothing to wrap,
        // run or answer, and Orleans would discard the reply anyway.
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        // Nobody waits for the reply, so nobody can retry with a command id: none is remembered. An incarnation is
        // still honored, so that a delayed notice never changes a later room at the same address.
        return RunCommandAsync(ToCommand(request, commandId: null, request.Incarnation), CommandOrigin.ServerPost);
    }

    /// <summary>
    /// Sends a member a notice from server code, as one operation: the user channel's way to reach its owner. The
    /// payload is sent as the caller wrote it; no handler runs and the state is not copied. A notice nobody would get,
    /// and that is not to be kept or has nowhere to be kept, changes nothing.
    /// </summary>
    /// <remarks>
    /// A notice for a player who is online goes to their connections (and into the history too when it is kept). One
    /// for a member in the grace period is kept or dropped. One for a player who is not a member is kept only when the
    /// room has storage, which creates the room when it does not exist: an in-memory room with no member ends at once.
    /// A room left with no member deactivates when the operation is over, so that notices to players who are away
    /// leave no activation behind.
    /// </remarks>
    /// <param name="player">Who gets the notice.</param>
    /// <param name="request">The notice.</param>
    /// <returns>
    /// What became of it. A kept notice whose save failed is <see cref="UserNoticeResult.NotCommitted"/> when storage was
    /// read back without it, and <see cref="UserNoticeResult.Unknown"/> when storage may hold it: a provider can write
    /// and then fail, and a room that cannot read its state back cannot tell.
    /// </returns>
    private protected async Task<UserNoticeResult> NotifyAsync(string player, UserNoticeRequest request)
    {
        RoomRecord<TState> record = Record;
        bool member = record.Exists && record.Members.ContainsKey(player);
        bool online = member && _runtime.TryGetValue(player, out MemberRuntime? runtime) && runtime.Status == PresenceStatus.Online;
        if (!online && (!request.Keep || (!member && _storage is null)))
        {
            if (record.Members.Count == 0)
            {
                DeactivateOnIdle();
            }

            return UserNoticeResult.Dropped;
        }

        long headBefore = record.History?.Head ?? 0;
        Operation op = Begin(record.Exists ? TurnKind.Command : TurnKind.Create, request.Name);
        try
        {
            bool created = false;
            if (!record.Exists)
            {
                // Only a notice to keep gets here for a room that does not exist, and only with storage: the room is
                // created to keep it, with a new incarnation, and is saved with it.
                record.Exists = true;
                record.Incarnation = NewId();
                record.CreatedAt = Now;
                created = true;
            }

            // Not through Broadcast or SendTo: the name was checked by the caller, and the payload is already bytes.
            string? incarnation = record.Incarnation;
            op.Current.Events.Add(new OutEvent { Type = request.Name, Data = request.Data, Only = player, Keep = request.Keep });
            op.NeedsSave = request.Keep;
            bool committed = await CommitAsync(op);

            // A failed save has reloaded the record, which no longer exists if this notice created it.
            if (Record.Members.Count == 0)
            {
                DeactivateOnIdle();
            }

            if (!committed)
            {
                // The record read back says whether storage has the notice: its position is the one after the head
                // the room had. A room that could not read it back cannot tell.
                bool saved = Record is { Exists: true } reloaded && reloaded.Incarnation == incarnation
                    && (reloaded.History?.Head ?? 0) > headBefore;
                return _rolledBack && !saved ? UserNoticeResult.NotCommitted : UserNoticeResult.Unknown;
            }

            if (created)
            {
                _metrics.Created(RoomType);
            }

            return online ? UserNoticeResult.Sent : UserNoticeResult.Kept;
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// A command from server code, in the form the pipeline takes. It names no gateway and no connection: the server
    /// is never attached, and the pipeline reads neither for a command that is not a member's. An incarnation, when
    /// the caller gave one, binds the command (and its retries) to that creation of the room: the room answers
    /// <c>stale-room</c> once it was closed and created again.
    /// </summary>
    private static CommandRequest ToCommand(ServerCommandRequest request, string? commandId, string? incarnation) => new()
    {
        Player = PlayerId.Server, Name = request.Name, CommandId = commandId, Incarnation = incarnation, Data = request.Data
    };

    /// <summary>Who sent a command into <see cref="RunCommandAsync"/>, and whether anybody reads its outcome.</summary>
    private enum CommandOrigin : byte
    {
        /// <summary>A member, through a gateway.</summary>
        Member,

        /// <summary>Server code that waits for the outcome (<see cref="IRoomCommands.SendAsync"/>).</summary>
        Server,

        /// <summary>
        /// Server code that sent it one way (<see cref="IRoomCommands.Post"/>): the handler's return value is not
        /// serialized and no reply is built, since nobody receives one.
        /// </summary>
        ServerPost,
    }

    // The reply of a posted command that succeeded. Orleans sends no response to a one-way call, so it never leaves
    // the room; it is never changed.
    private static readonly RoomReply s_posted = RoomReply.Ok();

    /// <summary>
    /// The command pipeline, for a member's command and for one from server code: validate, de-duplicate, protect the
    /// state, run the handler, commit, then publish.
    /// </summary>
    /// <remarks>
    /// It takes the request itself, so that a member's command costs no more than it did before server code could
    /// send one: the state machine and the handler's closure hold the one reference.
    /// </remarks>
    /// <param name="request">The command. For one from server code, its player is <see cref="PlayerId.Server"/> and it has no gateway.</param>
    /// <param name="origin">
    /// Who sent the command. From server code, the sender is no member, is not attached, has no role, and reaches
    /// only declared handlers that allow <see cref="CommandSenders.Server"/>.
    /// </param>
    /// <returns>The outcome, with the handler's return value as data; for a posted command, nothing anybody reads.</returns>
    private async Task<RoomReply> RunCommandAsync(CommandRequest request, CommandOrigin origin)
    {
        string player = request.Player.Value;
        if (!Record.Exists)
        {
            // Calling a grain activates it; a command, from a member or from the server, never creates the room.
            DeactivateOnIdle();
            return RoomReply.Error(Wire.Codes.RoomNotFound);
        }

        // 1. Validate. The grain is the authority; the gateway's own checks can be stale. A command refused here has
        //    reached the room all the same, and is counted.
        if (request.Incarnation is { } incarnation && incarnation != Record.Incarnation)
        {
            return Counted(RoomReply.Error(Wire.Codes.StaleRoom));
        }

        MemberRecord? member = null;
        if (origin == CommandOrigin.Member && !Record.Members.TryGetValue(player, out member))
        {
            return Counted(RoomReply.Error(Wire.Codes.NotMember));
        }

        // A declared handler wins. Without one, a room that overrides OnCommand gets a member's command; any other
        // room, and any command from server code, is refused here, before anything runs. Server code reaches only
        // handlers that said it may.
        if (!_info.Handlers.TryGetValue(request.Name, out CommandHandler? handler) && (origin != CommandOrigin.Member || !_info.OverridesOnCommand))
        {
            return Counted(UnknownCommandReply(request.Name));
        }

        if (handler is not null && (handler.Senders & (origin == CommandOrigin.Member ? CommandSenders.Members : CommandSenders.Server)) == 0)
        {
            return Counted(RoomReply.Rejected(Wire.Codes.Forbidden, origin != CommandOrigin.Member
                ? "This command does not accept commands from the server."
                : "Only the server may send this command."));
        }

        // Roles are the members': the server has none, and reaches the handler because From allows it.
        if (origin == CommandOrigin.Member && handler?.Roles is not null && (member?.Role is not { } role || !handler.Roles.Contains(role)))
        {
            return Counted(RoomReply.Rejected(Wire.Codes.Forbidden, "Your role may not send this command."));
        }

        // The command has the room's turn from here, one turn from the lookup below to its end: the lookup can wait for
        // storage while the room handles nothing else. Every way out below leaves it.
        _summary.EnterTurn(TurnKind.Command, request.Name);

        // 2. De-duplicate: a retried command returns its recorded outcome and does nothing else. The server's ids are
        // remembered under its own player id, so they never meet a member's.
        if (request.CommandId is { } commandId)
        {
            RoomReply? recorded;
            try
            {
                recorded = await FindRecordedAsync(player, commandId);
            }
            catch
            {
                _summary.LeaveTurn();
                throw;
            }

            if (recorded is not null)
            {
                _summary.LeaveTurn();

                // A command answered from the record is not counted again; one the room cannot answer now has reached
                // it all the same.
                return recorded.Status == ReplyStatus.Ok ? recorded : Counted(recorded);
            }
        }

        Operation op = Begin(TurnKind.Command, request.Name, turnNoted: true);
        op.DiscardsResult = origin == CommandOrigin.ServerPost;
        _commandStartedAt = Stopwatch.GetTimestamp();
        try
        {
            // A command can be the first thing the room hears from a connection (for example after the room was
            // reactivated), so attach it here too. Attaching happens outside the handler's scope: a rejected
            // command does not undo it. The server has no connection to attach.
            bool attached = origin == CommandOrigin.Member && Attach(request.Connection, player, request.Gateway.Id.Value);

            // 3 + 4. Protect state, run the handler with its outbox. Turning the result into bytes is part of this
            // step: if that fails, the handler's changes are undone like for any other failure.
            byte[]? data = null;
            Exception? failure = await Guarded(async () =>
            {
                object? result = await InvokeCommandAsync(request, handler);

                // Read through the operation rather than captured, so that the closure every member's command
                // allocates is no larger for it.
                if (_op is not { DiscardsResult: true })
                {
                    data = _serializer.Serialize(result);
                }
            });

            // 5 + 6. Outcome, commit, then release.
            RoomReply reply;
            if (failure is not null)
            {
                // The handler's scope is already dropped, but the operation still commits: the attach above may have
                // changed presence, and those events must still go out. A failure is not recorded for de-duplication,
                // so a retry runs the handler again.
                reply = FailureReply(failure, Wire.Codes.Rejected, request.Name, ProblemKind.Command, player);

                // A commit that fails is an error, unless the handler's own failure is what made it fail: an
                // unreadable payload that the room could not undo is still the client's rejection.
                // Read before the commit, which can poison the operation itself.
                bool handlerPoisoned = op.Poisoned;
                bool committed = await CommitAsync(op);
                ReportCommand(request.Name, committed || handlerPoisoned ? Outcomes.Of(reply) : Outcomes.Error);
            }
            else
            {
                if (op.DiscardsResult)
                {
                    reply = s_posted;
                }
                else
                {
                    reply = RoomReply.Ok(data: data);
                    reply.Incarnation = Record.Incarnation;
                }

                op.NeedsSave = true;

                // Remembered by the commit, so the de-duplication entry is saved in the same write as the change.
                if (request.CommandId is not null)
                {
                    op.Remembered = new DedupEntry(player, request.CommandId, data);
                }

                if (!await CommitAsync(op))
                {
                    reply = RoomReply.Error(Wire.Codes.NotCommitted);
                }

                ReportCommand(request.Name, Outcomes.Of(reply));
            }

            // A connection attached just now has no starting point for the event stream, so the reply carries a
            // snapshot. Skipped if the command removed the sender or closed the room.
            if (attached && Record.Exists && Record.Members.ContainsKey(player))
            {
                reply = reply.WithoutSnapshot();
                reply.Snapshot = await BuildSnapshotAsync(player, after: null);
            }

            return reply;
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Runs a command's handler (or <see cref="OnCommand"/>), through the step around every command when the room
    /// has one. Not an async method, and no part of the caller's lambda: a room without such a step pays two reads
    /// for it, and its lambda and state machine hold what they held before.
    /// </summary>
    /// <param name="request">The command.</param>
    /// <param name="handler">The declared handler, or null for a command that goes to <see cref="OnCommand"/>.</param>
    /// <returns>The reply data.</returns>
    private Task<object?> InvokeCommandAsync(CommandRequest request, CommandHandler? handler)
    {
        Func<CommandContext, Task<object?>>? chain = _options.CommandChain;
        if (chain is null && _info.OverridesAroundCommand)
        {
            chain = CommandFilterChain.Empty;
        }

        if (chain is null)
        {
            return handler is not null
                ? handler.Invoke(this, request.Player, request.Data, _serializer)
                : OnCommand(request.Name, request.Player, new RoomPayload(request.Data, _serializer));
        }

        // The context belongs to the scope the handler alone would run in. Guarded, which made that scope, ends the
        // command when the chain has returned (LeaveCommandAsync): nothing here awaits the chain, so a command pays
        // for the context and for no further await.
        CommandContext command = new(this, request, handler, CurrentScope());
        _command = command;
        return chain(command);
    }

    /// <summary>
    /// Ends the command that ran through the step around every command, once its chain has returned or thrown in
    /// <paramref name="scope"/>. A step can return while a <c>next</c> it called still runs (it did not await it, or
    /// gave up waiting): the room then waits here, inside the command, for everything the command started, so that
    /// none of it runs on into the next operation. Not an async method: a command that left nothing running, which is
    /// every command of a well-behaved step, pays a few reads.
    /// </summary>
    /// <param name="scope">The scope of the guarded call that is ending.</param>
    /// <param name="failed">Whether the guarded call failed.</param>
    private Task LeaveCommandAsync(Scope scope, bool failed)
    {
        // Checked by the caller. A guarded call inside the command (ExecuteAsync in its handler) ends in a scope of
        // its own: the command goes on.
        CommandContext command = _command!;
        if (!command.RunsIn(scope))
        {
            return Task.CompletedTask;
        }

        if (command.Unfinished() is not null)
        {
            return DrainCommandAsync(command, scope, failed);
        }

        EndCommand(command, scope, failed);
        return Task.CompletedTask;
    }

    private async Task DrainCommandAsync(CommandContext command, Scope scope, bool failed)
    {
        _log.LogWarning(
            "Room {RoomType}/{Room}: a step around a command returned while the 'next' it called was still running. The room waits for it before it ends the command: await 'next' in the step.",
            RoomType, LogIds.Room(LogAddress));

        // What is left running can start more (a filter that calls its own next only now), so look again each time.
        while (command.Unfinished() is { } task)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
                // The step that left it running has decided how the command ends. How this ended still counts for
                // whether the state can be trusted (EndCommand).
            }
        }

        EndCommand(command, scope, failed);
    }

    private void EndCommand(CommandContext command, Scope scope, bool failed)
    {
        _command = null;
        command.End();

        // RollbackMode.None trusts a rejection to have changed nothing. That holds for one the room's own code made,
        // not for one a step made after that code ran, or made of another failure of it.
        if (failed && _options.Rollback == RollbackMode.None && command.MayHaveChangedState)
        {
            scope.RoomCodeRan = true;
        }
    }

    /// <inheritdoc />
    IRoomSerializer ICommandRoom.Serializer => _serializer;

    /// <inheritdoc />
    string ICommandRoom.RoomType => RoomType;

    /// <inheritdoc />
    string ICommandRoom.RoomId => RoomId;

    /// <inheritdoc />
    RoomMember? ICommandRoom.FindMember(PlayerId player) => FindMember(player);

    /// <inheritdoc />
    void ICommandRoom.Broadcast(string name, object? data, PlayerId? except, bool keep) => Broadcast(name, data, except, keep);

    /// <inheritdoc />
    void ICommandRoom.SendTo(PlayerId player, string name, object? data, bool keep) => SendTo(player, name, data, keep);

    /// <inheritdoc />
    Task<object?> ICommandRoom.RunInnermostAsync(CommandContext command, Func<CommandContext, Task<object?>> handlerStep) =>
        _info.OverridesAroundCommand ? AroundCommand(command, handlerStep) : handlerStep(command);

    /// <inheritdoc />
    Task<object?> ICommandRoom.RunHandlerAsync(CommandContext command)
    {
        CommandRequest request = command.Request;
        return command.Handler is { } handler
            ? handler.Invoke(this, request.Player, request.Data, _serializer)
            : OnCommand(request.Name, request.Player, new RoomPayload(request.Data, _serializer));
    }

    /// <inheritdoc />
    object? ICommandRoom.ActiveScope => _op?.Current;

    /// <summary>Counts a command that was refused before it ran.</summary>
    /// <param name="reply">The refusal.</param>
    /// <returns><paramref name="reply"/>.</returns>
    private RoomReply Counted(RoomReply reply)
    {
        _table.CountCommand(_summary, Outcomes.Of(reply) == Outcomes.Rejected, Now.UtcTicks);
        return reply;
    }

    /// <summary>Counts the running command and its time, and reports the time to the metrics.</summary>
    /// <param name="name">The name the client sent. It is counted and reported as itself only when the room declares a handler for it: the client chooses every other name.</param>
    /// <param name="outcome">One of the <see cref="Outcomes"/>.</param>
    private void ReportCommand(string name, string outcome)
    {
        _table.CountCommand(_summary, outcome == Outcomes.Rejected, Now.UtcTicks);
        CommandCounter counter = _commandCounts.Of(name);
        long elapsed = Stopwatch.GetTimestamp() - _commandStartedAt;
        counter.Add(outcome, elapsed);
        _metrics.Command(RoomType, counter.Name, outcome, elapsed);
    }

    /// <inheritdoc />
    async Task<RoomReply> IRoomGrain.Sync(SyncRequest request)
    {
        TouchGateway(request.Gateway, request.Known);
        string player = request.Player.Value;
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return RoomReply.Error(Wire.Codes.RoomNotFound);
        }

        if (!Record.Members.ContainsKey(player))
        {
            return RoomReply.Error(Wire.Codes.NotMember);
        }

        Operation op = Begin(TurnKind.Sync);
        try
        {
            // Commit only publishes the presence change, if attaching caused one; there is nothing to save.
            bool attached = Attach(request.Connection, player, request.Gateway.Id.Value);
            await CommitAsync(op);

            // The client is in sync only if it was already attached and its position (incarnation, epoch, seq)
            // is exactly the member's current one. Anything else (a gap, a new epoch after a restart, a recreated
            // room) gets a fresh snapshot.
            long position = _runtime[player].Seq;
            if (!attached && request.Incarnation == Record.Incarnation && request.Epoch == _epoch &&
                request.Seq == position)
            {
                return RoomReply.Ok(Wire.Codes.InSync);
            }

            RoomReply reply = RoomReply.Ok(Wire.Codes.Resynced);
            reply.Incarnation = Record.Incarnation;
            reply.Snapshot = await BuildSnapshotAsync(player,
                CatchUpPlace(request.Incarnation, request.History));
            return reply;
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc />
    async Task<RoomReply> IRoomGrain.Leave(LeaveRequest request)
    {
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return RoomReply.Error(Wire.Codes.RoomNotFound);
        }

        Operation op = Begin(TurnKind.Leave);
        try
        {
            // Only this connection is detached; membership is not removed here. If it was the member's last
            // connection, they turn "reconnecting" and are removed when the grace period runs out.
            if (DetachConnection(request.Connection))
            {
                NoteDeparture();
            }

            RememberEnded(request.Connection);
            await CommitAsync(op);
            return RoomReply.Ok(Wire.Codes.Left);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc />
    async Task IRoomGrain.Detach(DetachRequest request)
    {
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return;
        }

        Operation op = Begin(TurnKind.Detach);
        try
        {
            foreach (ConnectionId connection in request.Connections)
            {
                if (DetachConnection(connection))
                {
                    NoteDeparture();
                }

                RememberEnded(connection);
            }

            await CommitAsync(op);
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc />
    async Task<RenewReply> IRoomGrain.Renew(RenewRequest request)
    {
        RenewReply reply = new() { RoomExists = Record.Exists };
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return reply;
        }

        // The gateway's periodic check-in. Besides keeping its lease alive, it lists every connection it holds for
        // this room, which lets a freshly reactivated room learn who is connected without waiting for each client.
        TouchGateway(request.Gateway, request.Known);
        string gateway = request.Gateway.Id.Value;
        Operation op = Begin(TurnKind.Renew);
        try
        {
            // Connections whose player is no longer a member are reported back so the gateway can drop them;
            // connections the room did not know yet are attached and get a snapshot. One that ended while the renewal
            // was on its way is neither: the gateway has let go of it already.
            List<(ConnectionId Connection, string Player)>? newlyAttached = null;
            foreach (RenewEntry entry in request.Connections)
            {
                if (!Record.Members.ContainsKey(entry.Player.Value))
                {
                    reply.NotMembers.Add(entry.Connection);
                }
                else if (_ended?.Contains(entry.Connection, Now) != true && Attach(entry.Connection, entry.Player.Value, gateway))
                {
                    (newlyAttached ??= []).Add((entry.Connection, entry.Player.Value));
                }
            }

            await CommitAsync(op);

            if (newlyAttached is not null)
            {
                foreach ((ConnectionId connection, string? player) in newlyAttached)
                {
                    // Re-checked after the commit: a presence hook may have removed the member meanwhile.
                    if (Record.Members.ContainsKey(player))
                    {
                        // The room does not know how far these clients got in its history. A client that finds
                        // the snapshot ahead of its own place asks with a sync.
                        reply.Snapshots.Add(new ConnectionSnapshot
                        {
                            Connection = connection, Snapshot = await BuildSnapshotAsync(player, after: null)
                        });
                    }
                }
            }

            return reply;
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc />
    async Task<RoomReply> IRoomGrain.History(HistoryRequest request)
    {
        string player = request.Player.Value;
        if (!Record.Exists)
        {
            DeactivateOnIdle();
            return RoomReply.Error(Wire.Codes.RoomNotFound);
        }

        if (request.Incarnation is { } incarnation && incarnation != Record.Incarnation)
        {
            return RoomReply.Error(Wire.Codes.StaleRoom);
        }

        if (!Record.Members.ContainsKey(player))
        {
            return RoomReply.Error(Wire.Codes.NotMember);
        }

        // A read: no operation, nothing to commit, and the connection is not attached by it.
        RoomReply reply = RoomReply.Ok(Wire.Codes.History);
        reply.Incarnation = Record.Incarnation;
        reply.Page = new KeptPage();
        if (Record.History is not { } history)
        {
            return reply;
        }

        int limit = Math.Clamp(request.Limit ?? RoomHistoryLog.DefaultPageEvents, 1, RoomHistoryLog.PageEvents);

        // No operation, but the read can wait for storage while the room handles nothing else: it has the turn.
        HistoryRead read;
        _summary.EnterTurn(TurnKind.History, null);
        try
        {
            read = await HistoryLog().ReadAsync(history, Record.Incarnation ?? "", player, after: 0,
                request.Before ?? long.MaxValue, limit, Now.UtcTicks);
        }
        finally
        {
            _summary.LeaveTurn();
        }

        if (read.Failed && read.Events is null)
        {
            return RoomReply.Error(Wire.Codes.Unavailable, "The room's history could not be read.");
        }

        reply.Page = new KeptPage
        {
            Events = read.Events ?? [], Next = read.CoveredFrom > read.Floor ? read.CoveredFrom : null
        };
        return reply;
    }

    // ---------------------------------------------------------------- the pipeline

    private RoomRecord<TState> Record => _storage is not null ? _storage.State : _memory;

    /// <summary>
    /// Starts an operation, and notes in the summary that it has the room's turn. Orleans runs a non-reentrant grain
    /// one turn at a time (timer callbacks included), so a second operation can only appear if the class was made
    /// reentrant despite <see cref="RoomTypeInfo"/>'s check.
    /// </summary>
    /// <param name="kind">What the operation is. A create, a join and a member whose grace period ran out are activity as
    /// soon as they begin, so a create or a join that is then refused counts too; a command is, when it is counted; a
    /// connection that leaves or is lost is, when it was attached (<see cref="NoteDeparture"/>).</param>
    /// <param name="name">The command's or the deadline's name, or null.</param>
    /// <param name="turnNoted">
    /// Whether the call noted its turn already, before something it awaited ahead of the operation. The turn then keeps
    /// the start it has: it is one call, so the time it has had the turn includes that wait.
    /// </param>
    private Operation Begin(TurnKind kind, string? name = null, bool turnNoted = false)
    {
        if (_op is not null)
        {
            throw new InvalidOperationException(
                "A room operation is already running. Room grains must not be reentrant.");
        }

        if (kind is TurnKind.Create or TurnKind.Join or TurnKind.Grace)
        {
            _summary.LastActivity = Now.UtcTicks;
        }

        if (!turnNoted)
        {
            _summary.EnterTurn(kind, name);
        }

        return _op = new Operation();
    }

    /// <summary>
    /// Notes a connection that left the room as its activity. Only one that was attached: a late disconnect of an older
    /// connection, or a gateway gone that had none here, changes nothing and is none.
    /// </summary>
    private void NoteDeparture() => _summary.LastActivity = Now.UtcTicks;

    private void End()
    {
        _op = null;
        _summary.LeaveTurn();
        UpdateTable();
    }

    private void UpdateTable()
    {
        RoomRecord<TState> record = Record;
        _table.Update(_summary, record.Exists, record.Incarnation, record.CreatedAt.UtcTicks, record.Members.Count, _online);
    }

    private Scope CurrentScope() => (_op ?? throw new InvalidOperationException(
        "This can only be called while the room is handling a command, a hook, or inside ExecuteAsync.")).Current;

    /// <summary>
    /// Runs app code with its own outbox and a copy of the state. On failure the state is restored and the outbox dropped;
    /// the exception is returned instead of thrown.
    /// </summary>
    private async Task<Exception?> Guarded(Func<Task> body)
    {
        // Swap in a fresh scope so everything the app code asks for lands there, not in the operation directly.
        // Guarded calls can nest (a hook run during CommitAsync, ExecuteAsync inside a handler); each level merges
        // into the one around it.
        Operation op = _op!;
        Scope outer = op.Current;
        Scope scope = new();
        op.Current = scope;

        // RollbackMode.Copy: deep-copy the state up front so a failure can restore it exactly. Costs a copy per
        // call; RollbackMode.None skips it and handles failure below instead.
        TState? backup = _options.Rollback == RollbackMode.Copy ? _copier.Copy(Record.State) : null;
        try
        {
            await body();

            // A command that went through the step around every command ends here, before its outbox is taken over.
            if (_command is not null)
            {
                await LeaveCommandAsync(scope, failed: false);
            }

            scope.MergeInto(outer);
            return null;
        }
        catch (Exception ex)
        {
            // And here when it failed, before the state goes back: what it left running may still change the state.
            if (_command is not null)
            {
                await LeaveCommandAsync(scope, failed: true);
            }

            if (backup is not null)
            {
                Record.State = backup;
            }
            else if (scope.RoomCodeRan || !CommandContext.ChangesNothing(ex))
            {
                // No copy to go back to. A rejection (or an unknown command, which is one) is trusted to have changed
                // nothing (that is the RollbackMode.None contract), except the rejection of a payload that could not
                // be read: the handler may have changed the state before it read the payload. And except one that the
                // step around the command made after the room's own code had run, or made of another failure of that
                // code: the state is then whatever that code left.
                // Anything else may have left the state half-changed, so go back to what was last saved.
                if (_storage is not null)
                {
                    // Reloading also throws away whatever this operation changed before the failure, so the
                    // operation as a whole must not commit.
                    await ReloadAsync();
                    op.Poisoned = true;
                }
                else if (ex is RoomRejectedException { MayHaveChangedState: true } unreadable)
                {
                    // A client can send such a payload whenever it likes, so it is no Error.
                    LogUnreadablePayload(LogLevel.Warning, unreadable, what: null);
                }
                else if (ex is RoomRejectedException or RoomUnknownCommandException)
                {
                    // Only after the room's own code ran (the test above): a step refused the command too late.
                    _log.LogWarning(
                        "Room {RoomType}/{Room} uses RollbackMode.None and a command was rejected after its handler or the room's AroundCommand ran: its state may be inconsistent. Reject before calling next.",
                        RoomType, LogIds.Room(LogAddress));
                }
                else
                {
                    _log.LogError(LogIds.Exception(ex, LogAddress),
                        "Room {RoomType}/{Room} uses RollbackMode.None and a handler threw: its state may be inconsistent.",
                        RoomType, LogIds.Room(LogAddress));
                }
            }

            // The failed scope is not merged, so its events, role changes, removals and deadlines are dropped.
            return ex;
        }
        finally
        {
            op.Current = outer;
        }
    }

    /// <summary>
    /// Tells the room that a member's presence changed. A method of its own, so that a commit without such a change
    /// keeps nothing for it while it waits.
    /// </summary>
    /// <returns>False when the hook failed: that is logged and recorded as a problem.</returns>
    private async Task<bool> RunPresenceHookAsync(string player, PresenceStatus status)
    {
        Exception? failure = await Guarded(() => OnPresenceChanged(new PlayerId(player), status));
        if (failure is null)
        {
            return true;
        }

        _log.LogError(LogIds.Exception(failure, LogAddress), "OnPresenceChanged failed in room {RoomType}/{Room}.", RoomType,
            LogIds.Room(LogAddress));
        RecordProblem(ProblemKind.Hook, nameof(OnPresenceChanged), failure, player);
        return false;
    }

    /// <summary>
    /// Applies what the operation decided, saves it, and only then lets events out.
    /// </summary>
    private async Task<bool> CommitAsync(Operation op)
    {
        if (op.Poisoned)
        {
            return false;
        }

        // Presence hooks run first, as part of this same operation, so whatever they change or send is committed
        // together with the operation that caused the presence change. A failing hook is logged and skipped; it
        // does not fail the operation.
        if (_info.OverridesOnPresenceChanged && op.PresenceChanges.Count > 0)
        {
            // ToArray: iterate over a copy so the loop is safe even if something adds to the list meanwhile.
            foreach ((string? player, PresenceStatus status) in op.PresenceChanges.ToArray())
            {
                if (await RunPresenceHookAsync(player, status))
                {
                    op.NeedsSave = true;
                }
            }

            if (op.Poisoned)
            {
                return false;
            }
        }

        // Apply the outbox's durable changes to the record. Nothing here is visible to clients yet.
        Scope scope = op.Current;
        RoomRecord<TState> record = Record;

        // Role changes. includeSelf: true — unlike other presence events, the member also needs to learn their new role.
        foreach ((string? player, string? role) in scope.RoleChanges)
        {
            if (!record.Members.TryGetValue(player, out MemberRecord? member) || member.Role == role)
            {
                continue;
            }

            member.Role = role;
            scope.Events.Add(PresenceEvent(player,
                _runtime.TryGetValue(player, out MemberRuntime? rt) ? rt.Status : PresenceStatus.Reconnecting, role,
                includeSelf: true));
        }

        foreach ((string? name, DateTimeOffset? due) in scope.DeadlineChanges)
        {
            if (due is { } at)
            {
                record.Deadlines[name] = at;
            }
            else
            {
                record.Deadlines.Remove(name);
            }
        }

        // Removals. Only the durable part happens now; tearing down their connections and telling others waits
        // until after the save. Duplicate or unknown removals are skipped.
        List<Removal>? removed = null;
        foreach (Removal removal in scope.Removals)
        {
            if (!record.Members.Remove(removal.Player))
            {
                continue;
            }

            // The player's remembered commands stay until they age out, so a retry after they join again finds them.
            (removed ??= []).Add(removal);
        }

        // Kept events get their history positions now: the handler has succeeded, and the save below commits the
        // positions together with everything else. A full block of remembered commands is sealed in the same way. A
        // room that is closing keeps nothing; its history and its remembered commands go with it.
        RoomHistory? history = record.History;
        DedupIndex? dedupBlocks = record.DedupBlocks;
        if (!scope.Close && (!await KeepEventsAsync(scope.Events, op) || (op.NeedsSave && !await SealCommandsAsync(record, op))))
        {
            await UndoSealsAsync();
            return false;
        }

        // Save. Closing the room deletes its stored record instead. In-memory rooms have nothing to save, and
        // operations that only touched non-durable data (presence, attaches) skip the write.
        if (_storage is not null && op.NeedsSave)
        {
            _saveStartedAt = _metrics.TimesSaves ? Stopwatch.GetTimestamp() : 0;
            try
            {
                if (scope.Close)
                {
                    await _storage.ClearStateAsync();
                }
                else
                {
                    await _storage.WriteStateAsync();
                }
            }
            catch (Exception ex)
            {
                if (!scope.Close)
                {
                    _metrics.Saved(RoomType, Outcomes.Error, _saveStartedAt);
                }

                RecordProblem(ProblemKind.Save, scope.Close ? "ClearStateAsync" : "WriteStateAsync", ex);
                // The record in memory now holds changes that are not in storage. Reload to get back to the last
                // saved state; nothing from this operation has been sent, so clients never saw it.
                _log.LogError(LogIds.Exception(ex, LogAddress), "Room {RoomType}/{Room} could not save; the operation was rolled back.",
                    RoomType, LogIds.Room(LogAddress));
                await UndoSealsAsync();
                return false;
            }

            if (!scope.Close)
            {
                _metrics.Saved(RoomType, Outcomes.Ok, _saveStartedAt);
            }
        }

        _history?.SealSettled();
        _commands?.Saved(record.DedupBlocks);

        // Committed. From here on nothing can fail the operation.

        // Timers follow the saved deadlines. A deadline that was set or cancelled starts over with no failure count.
        foreach ((string? name, DateTimeOffset? due) in scope.DeadlineChanges)
        {
            _deadlineFailures.Remove(name);
            if (due is { } at)
            {
                ArmDeadline(name, at);
            }
            else
            {
                DisarmDeadline(name);
            }
        }

        // Everything this operation sends goes out as one numbered batch per gateway, so gateways can keep the order.
        Dictionary<string, DeliveryBatch> batches = new(StringComparer.Ordinal);
        Stamp(scope.Events, batches);

        // The handler's events were stamped above while removed members were still in _runtime, so they still get
        // them. Now drop the removed members; the follow-up notices below are stamped without them.
        if (removed is not null)
        {
            // A room that closes counts once as closed, and not once per member.
            if (!scope.Close)
            {
                foreach (Removal removal in removed)
                {
                    _metrics.Departed(RoomType, RoomMetrics.DepartureReason(removal.ClosedReason));
                }
            }

            List<OutEvent> followUp = [];
            foreach (Removal removal in removed)
            {
                if (!_runtime.Remove(removal.Player, out MemberRuntime? runtime))
                {
                    continue;
                }

                if (runtime.Status == PresenceStatus.Online)
                {
                    _online--;
                }

                _seqFloor = Math.Max(_seqFloor, runtime.Seq + 1);
                runtime.GraceTimer?.Dispose();

                // Kicked/removed members are told why on each of their connections. The notice is addressed to the
                // connections directly (they are no longer members, so they have no stream position). A member whose
                // grace ran out has no connections and no ClosedReason.
                if (removal.ClosedReason is not null && runtime.Connections.Count > 0)
                {
                    followUp.Add(ClosedNotice(removal.ClosedReason, removal.Message,
                        [.. runtime.Connections.Select(c => (c.Value.Gateway, c.Key, c.Value.Generation))]));
                }

                // Their gateways list them until the notice arrives, and the player can be back from elsewhere by then.
                foreach ((string clientId, AttachedConnection connection) in runtime.Connections)
                {
                    _connectionOwner.Remove(clientId);
                    RememberEnded(new ConnectionId(clientId, connection.Generation));
                }

                // The remaining members learn that this one left.
                followUp.Add(PresenceEvent(removal.Player, PresenceStatus.Left, null));
            }

            Stamp(followUp, batches);
        }

        // Closing: every connection still attached gets a final "closed" notice in the same batches, then the
        // activation drops its runtime state and deactivates.
        if (scope.Close)
        {
            List<(string Gateway, string ClientId, long Generation)> everyone =
                [.. _runtime.Values.SelectMany(r => r.Connections.Select(c => (c.Value.Gateway, c.Key, c.Value.Generation)))];
            if (everyone.Count > 0)
            {
                Stamp([ClosedNotice(Wire.ClosedReasons.Closed, scope.CloseMessage, everyone)], batches);
            }

            Send(batches);
            if (_storage is not null)
            {
                // The record is gone from storage; the sealed blocks follow it. An in-memory room's blocks are
                // dropped with the logs in Teardown.
                if (history is not null)
                {
                    await HistoryLog().DeleteAllAsync(history);
                }

                if (dedupBlocks is not null)
                {
                    await CommandLog().DeleteAllAsync(dedupBlocks);
                }
            }

            _metrics.Closed(RoomType);
            Teardown();
        }
        else
        {
            Send(batches);
            if (record.History is { } trimmed && RoomHistoryLog.HasDropped(trimmed))
            {
                // Blocks the limits pushed out of the index: their stored states go now that the record no longer
                // names them, and after the events of this operation have left. A few at a time; what is left
                // waits for the next operation.
                await HistoryLog().DeleteDroppedAsync(trimmed);
            }

            if (record.DedupBlocks is { } index && CommandDedupLog.HasDropped(index))
            {
                // The same for blocks of remembered commands that aged out or were too many.
                await CommandLog().DeleteDroppedAsync(index);
            }

            if (_storage is null && record.Exists && record.Members.Count == 0 && !HoldsEmptyRoom)
            {
                // An in-memory room with nobody in it ceases to exist, unless it still has something to do.
                _metrics.Closed(RoomType);
                Teardown();
            }
        }

        return true;
    }

    /// <summary>
    /// Adds the events of this operation that are to be kept to the room's history, and seals and trims it. Returns
    /// false when a block of history could not be stored: the record is then reloaded, as after a failed save, and the
    /// operation must not commit.
    /// </summary>
    private async ValueTask<bool> KeepEventsAsync(List<OutEvent> events, Operation op)
    {
        RoomHistory? history = null;
        long now = 0;
        foreach (OutEvent outgoing in events)
        {
            if (!outgoing.Keep)
            {
                continue;
            }

            if (history is null)
            {
                history = Record.History ??= new RoomHistory();
                now = Now.UtcTicks;
            }

            outgoing.History = RoomHistoryLog.Append(history, outgoing.Type, outgoing.Data, outgoing.Only,
                outgoing.Except, now);
        }

        if (history is null)
        {
            return true;
        }

        op.NeedsSave = true;
        try
        {
            await HistoryLog().SealAndTrimAsync(history, Record.Incarnation ?? "", now);
            return true;
        }
        catch (Exception ex) when (_storage is not null)
        {
            // Only a persistent room's block store can fail. The record in memory holds entries that are not saved;
            // the caller reloads it.
            _log.LogError(LogIds.Exception(ex, LogAddress),
                "Room {RoomType}/{Room} could not store a block of kept events; the operation was rolled back.", RoomType,
                LogIds.Room(LogAddress));
            RecordProblem(ProblemKind.Save, "SealAndTrimAsync", ex);
            return false;
        }
    }

    /// <summary>
    /// Remembers the operation's command, sealing first what it would take past a ceiling, and lets go of the blocks
    /// that aged out. Returns false when a block could not be stored and the record holds too many unsealed commands to
    /// go on: the operation must not commit, and the caller reloads the record.
    /// </summary>
    private ValueTask<bool> SealCommandsAsync(RoomRecord<TState> record, Operation op) =>
        op.Remembered is null && record.Dedup.Count == 0 && record.DedupResults is null && record.DedupBlocks is null
            ? ValueTask.FromResult(true)
            : CommandLog().SealAndAddAsync(record, op.Remembered, Now.UtcTicks);

    /// <summary>
    /// After an operation failed between sealing a block and saving the record that names it: reloads the record,
    /// then takes away each block the operation stored that the record in storage does not name. A provider can save
    /// the record and still report a failure, and that record then points at the block. When the record cannot be
    /// read either, nothing is known and the blocks are left alone.
    /// </summary>
    private async ValueTask UndoSealsAsync()
    {
        if (_storage is null)
        {
            // Nothing of an in-memory room can fail between a seal and a save.
            _rolledBack = true;
            return;
        }

        bool reloaded = await ReloadAsync();
        _rolledBack = reloaded;
        if (_history is not null)
        {
            if (reloaded)
            {
                await _history.DiscardSealAsync(Record.History);
            }
            else
            {
                _history.SealSettled();
            }
        }

        if (_commands is not null)
        {
            await _commands.AfterFailedSaveAsync(Record.DedupBlocks, reloaded);
        }
    }

    /// <summary>
    /// The room's log of remembered commands, created on first use: over the room type's storage provider when it
    /// has one, in memory otherwise.
    /// </summary>
    private CommandDedupLog CommandLog() => _commands ??= new CommandDedupLog(
        _options.StorageProvider is { } provider
            ? new StoredBlocks<DedupBlock>(
                GrainContext.ActivationServices.GetRequiredKeyedService<IGrainStorage>(provider), GrainContext.GrainId,
                StoredBlocks<DedupBlock>.DedupPrefix)
            : new MemoryBlocks<DedupBlock>(),
        _options.StorageProvider is { } chunkProvider
            ? new StoredBlocks<DedupResultChunk>(
                GrainContext.ActivationServices.GetRequiredKeyedService<IGrainStorage>(chunkProvider), GrainContext.GrainId,
                StoredBlocks<DedupResultChunk>.DedupResultsPrefix)
            : new MemoryBlocks<DedupResultChunk>(),
        _options, _time, LogIds.ForRoom(_log, LogAddress), writeFailed: ex => RecordProblem(ProblemKind.Save, "SealAndAddAsync", ex));

    /// <summary>
    /// The room's history log, created on first use: over the room type's storage provider when it has one, in
    /// memory otherwise.
    /// </summary>
    private RoomHistoryLog HistoryLog() => _history ??= new RoomHistoryLog(
        _options.StorageProvider is { } provider
            ? new StoredBlocks<HistoryBlock>(
                GrainContext.ActivationServices.GetRequiredKeyedService<IGrainStorage>(provider), GrainContext.GrainId,
                StoredBlocks<HistoryBlock>.HistoryPrefix)
            : new MemoryBlocks<HistoryBlock>(),
        _options.History, LogIds.ForRoom(_log, LogAddress));

    /// <summary>
    /// Gives each event its per-player sequence numbers and sorts it into the batch of each gateway involved.
    /// </summary>
    private void Stamp(List<OutEvent> events, Dictionary<string, DeliveryBatch> batches)
    {
        foreach (OutEvent outgoing in events)
        {
            // One DeliveryItem per gateway per event: the payload is sent to each gateway once, with a list of the
            // connections there that receive it and the sequence number each of them sees.
            Dictionary<string, DeliveryItem>? items = null;

            void Add(string gateway, string clientId, long generation, long seq)
            {
                items ??= new(StringComparer.Ordinal);
                if (!items.TryGetValue(gateway, out DeliveryItem? item))
                {
                    item = new DeliveryItem
                    {
                        Type = outgoing.Type,
                        Data = outgoing.Data,
                        Sequenced = outgoing.Sequenced,
                        History = outgoing.History,
                    };
                    items[gateway] = item;
                    if (!batches.TryGetValue(gateway, out DeliveryBatch? batch))
                    {
                        batch = new DeliveryBatch
                        {
                            Room = $"{RoomType}/{RoomId}", Incarnation = Record.Incarnation ?? "", Epoch = _epoch
                        };
                        batches[gateway] = batch;
                    }

                    batch.Items.Add(item);
                }

                item.Targets.Add(new DeliveryTarget { ClientId = clientId, Seq = seq, Generation = generation });
            }

            // Three ways to address an event:
            // 1. Explicit connections (closed notices): no member stream is involved, so seq 0 and no position moves.
            if (outgoing.Targets is not null)
            {
                foreach ((string? gateway, string? clientId, long generation) in outgoing.Targets)
                {
                    Add(gateway, clientId, generation, 0);
                }

                continue;
            }

            // 2. One member (SendTo).
            if (outgoing.Only is not null)
            {
                if (_runtime.TryGetValue(outgoing.Only, out MemberRuntime? only))
                {
                    Advance(only);
                }

                continue;
            }

            // 3. Every member, optionally minus one (Broadcast, presence events).
            foreach ((string? player, MemberRuntime? runtime) in _runtime)
            {
                if (player != outgoing.Except)
                {
                    Advance(runtime);
                }
            }

            void Advance(MemberRuntime runtime)
            {
                // Every member's position advances, attached or not: a returning member's snapshot starts from it.
                long seq = ++runtime.Seq;
                foreach ((string? clientId, AttachedConnection connection) in runtime.Connections)
                {
                    Add(connection.Gateway, clientId, connection.Generation, seq);
                }
            }
        }
    }

    private void Send(Dictionary<string, DeliveryBatch> batches)
    {
        foreach ((string? gateway, DeliveryBatch? batch) in batches)
        {
            // The gateway's lease expired (CheckLeases removed it); its connections are being detached anyway.
            if (!_gateways.TryGetValue(gateway, out GatewayLease? lease))
            {
                continue;
            }

            // One-way calls can arrive out of order. The number lets the gateway put a room's batches back in order.
            _batchNumbers[gateway] = batch.Number = _batchNumbers.GetValueOrDefault(gateway) + 1;
            batch.EpochOrder = _epochOrder;
            try
            {
                // One-way: the room does not wait for delivery. A lost batch is repaired by the client's sync.
                _ = lease.Observer.Deliver(batch);
            }
            catch (Exception ex)
            {
                // Checked first: a gateway that has gone fails every batch until the room learns it, and the name of the
                // room is not worked out for a level nobody writes.
                if (_log.IsEnabled(LogLevel.Debug))
                {
                    _log.LogDebug(LogIds.Exception(ex, LogAddress), "Room {RoomType}/{Room} could not hand a batch to gateway {Gateway}.",
                        RoomType, LogIds.Room(LogAddress), gateway);
                }
            }
        }
    }

    /// <summary>
    /// Replaces the in-memory record with the last saved one, then realigns presence and timers with it.
    /// </summary>
    /// <returns>False when the saved state could not be read: the record in memory is then not the stored one.</returns>
    private async Task<bool> ReloadAsync()
    {
        bool reloaded = true;
        try
        {
            await _storage!.ReadStateAsync();

            // A provider can save the record and then report a failure, so that the creating join answered
            // not-committed and the record is there all the same. Nothing else clears the flag then: the join that
            // tries again finds the room existing. With no record the room is not counted, not even for a moment.
            if (Record.Exists)
            {
                _summary.Creating = false;
            }
        }
        catch (Exception ex)
        {
            // What is in memory was never saved and the saved state cannot be read: start over on the next call.
            _log.LogError(LogIds.Exception(ex, LogAddress), "Room {RoomType}/{Room} could not reload its saved state; deactivating.",
                RoomType, LogIds.Room(LogAddress));
            RecordProblem(ProblemKind.Reload, "ReadStateAsync", ex);
            DeactivateOnIdle();
            reloaded = false;
        }

        // Deadlines that are already due wait a second instead of firing at once, so a reload caused by a failing
        // deadline hook cannot turn into a tight retry loop.
        ReconcileRuntime(retryDelay: TimeSpan.FromSeconds(1));
        return reloaded;
    }

    /// <summary>
    /// Brings the non-durable parts (presence, timers) back in line with the record.
    /// </summary>
    private void ReconcileRuntime(TimeSpan retryDelay)
    {
        RoomRecord<TState> record = Record;

        // 1. Forget runtime data of players who are not members in the record (or of a room that no longer exists).
        foreach (string? player in _runtime.Keys.Where(p => !record.Exists || !record.Members.ContainsKey(p)).ToList())
        {
            if (!_runtime.Remove(player, out MemberRuntime? runtime))
            {
                continue;
            }

            _seqFloor = Math.Max(_seqFloor, runtime.Seq + 1);
            runtime.GraceTimer?.Dispose();
            foreach (string clientId in runtime.Connections.Keys)
            {
                _connectionOwner.Remove(clientId);
            }
        }

        // 2. Drop every deadline timer; they are re-armed from the record below.
        foreach (string? name in _deadlineTimers.Keys.ToList())
        {
            DisarmDeadline(name);
        }

        if (!record.Exists)
        {
            // Every runtime was dropped above, so nobody is online.
            _online = 0;
            return;
        }

        // 3. Every member needs runtime data. One with no attached connection is "reconnecting" and gets a grace
        //    period; existing grace timers are left running rather than restarted.
        //    The members online are counted on the way: since step 1 nobody but a member has runtime data.
        int online = 0;
        foreach (string player in record.Members.Keys)
        {
            if (!_runtime.TryGetValue(player, out MemberRuntime? runtime))
            {
                _runtime[player] = runtime = new MemberRuntime
                {
                    Status = PresenceStatus.Reconnecting, Seq = _seqFloor
                };
            }

            if (runtime.Connections.Count == 0 && runtime.GraceTimer is null)
            {
                runtime.Status = PresenceStatus.Reconnecting;
                StartGrace(player, runtime);
            }

            if (runtime.Status == PresenceStatus.Online)
            {
                online++;
            }
        }

        _online = online;

        // 4. Arm a timer per saved deadline. Ones already overdue fire after retryDelay.
        DateTimeOffset earliest = Now + retryDelay;
        foreach ((string? name, DateTimeOffset due) in record.Deadlines)
        {
            ArmDeadline(name, due < earliest ? earliest : due);
        }
    }

    private Task OnRoomActivating(CancellationToken cancellationToken)
    {
        // After a restart every member starts as "reconnecting" with a fresh grace period, so nobody forfeits because a server failed.
        ReconcileRuntime(retryDelay: TimeSpan.Zero);
        UpdateTable();

        // Periodically drops gateways that stopped renewing. KeepAlive = false: this timer alone does not keep an
        // idle room activated.
        this.RegisterGrainTimer(CheckLeases,
            new GrainTimerCreationOptions
            {
                DueTime = _options.LeaseCheckInterval, Period = _options.LeaseCheckInterval, KeepAlive = false
            });
        return Task.CompletedTask;
    }

    private Task OnRoomStopped(CancellationToken cancellationToken)
    {
        _table.Remove(_summary);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Ends the room in this activation: stops all timers, forgets presence and connections, clears an in-memory
    /// record, and deactivates. Stored state is cleared by <c>CommitAsync</c>, not here.
    /// </summary>
    private void Teardown()
    {
        foreach (MemberRuntime runtime in _runtime.Values)
        {
            _seqFloor = Math.Max(_seqFloor, runtime.Seq + 1);
            runtime.GraceTimer?.Dispose();
        }

        // With the logs go an in-memory room's sealed blocks.
        _history = null;
        _commands = null;
        _runtime.Clear();
        _online = 0;
        _connectionOwner.Clear();
        _deadlineFailures.Clear();
        foreach (string? name in _deadlineTimers.Keys.ToList())
        {
            DisarmDeadline(name);
        }

        if (_storage is null)
        {
            _memory = new RoomRecord<TState>();
        }

        DeactivateOnIdle();
    }

    /// <summary>
    /// Reverts a creation that was refused before it was saved, so the activation is back to "room does not exist".
    /// </summary>
    private void UndoCreate()
    {
        RoomRecord<TState> record = Record;
        record.Exists = false;
        record.Incarnation = null;
        record.State = new TState();
        DeactivateOnIdle();
    }

    // ---------------------------------------------------------------- connections, presence, leases

    /// <summary>
    /// Records that <paramref name="gateway"/> is alive, keeps its latest observer reference for delivery, and adjusts
    /// this epoch's rank if the gateway has already seen a higher one.
    /// </summary>
    private void TouchGateway(GatewayRef gateway, KnownEpoch known = default)
    {
        if (!_gateways.TryGetValue(gateway.Id.Value, out GatewayLease? lease))
        {
            _gateways[gateway.Id.Value] = lease = new GatewayLease();
        }

        lease.Observer = gateway.Observer;
        lease.LastRenewal = Now;

        // The gateway has seen another epoch of this room ranked at or above this one, so it would drop this epoch's
        // batches as stale. This epoch is the live one (the gateway is talking to it), so it moves above.
        if (known.Epoch is not null && known.Epoch != _epoch && known.Order >= _epochOrder &&
            known.Order < long.MaxValue)
        {
            _epochOrder = known.Order + 1;
        }
    }

    /// <summary>
    /// Attaches a connection to a member. Returns true when it was not attached before.
    /// </summary>
    private bool Attach(ConnectionId connection, string player, string gateway)
    {
        MemberRuntime runtime = _runtime[player];
        if (runtime.Connections.TryGetValue(connection.ClientId, out AttachedConnection existing))
        {
            // A request from an older generation of this client id arrived late: the newer connection stays.
            if (existing.Generation > connection.Generation)
            {
                return false;
            }

            // Same connection, same gateway: already attached, nothing to do. (Same generation through a different
            // gateway falls through and is treated as a fresh attach, so the reply carries a snapshot.)
            if (existing.Generation == connection.Generation && existing.Gateway == gateway)
            {
                return false;
            }
        }
        else if (_connectionOwner.TryGetValue(connection.ClientId, out string? previousOwner) &&
                 previousOwner != player && _runtime.TryGetValue(previousOwner, out MemberRuntime? previous))
        {
            // The client id was attached as a different player (for example, the tab signed in as someone else).
            // A client id belongs to one player at a time, so take it away from the previous one.
            previous.Connections.Remove(connection.ClientId);
            if (previous.Connections.Count == 0)
            {
                SetPresence(previousOwner, previous, PresenceStatus.Reconnecting);
            }
        }

        // Store (or replace with the newer generation / new gateway) and mark the member online if they were not.
        runtime.Connections[connection.ClientId] = new AttachedConnection(connection.Generation, gateway);
        _connectionOwner[connection.ClientId] = player;
        _ended?.Forget(connection.ClientId);
        if (runtime.Status != PresenceStatus.Online)
        {
            SetPresence(player, runtime, PresenceStatus.Online);
        }

        return true;
    }

    /// <summary>
    /// Detaches a connection, but only the exact generation named: a late disconnect never removes a newer connection.
    /// </summary>
    /// <returns>True when the connection was attached and is not any more; false when it changed nothing.</returns>
    private bool DetachConnection(ConnectionId connection)
    {
        if (!_connectionOwner.TryGetValue(connection.ClientId, out string? player) ||
            !_runtime.TryGetValue(player, out MemberRuntime? runtime))
        {
            return false;
        }

        if (!runtime.Connections.TryGetValue(connection.ClientId, out AttachedConnection attached) ||
            attached.Generation != connection.Generation)
        {
            return false;
        }

        runtime.Connections.Remove(connection.ClientId);
        _connectionOwner.Remove(connection.ClientId);

        // A member with another tab still attached stays online; only the last connection going starts the grace period.
        if (runtime.Connections.Count == 0)
        {
            SetPresence(player, runtime, PresenceStatus.Reconnecting);
        }

        return true;
    }

    /// <summary>
    /// Remembers that a connection ended, for lease renewals made before that reach the room later. Not for the
    /// connections of a gateway whose lease ran out: it may only have been slow, and its next renewal brings them back.
    /// </summary>
    private void RememberEnded(ConnectionId connection) => (_ended ??= new EndedConnections()).Add(connection, Now);

    /// <summary>
    /// Changes a member's presence: (re)starts or stops the grace timer, queues a presence event for the other members,
    /// and records the change so <c>CommitAsync</c> can run <see cref="OnPresenceChanged"/>. Must run inside an operation.
    /// </summary>
    private void SetPresence(string player, MemberRuntime runtime, PresenceStatus status)
    {
        _online += (status == PresenceStatus.Online ? 1 : 0) - (runtime.Status == PresenceStatus.Online ? 1 : 0);
        runtime.Status = status;
        runtime.GraceTimer?.Dispose();
        runtime.GraceTimer = null;
        if (status == PresenceStatus.Reconnecting)
        {
            StartGrace(player, runtime);
        }

        Operation op = _op!;
        op.Current.Events.Add(PresenceEvent(player, status,
            Record.Members.TryGetValue(player, out MemberRecord? member) ? member.Role : null));
        op.PresenceChanges.Add((player, status));
    }

    /// <summary>
    /// Gives a disconnected member <see cref="RoomOptions.GracePeriod"/> to come back before they are removed.
    /// </summary>
    private void StartGrace(string player, MemberRuntime runtime)
    {
        // One-shot timer. KeepAlive = true: the room must stay activated for the grace period to run out, otherwise an
        // idle room would deactivate and the member would never be removed.
        runtime.GraceTimer = this.RegisterGrainTimer(() => GraceExpired(player),
            new GrainTimerCreationOptions
            {
                DueTime = _options.GracePeriod, Period = Timeout.InfiniteTimeSpan, KeepAlive = true
            });
    }

    private async Task GraceExpired(string player)
    {
        // The member came back, or was removed some other way, after the timer was already queued.
        if (!_runtime.TryGetValue(player, out MemberRuntime? runtime) || runtime.Status != PresenceStatus.Reconnecting)
        {
            return;
        }

        runtime.GraceTimer?.Dispose();
        runtime.GraceTimer = null;
        Operation op = Begin(TurnKind.Grace);
        try
        {
            if (_info.OverridesOnPlayerLeft)
            {
                Exception? failure = await Guarded(() => OnPlayerLeft(new PlayerId(player), LeaveReason.GraceExpired));
                if (failure is not null)
                {
                    _log.LogError(LogIds.Exception(failure, LogAddress), "OnPlayerLeft failed in room {RoomType}/{Room}.", RoomType,
                        LogIds.Room(LogAddress));
                    RecordProblem(ProblemKind.Hook, nameof(OnPlayerLeft), failure, player);
                }
            }

            // The member is removed even if the hook failed: a buggy hook must not keep a departed player in the room.
            // No closed reason, since there is no connection left to tell.
            op.Current.Removals.Add(new Removal(player, null, null));
            op.NeedsSave = true;
            await CommitAsync(op);
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Treats a gateway that has not called for <see cref="RoomOptions.LeaseTimeout"/> as gone (crashed or cut off)
    /// and detaches its connections, so their members go "reconnecting" instead of looking online forever.
    /// </summary>
    private async Task CheckLeases()
    {
        if (_ended?.DropExpired(Now) == true)
        {
            _ended = null;
        }

        if (_gateways.Count == 0)
        {
            return;
        }

        DateTimeOffset cutoff = Now - _options.LeaseTimeout;
        List<string> dead = [.. _gateways.Where(g => g.Value.LastRenewal < cutoff).Select(g => g.Key)];
        if (dead.Count == 0)
        {
            return;
        }

        foreach (string? gateway in dead)
        {
            _gateways.Remove(gateway);
        }

        if (!Record.Exists)
        {
            return;
        }

        Operation op = Begin(TurnKind.Leases);
        try
        {
            List<ConnectionId> lost = [];
            foreach (MemberRuntime runtime in _runtime.Values)
            {
                foreach ((string? clientId, AttachedConnection connection) in runtime.Connections)
                {
                    if (dead.Contains(connection.Gateway))
                    {
                        lost.Add(new ConnectionId(clientId, connection.Generation));
                    }
                }
            }

            foreach (ConnectionId connection in lost)
            {
                if (DetachConnection(connection))
                {
                    NoteDeparture();
                }
            }

            await CommitAsync(op);
        }
        finally
        {
            End();
        }
    }

    // ---------------------------------------------------------------- deadlines
    //
    // Record.Deadlines (durable) is the truth; _deadlineTimers are one-shot Orleans timers that mirror it in this
    // activation. Timers are re-created from the record on activation and after a reload.

    private void ArmDeadline(string name, DateTimeOffset due) => ArmDeadlineIn(name, due - Now);

    /// <summary>
    /// A deadline whose hook failed is still due. Tries it again after a second, then after longer and longer waits
    /// up to a minute, so a hook that keeps failing does not spin.
    /// </summary>
    private void RetryDeadlineLater(string name)
    {
        // Gone with the room, or already re-armed because the state was reloaded.
        if (!Record.Exists || !Record.Deadlines.ContainsKey(name) || _deadlineTimers.ContainsKey(name))
        {
            return;
        }

        // 1s, 2s, 4s ... 32s, then 60s for every later attempt.
        int failures = _deadlineFailures[name] = _deadlineFailures.GetValueOrDefault(name) + 1;
        ArmDeadlineIn(name, TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(failures - 1, 6)))));
    }

    private void ArmDeadlineIn(string name, TimeSpan delay)
    {
        DisarmDeadline(name);
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        // Orleans timers cannot wait arbitrarily long, so a far-off deadline is armed for at most 30 days; when that
        // timer fires early, DeadlineFired sees the deadline is not due yet and arms it again.
        if (delay > s_maxTimerDelay)
        {
            delay = s_maxTimerDelay;
        }

        // KeepAlive = true: a pending deadline keeps the room activated so the timer can fire.
        _deadlineTimers[name] = this.RegisterGrainTimer(() => DeadlineFired(name),
            new GrainTimerCreationOptions { DueTime = delay, Period = Timeout.InfiniteTimeSpan, KeepAlive = true });
    }

    private static readonly TimeSpan s_maxTimerDelay = TimeSpan.FromDays(30);

    private void DisarmDeadline(string name)
    {
        if (_deadlineTimers.Remove(name, out IGrainTimer? timer))
        {
            timer.Dispose();
        }
    }

    private async Task DeadlineFired(string name)
    {
        DisarmDeadline(name);

        // Cancelled (or the room closed) after this timer was armed.
        if (!Record.Exists || !Record.Deadlines.TryGetValue(name, out DateTimeOffset due))
        {
            return;
        }

        // Fired early: the 30-day cap, or timer imprecision beyond a small tolerance. Wait for the real due time.
        if (due > Now + TimeSpan.FromMilliseconds(50))
        {
            ArmDeadline(name, due);
            return;
        }

        bool failed = false;
        Operation op = Begin(TurnKind.Deadline, name);
        try
        {
            // Removing the deadline is part of the hook's own scope: a hook that throws changes nothing, so its
            // deadline stays and is tried again. The hook may schedule the same name again; that change comes later
            // in the scope and wins.
            Exception? failure = await Guarded(() =>
            {
                CurrentScope().DeadlineChanges.Add((name, null));
                return OnDeadline(name);
            });
            if (failure is not null)
            {
                _log.LogError(LogIds.Exception(failure, LogAddress),
                    "OnDeadline('{Deadline}') failed in room {RoomType}/{Room}; it will be tried again.", name, RoomType,
                    LogIds.Room(LogAddress));
                RecordProblem(ProblemKind.Hook, nameof(OnDeadline), failure);
                failed = true;
            }
            else
            {
                op.NeedsSave = true;
            }

            await CommitAsync(op);
        }
        finally
        {
            End();
        }

        if (failed)
        {
            RetryDeadlineLater(name);
        }
    }

    // ---------------------------------------------------------------- de-duplication
    //
    // Clients may resend a command (for example after a reconnect) without knowing whether it already ran. The room's
    // recent successful commands are remembered (their ids and the handlers' results), so a resend returns the first
    // outcome instead of running the handler twice. The newest are in the record's open block and chunk; older ones in
    // sealed blocks and chunks, whose ids the activation reads when a command first needs them. Being saved, they
    // survive restarts with the state.

    /// <summary>
    /// The recorded outcome of a command the room remembers, an <c>unavailable</c> error when the room cannot tell now
    /// whether it ran or cannot return its result, or null when the command is to run.
    /// </summary>
    private async ValueTask<RoomReply?> FindRecordedAsync(string player, string commandId)
    {
        RoomRecord<TState> record = Record;
        if (record.Dedup.Count == 0 && record.DedupBlocks is null)
        {
            return null;
        }

        (DedupLookup lookup, byte[]? result) = await CommandLog().FindAsync(record, player, commandId, Now.UtcTicks);
        switch (lookup)
        {
            case DedupLookup.Found:
                // Only successful commands are remembered, in the room's one incarnation: the outcome is this.
                RoomReply reply = RoomReply.Ok(data: result);
                reply.Incarnation = record.Incarnation;
                return reply;
            case DedupLookup.Unavailable:
                // The command may have run, or ran and its result is gone. It must not run; the client retries with the
                // same id until its request times out.
                return RoomReply.Error(Wire.Codes.Unavailable, "The room cannot return this command's outcome now.");
            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- helpers

    private RoomPayload Payload(byte[]? bytes) => new(bytes, _serializer);

    private RoomMember ToRoomMember(MemberRecord member) =>
        new(new PlayerId(member.Player), member.Role,
            _runtime.TryGetValue(member.Player, out MemberRuntime? runtime)
                ? runtime.Status
                : PresenceStatus.Reconnecting);

    /// <summary>
    /// Builds what a connection needs to (re)start following the room: the viewer's own view of the state, the member
    /// list, and the stream position (incarnation, epoch, At) that the next events continue from.
    /// </summary>
    /// <param name="player">The viewer.</param>
    /// <param name="after">
    /// The history position the viewer's client has reached in this incarnation, or null when the room was not told.
    /// With it, the snapshot carries the kept events the client missed.
    /// </param>
    private async ValueTask<SnapshotData> BuildSnapshotAsync(string player, long? after)
    {
        RoomRecord<TState> record = Record;
        List<MemberInfo> members = new(record.Members.Count);
        MemberInfo? you = null;
        foreach (MemberRecord member in record.Members.Values)
        {
            MemberInfo info = new()
            {
                Player = member.Player,
                Role = member.Role,
                Status = _runtime.TryGetValue(member.Player, out MemberRuntime? runtime)
                    ? runtime.Status
                    : PresenceStatus.Reconnecting,
            };
            members.Add(info);
            if (member.Player == player)
            {
                you = info;
            }
        }

        byte[]? view;
        try
        {
            view = _serializer.Serialize(GetSnapshot(new PlayerId(player)));
        }
        catch (Exception ex)
        {
            // The caller gets the exception, as before: the client is told the room is unavailable.
            _log.LogError(LogIds.Exception(ex, LogAddress), "GetSnapshot failed in room {RoomType}/{Room}.", RoomType,
                LogIds.Room(LogAddress));
            RecordProblem(ProblemKind.Snapshot, nameof(GetSnapshot), ex, player);
            throw;
        }

        _metrics.Snapshot(RoomType, view?.Length ?? 0);
        SnapshotData snapshot = new()
        {
            Incarnation = record.Incarnation ?? "",
            Epoch = _epoch,
            At = _runtime[player].Seq,
            View = view,
            Members = members,
            You = you!,
        };

        if (record.History is not { } history)
        {
            return snapshot;
        }

        snapshot.History = history.Head;
        if (after is not { } place)
        {
            return snapshot;
        }

        // A place above the head cannot be right; the head is the most a client can have.
        place = Math.Clamp(place, 0, history.Head);
        if (place == history.Head)
        {
            snapshot.CatchUp = new KeptCatchUp { After = place };
            return snapshot;
        }

        // A block that cannot be read ends the read early, which shows as a gap: the join or sync itself never fails
        // for it.
        HistoryRead read = await HistoryLog().ReadAsync(history, snapshot.Incarnation, player, place, long.MaxValue,
            RoomHistoryLog.PageEvents, Now.UtcTicks);
        snapshot.CatchUp = new KeptCatchUp
        {
            After = place, Missed = read.Events, Gap = read.CoveredFrom > place + 1
        };
        return snapshot;
    }

    /// <summary>
    /// Where a client's catch-up starts: the place it names in this incarnation's history. Place 0 without an
    /// incarnation says the client has seen none of the history: a new client asks for every kept event it may read
    /// that way. A place in another incarnation means nothing here, except in a room that
    /// <see cref="CatchesUpFromAnotherIncarnation"/>, which reads it as 0. Null asks for no catch-up.
    /// </summary>
    private long? CatchUpPlace(string? incarnation, long? place)
    {
        if (place is null || incarnation == Record.Incarnation)
        {
            return place;
        }

        return (incarnation is null && place == 0) || CatchesUpFromAnotherIncarnation ? 0 : null;
    }

    /// <summary>
    /// True for a room whose every kept event a returning client is to get, even when the room was replaced while it
    /// was away (the user channel): a place in another incarnation then asks for this one's history from the start.
    /// </summary>
    private protected virtual bool CatchesUpFromAnotherIncarnation => false;

    /// <summary>
    /// True while an in-memory room is to be kept although it has no member: it keeps its state and its deadlines, and
    /// a player can join it. Asked after every commit that leaves such a room without a member, so the room ends with
    /// the first of them that finds this false; a room that answers true must have a deadline set, or another
    /// operation to come, that ends the wait. A room with storage is kept anyway and is not asked.
    /// </summary>
    private protected virtual bool HoldsEmptyRoom => false;

    /// <summary>
    /// Turns app-code failure into a reply. A deliberate rejection passes its message to the client; any other
    /// exception is a bug, so it is logged and the client gets a generic error without internal details.
    /// </summary>
    private RoomReply FailureReply(Exception failure, string rejectionCode, string what, ProblemKind kind, string? player)
    {
        if (failure is RoomRejectedException rejected)
        {
            // The client is told why; the room's developer learns which payload type could not be read. A rejection the
            // room made on purpose is not logged: it is the room working as written. An in-memory room with
            // RollbackMode.None has logged this one already, where it could not restore the state (see Guarded).
            if (rejected.MayHaveChangedState && (_storage is not null || _options.Rollback != RollbackMode.None))
            {
                LogUnreadablePayload(LogLevel.Information, rejected, what);
            }

            return RoomReply.Rejected(rejected.Code ?? rejectionCode, rejected.Message);
        }

        if (failure is RoomUnknownCommandException unknown)
        {
            return UnknownCommandReply(unknown.Command);
        }

        _log.LogError(LogIds.Exception(failure, LogAddress), "{What} failed in room {RoomType}/{Room}.", what, RoomType,
            LogIds.Room(LogAddress));
        RecordProblem(kind, what, failure, player);
        return RoomReply.Error(Wire.Codes.HandlerError, "The room could not process this request.");
    }

    /// <summary>
    /// Counts a problem in the metrics, the summary and the silo's totals, and keeps it in the silo's log: the only way
    /// a room does. A rejection and an unknown command are the room doing its job, and are none. Never throws: a
    /// problem that cannot be kept must not fail the room's operation or hide the exception it is about.
    /// </summary>
    /// <param name="kind">What went wrong.</param>
    /// <param name="name">The command or hook, or the call that failed.</param>
    /// <param name="exception">The exception.</param>
    /// <param name="player">The player whose request it was, if there was one.</param>
    private void RecordProblem(ProblemKind kind, string name, Exception exception, string? player = null)
    {
        if (exception is RoomRejectedException or RoomUnknownCommandException)
        {
            return;
        }

        _metrics.Problem(RoomType, kind);
        try
        {
            DateTimeOffset at = Now;
            _table.CountProblem(_summary, kind, name, at.UtcTicks);
            _problems.Add(RoomProblem.Create(at, kind, RoomType, RoomId, Record.Incarnation, name, player, exception));
        }
        catch (Exception)
        {
            // Nothing here is expected to throw. If something does, the problem is still counted in the metrics, and
            // the exception it is about goes on as it would have; logging this could throw again.
        }
    }

    /// <summary>
    /// Logs a payload that <see cref="RoomPayload.As{T}"/> could not read. Never throws: the exception comes from the
    /// app's serializer, and one that a logging provider cannot write out must not cost the client its rejection.
    /// </summary>
    /// <param name="level">The level to log at.</param>
    /// <param name="rejected">The rejection, with the serializer's exception as its inner one.</param>
    /// <param name="what">The hook or command that read the payload; null when the room could not restore its state.</param>
    private void LogUnreadablePayload(LogLevel level, RoomRejectedException rejected, string? what)
    {
        if (!_log.IsEnabled(level))
        {
            return;
        }

        try
        {
            Write(rejected.InnerException);
        }
        catch (Exception)
        {
            try
            {
                Write(null);
            }
            catch (Exception)
            {
                // The provider itself is broken, and there is nowhere left to say so.
            }
        }

        void Write(Exception? exception)
        {
            if (what is null)
            {
                _log.Log(level, LogIds.Exception(exception, LogAddress),
                    "Room {RoomType}/{Room} uses RollbackMode.None and could not read a payload: its state may be inconsistent.",
                    RoomType, LogIds.Room(LogAddress));
            }
            else
            {
                _log.Log(level, LogIds.Exception(exception, LogAddress), "{What} rejected a payload it could not read in room {RoomType}/{Room}.",
                    what, RoomType, LogIds.Room(LogAddress));
            }
        }
    }

    // The same reply whether the room refused the name up front or OnCommand did.
    private static RoomReply UnknownCommandReply(string name) =>
        RoomReply.Error(Wire.Codes.UnknownCommand, $"This room has no command '{name}'.");

    // A framework event about a member. By default it goes to everyone except that member, who already knows.
    private OutEvent PresenceEvent(string player, PresenceStatus status, string? role, bool includeSelf = false) =>
        new()
        {
            Type = Wire.Types.Presence,
            Data = FrameworkJson.Serialize(new PresenceNotice(player, StatusName(status), role)),
            Except = includeSelf ? null : player,
        };

    // Tells specific connections they are out of the room. Not sequenced: it ends the stream rather than continuing it.
    private OutEvent ClosedNotice(string reason, string? message, List<(string Gateway, string ClientId, long Generation)> targets) =>
        new()
        {
            Type = Wire.Types.Closed,
            Data = FrameworkJson.Serialize(new ClosedNotice(reason, message)),
            Sequenced = false,
            Targets = targets,
        };

    private static string StatusName(PresenceStatus status) => status switch
    {
        PresenceStatus.Online => "online",
        PresenceStatus.Reconnecting => "reconnecting",
        _ => "left",
    };

    private static string EventName(string name)
    {
        if (string.IsNullOrEmpty(name) || name[0] == '$')
        {
            throw new ArgumentException("Event names must not be empty or start with '$'.", nameof(name));
        }

        return name;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// One unit of room work, from <c>Begin</c> to <c>End</c>.
    /// </summary>
    private sealed class Operation
    {
        // The outbox app code currently writes to. Guarded swaps in a nested scope and merges it back on success.
        public Scope Current = new();

        // Presence changes made during the operation, for OnPresenceChanged to see at commit time.
        public readonly List<(string Player, PresenceStatus Status)> PresenceChanges = [];

        // Something durable changed, so CommitAsync must write the record.
        public bool NeedsSave;

        // The state was reloaded mid-operation (RollbackMode.None failure); the operation must not commit.
        public bool Poisoned;

        // The command that succeeded, for the commit to remember; null when there is none.
        public DedupEntry? Remembered;

        // A posted command: nobody reads its outcome, so its handler's return value is not serialized.
        public bool DiscardsResult;
    }

    /// <summary>
    /// What app code asked for during one guarded call; merged into the operation only if the call succeeds.
    /// </summary>
    private sealed class Scope
    {
        public readonly List<OutEvent> Events = [];
        public readonly List<(string Player, string? Role)> RoleChanges = [];
        public readonly List<Removal> Removals = [];
        public readonly List<(string Name, DateTimeOffset? Due)> DeadlineChanges = [];
        public bool Close;
        public string? CloseMessage;

        // The room's own code (the handler, or the room's AroundCommand) ran in this scope before the command failed
        // with something else, so a rejection is not one that changed nothing. Set only in a room with
        // RollbackMode.None, for a command that goes through the step around every command.
        public bool RoomCodeRan;

        public void MergeInto(Scope target)
        {
            target.Events.AddRange(Events);
            target.RoleChanges.AddRange(RoleChanges);
            target.Removals.AddRange(Removals);
            target.DeadlineChanges.AddRange(DeadlineChanges);
            if (Close)
            {
                target.Close = true;
                target.CloseMessage = CloseMessage;
            }
        }
    }

    /// <summary>
    /// An event waiting for commit. Addressed by <see cref="Targets"/> (explicit connections), else
    /// <see cref="Only"/> (one member), else every member but <see cref="Except"/>.
    /// </summary>
    private sealed class OutEvent
    {
        public required string Type;
        public byte[]? Data;
        public string? Only;
        public string? Except;
        public bool Sequenced = true;

        // Keep: the room keeps this event. History: the position it got when its operation committed, 0 until then.
        public bool Keep;
        public long History;
        public List<(string Gateway, string ClientId, long Generation)>? Targets;
    }

    // A member to remove. ClosedReason (kicked / removed) is sent to their connections; null sends nothing.
    private sealed record Removal(string Player, string? ClosedReason, string? Message);

    /// <summary>
    /// The non-durable side of a member in this activation.
    /// </summary>
    private sealed class MemberRuntime
    {
        // Sequence number of the last event addressed to this member in the current epoch.
        public long Seq;
        public PresenceStatus Status;

        // Running while the member is "reconnecting"; removes them when it fires.
        public IGrainTimer? GraceTimer;

        // Attached connections by MQTT client id. A member can have several (one per tab or device).
        public readonly Dictionary<string, AttachedConnection> Connections = new(StringComparer.Ordinal);
    }

    // Which generation of a client id is attached, and through which gateway its events go.
    private readonly record struct AttachedConnection(long Generation, string Gateway);

    // A gateway this room delivers to, and when it last called (see CheckLeases).
    private sealed class GatewayLease
    {
        public IGatewayObserver Observer = null!;
        public DateTimeOffset LastRenewal;
    }
}
