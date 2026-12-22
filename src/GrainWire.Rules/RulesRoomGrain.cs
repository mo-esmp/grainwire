using System.Text.Json;
using GrainWire.Rules.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrainWire.Rules;

/// <summary>
/// A room whose rules run as an HTTP service, in any language. Derive from it and add <see cref="RoomTypeAttribute"/>;
/// set the service with <see cref="RulesSiloExtensions.AddRules"/>.
/// </summary>
/// <remarks>
/// <para>
/// The grain keeps everything GrainWire does: one operation at a time, commit then publish, storage, recovery. The
/// service only decides. Every hook and command becomes one call with the room's state, and the decision is applied
/// with the room's own methods, so nothing it sends goes out before the operation commits.
/// </para>
/// <para>
/// A decision is checked whole before anything changes. A call that fails, times out or brings back an invalid
/// decision throws <see cref="RulesServiceException"/>: the operation is undone, nothing is sent, and the state is as
/// it was. The default <see cref="RollbackMode.Copy"/> is the right mode for a rules room: the state is never changed
/// in place, so the copy is the same object and costs nothing.
/// </para>
/// <para>
/// Every command a member sends goes to the service, which decides who may send what, and answers a name it does not
/// have with the code <c>unknown-command</c>. A departure is recorded when the member leaves and delivered by a
/// deadline of the bridge, one per operation, until the service has answered it; an in-memory room with no member stays
/// until then. A departure keeps its place in the room meanwhile, so members and departures together are never more
/// than <see cref="RoomOptions.MaxMembers"/>. Snapshots are the views of the last decision that set them: the service
/// cannot be asked while a snapshot is built.
/// </para>
/// <para>
/// Event data and replies are passed to the room's serializer as raw JSON, so the room type needs a serializer built
/// on System.Text.Json, as the default <see cref="JsonRoomSerializer"/> is.
/// </para>
/// </remarks>
public abstract class RulesRoomGrain : RoomGrain<RulesRoomState>
{
    /// <summary>The bridge's own deadline, which delivers departures. Names that start with '$' are the bridge's.</summary>
    internal const string DeliverDepartures = RulesDecision.ReservedPrefix + "departures";

    // The reason given when a client's payload cannot be passed on to the service.
    private const string InvalidPayload = "The payload is not valid JSON.";

    // The reason given to a player who joins while the service has not been told yet that they left.
    private const string OwnDeparturePending = "Your departure from the room is still being delivered. Try again in a moment.";

    // The reason given to a player whose place is still taken by a departure.
    private const string FullUntilDelivered = "The room is full while a departure is still being delivered.";

    private readonly RulesClient _rules;
    private readonly ILogger _log;
    private readonly int _maxMembers;
    private bool _warnedOfState;

    /// <summary>
    /// Creates the room: finds its room type's rules service among the activation's services.
    /// </summary>
    /// <exception cref="InvalidOperationException">The room type has no <see cref="RulesSiloExtensions.AddRules"/>.</exception>
    protected RulesRoomGrain()
    {
        IServiceProvider services = ServiceProvider;
        RulesClients clients = services.GetService<RulesClients>() ?? throw RulesClients.NotRegistered(RoomType);
        _rules = clients.Get(RoomType);
        _log = services.GetRequiredService<ILoggerFactory>().CreateLogger(GetType());
        _maxMembers = (services.GetService<IOptionsMonitor<RoomOptions>>()?.Get(RoomType) ?? new RoomOptions()).MaxMembers;
    }

    /// <summary>Asks the service whether the room may be created. A rejection denies the creation with its reason.</summary>
    /// <inheritdoc />
    protected sealed override async Task<CreateResult> OnCreate(CreateContext context)
    {
        RulesInput input = new("create") { Player = context.Creator.Value, Data = context.Options.Raw };
        using RulesDecision? decision = await TryDecideAsync(input);
        if (decision is null)
        {
            return CreateResult.Deny(InvalidPayload);
        }

        if (decision.IsRejection)
        {
            return CreateResult.Deny(decision.RejectReason);
        }

        Apply(decision);
        return CreateResult.Allow();
    }

    /// <summary>
    /// Asks the service whether the player may join, and with which role. Refused without asking while the members and
    /// the departures not delivered yet fill the room: a service that accepts joins and fails departures would
    /// otherwise let the departures grow without end.
    /// </summary>
    /// <inheritdoc />
    protected sealed override async Task<JoinResult> OnJoin(JoinContext context)
    {
        if (State.Departures is { Length: > 0 } waiting)
        {
            // The service must hear that a player left before it hears that they are back: told the other way round,
            // it would take the player who has just joined for gone.
            foreach (RulesDeparture departure in waiting)
            {
                if (string.Equals(departure.Player, context.Player.Value, StringComparison.Ordinal))
                {
                    return JoinResult.Reject(OwnDeparturePending);
                }
            }

            // The player who joins is not a member yet, the creator neither. With no departure waiting, the room has
            // checked its members already.
            if (Members.Count + waiting.Length >= _maxMembers)
            {
                return JoinResult.Reject(FullUntilDelivered);
            }
        }

        RulesInput input = new("join") { Player = context.Player.Value, Data = context.Data.Raw, IsCreator = context.IsCreator };
        using RulesDecision? decision = await TryDecideAsync(input);
        if (decision is null)
        {
            return JoinResult.Reject(InvalidPayload);
        }

        if (decision.IsRejection)
        {
            return JoinResult.Reject(decision.RejectReason);
        }

        Apply(decision);
        return JoinResult.Accept(decision.Role);
    }

    /// <summary>Asks the service whether a member may come back. Their role is kept.</summary>
    /// <inheritdoc />
    protected sealed override async Task<JoinResult> OnRejoin(JoinContext context)
    {
        RulesInput input = new("rejoin") { Player = context.Player.Value, Role = RoleOf(context.Player), Data = context.Data.Raw };
        using RulesDecision? decision = await TryDecideAsync(input);
        if (decision is null)
        {
            return JoinResult.Reject(InvalidPayload);
        }

        if (decision.IsRejection)
        {
            return JoinResult.Reject(decision.RejectReason);
        }

        Apply(decision);
        return JoinResult.Accept();
    }

    /// <summary>
    /// Sends any command a member sends to the service. A rejection refuses it with its reason and code; the code
    /// <c>unknown-command</c> gives GrainWire's own unknown-command error. The decision's <c>reply</c> is what the
    /// sender gets back.
    /// </summary>
    /// <inheritdoc />
    protected sealed override async Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
    {
        RulesInput input = new("command") { Player = player.Value, Role = RoleOf(player), Name = name, Data = data.Raw };
        using RulesDecision? decision = await TryDecideAsync(input);
        if (decision is null)
        {
            Reject(InvalidPayload, "bad-payload");
        }

        if (decision.IsRejection)
        {
            if (decision.RejectCode == "unknown-command")
            {
                UnknownCommand(name);
            }

            Reject(decision.RejectReason, decision.RejectCode);
        }

        // A copy: the room serializes the reply after this method has returned, when the decision is disposed.
        RawJson? reply = decision.Reply.ValueKind == JsonValueKind.Undefined ? null : new RawJson(RulesDecision.Copy(decision.Reply));
        Apply(decision);
        return reply;
    }

    /// <summary>
    /// Records the departure and has a deadline of the bridge deliver it: GrainWire removes the member even when this
    /// hook fails, so a call from here that failed would lose the departure for good. This hook makes no call, and a
    /// deadline whose hook fails is tried again until it succeeds.
    /// </summary>
    /// <inheritdoc />
    protected sealed override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        RulesDeparture departure = new()
        {
            Player = player.Value,
            Reason = reason == LeaveReason.GraceExpired ? "grace-expired" : "removed",
        };
        Schedule(DeliverDepartures, Now);
        RulesRoomState state = State;
        State = state with { Departures = [.. state.Departures ?? [], departure] };
        return Task.CompletedTask;
    }

    /// <summary>
    /// True while departures wait: an in-memory room whose last member left stays until the service has been told, and
    /// ends with the operation that delivers the last departure.
    /// </summary>
    private protected sealed override bool HoldsEmptyRoom => State.Departures is { Length: > 0 };

    /// <summary>
    /// Tells the service a deadline it set is due, or delivers the oldest departure. A rejection changes nothing, and
    /// the deadline is not tried again.
    /// </summary>
    /// <inheritdoc />
    protected sealed override async Task OnDeadline(string name)
    {
        if (name == DeliverDepartures)
        {
            await DeliverDepartureAsync();
            return;
        }

        using RulesDecision decision = await DecideAsync(new RulesInput("deadline") { Name = name });
        if (!decision.IsRejection)
        {
            Apply(decision);
        }
    }

    /// <summary>
    /// The view the last decision that set views made for <paramref name="viewer"/>: their own, else the state when
    /// it is the public view, else the view of everyone else; none before a decision set views. With a
    /// <c>clockField</c>, that top-level field of the view is set to the time the snapshot is sent.
    /// </summary>
    /// <inheritdoc />
    protected sealed override object? GetSnapshot(PlayerId viewer)
    {
        RulesRoomState state = State;
        if (state.ViewOf(viewer.Value) is not { } view)
        {
            return null;
        }

        return new RawJson(state.ClockField is { } field ? RulesViews.WithClock(view, field, Now) : view);
    }

    /// <summary>The state and the views as JSON, and the departures not delivered yet.</summary>
    /// <inheritdoc />
    protected override object? GetInspectedState() => RulesInspection.Of(State);

    /// <summary>
    /// Sends one input to the service with the room's state.
    /// </summary>
    /// <param name="input">What happened.</param>
    /// <returns>The decision, checked whole and not applied. The caller disposes it once it has applied it.</returns>
    /// <exception cref="RulesServiceException">The service failed. Nothing was changed.</exception>
    /// <exception cref="RulesPayloadException">The client's payload in <paramref name="input"/> is not valid JSON.</exception>
    private protected async Task<RulesDecision> DecideAsync(RulesInput input)
    {
        RulesRoomState state = State;
        if (state.State is { } stored && stored.Length > _rules.Options.MaxStateBytes && !_warnedOfState)
        {
            _warnedOfState = true;
            _log.LogWarning(
                "The stored state of room {RoomType}/{Room} is {Bytes} bytes, over MaxStateBytes ({Max}). It is sent as it is; the service must answer with a smaller one.",
                RoomType, LogIds.Room(LogAddress), stored.Length, _rules.Options.MaxStateBytes);
        }

        // Awaited on the room's own scheduler: the decision is applied there.
        return await _rules.DecideAsync(new RulesRequest(
            RoomType, RoomId, Now, state.State, _rules.Options.SendMembers ? Members : null, input));
    }

    /// <summary>
    /// Applies a decision that is not a rejection: the effects first, into the outbox, and the state last, as one new
    /// object, so that an exception on the way (an event name that <c>Broadcast</c> refuses, say) leaves the state
    /// untouched.
    /// </summary>
    /// <param name="decision">The decision.</param>
    private protected void Apply(RulesDecision decision) => Apply(decision, State.Departures);

    private void Apply(RulesDecision decision, RulesDeparture[]? departures)
    {
        foreach (RulesEffect effect in decision.Effects)
        {
            ApplyEffect(effect);
        }

        RulesRoomState state = State;
        bool setsViews = decision.SetsViews;
        State = state with
        {
            State = RulesDecision.Copy(decision.State),
            Views = setsViews ? RulesViews.CopyOf(decision) : state.Views,
            StateIsPublicView = setsViews ? decision.StateIsPublicView : state.StateIsPublicView,
            ClockField = setsViews ? decision.ClockField : state.ClockField,
            Departures = departures,
        };
    }

    private void ApplyEffect(RulesEffect effect)
    {
        // Not null below: RulesDecision checked the fields each kind requires.
        switch (effect.Kind)
        {
            case RulesEffectKind.Broadcast:
                Broadcast(effect.Name!, Data(effect), effect.Except is { } except ? new PlayerId(except) : null, effect.Keep);
                break;
            case RulesEffectKind.SendTo:
                SendTo(new PlayerId(effect.Player!), effect.Name!, Data(effect), effect.Keep);
                break;
            case RulesEffectKind.SetRole:
                SetRole(new PlayerId(effect.Player!), effect.Role);
                break;
            case RulesEffectKind.Kick:
                Kick(new PlayerId(effect.Player!), effect.Reason);
                break;
            case RulesEffectKind.RemoveMember:
                RemoveMember(new PlayerId(effect.Player!));
                break;
            case RulesEffectKind.Schedule:
                Schedule(effect.Name!, effect.At);
                break;
            case RulesEffectKind.CancelSchedule:
                CancelSchedule(effect.Name!);
                break;
            case RulesEffectKind.Close:
                CloseRoom(effect.Reason);
                break;
        }
    }

    // Points into the decision: Broadcast and SendTo serialize it at once, before the decision is disposed.
    private static RawJson? Data(RulesEffect effect) => effect.Data.ValueKind == JsonValueKind.Undefined ? null : new RawJson(effect.Data);

    /// <summary>
    /// Delivers the oldest departure, removes it, and sets the deadline again when more wait: one call per operation,
    /// so a failure undoes only its own departure, and the room's turn is held for one call at most.
    /// </summary>
    private async Task DeliverDepartureAsync()
    {
        if (State.Departures is not [RulesDeparture oldest, ..] waiting)
        {
            return;
        }

        // No role: the member was removed when they left.
        using RulesDecision decision = await DecideAsync(new RulesInput("left") { Player = oldest.Player, Reason = oldest.Reason });

        // Only now that the service has answered: a call that fails, and is tried again, leaves the array as it is.
        RulesDeparture[]? remaining = waiting.Length == 1 ? null : waiting[1..];
        if (remaining is not null)
        {
            // A hook may set its own deadline again; that change comes after the removal of the one that fired.
            Schedule(DeliverDepartures, Now);
        }

        if (decision.IsRejection)
        {
            // The service has answered: the departure is delivered, and the rejection changes nothing else.
            State = State with { Departures = remaining };
            return;
        }

        Apply(decision, remaining);
    }

    private string? RoleOf(PlayerId player) => FindMember(player)?.Role;

    /// <summary>
    /// Sends one input and returns the decision, or null when the client's payload is not JSON and cannot be passed on.
    /// </summary>
    private async Task<RulesDecision?> TryDecideAsync(RulesInput input)
    {
        try
        {
            return await DecideAsync(input);
        }
        catch (RulesPayloadException)
        {
            return null;
        }
    }
}

/// <summary>
/// A <see cref="RulesRoomGrain"/> that also tells its rules service when a member goes online or starts reconnecting
/// (the input <c>presence</c>), for rules that react to it.
/// </summary>
/// <remarks>
/// A class of its own, not an option: GrainWire runs a room's presence hook, with a copy of the state and a save, only
/// for rooms that override it. Rooms whose rules do not need presence keep that fast path by deriving from
/// <see cref="RulesRoomGrain"/>.
/// </remarks>
public abstract class PresenceRulesRoomGrain : RulesRoomGrain
{
    /// <summary>Tells the service. A rejection changes nothing.</summary>
    /// <inheritdoc />
    protected sealed override async Task OnPresenceChanged(PlayerId player, PresenceStatus status)
    {
        RulesInput input = new("presence")
        {
            Player = player.Value,
            Role = FindMember(player)?.Role,
            Status = status == PresenceStatus.Online ? "online" : "reconnecting",
        };
        using RulesDecision decision = await DecideAsync(input);
        if (!decision.IsRejection)
        {
            Apply(decision);
        }
    }
}
