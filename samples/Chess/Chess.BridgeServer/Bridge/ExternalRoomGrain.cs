using System.Text.Json.Nodes;
using GrainWire;

namespace ChessBridge.Server.Bridge;

/// <summary>
/// A room whose rules live in another process. The grain keeps everything GrainWire does (one command at a time,
/// commit then publish, saving, recovery); the rules service only decides, through <see cref="RulesClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every hook and command becomes one call to the rules service with the current state. The answer is applied
/// with the ordinary <see cref="RoomGrain{TState}"/> methods, so it is held back until the operation commits. If the
/// service fails or times out, the exception undoes the operation and nothing is sent.
/// </para>
/// <para>
/// Commands go through <see cref="OnCommand"/>, so the rules service decides which commands exist and who may send
/// them; the grain declares none. It answers an unknown name with a rejection coded <c>unknown-command</c>, which
/// the grain turns into GrainWire's own unknown-command error.
/// </para>
/// </remarks>
public abstract class ExternalRoomGrain(RulesClient rules) : RoomGrain<ExternalRoomState>
{
    /// <summary>The key of the view sent to players who have no view of their own.</summary>
    public const string EveryoneElse = "*";

    /// <summary>
    /// Deadline names starting with this belong to the bridge. A rules service may not schedule or cancel them.
    /// </summary>
    public const string ReservedDeadlinePrefix = "bridge.";

    private const string DeliverDepartures = ReservedDeadlinePrefix + "departures";

    /// <summary>
    /// True to send the whole roster (<c>members</c>) with every request. Off by default: it grows with every spectator,
    /// and the sender's role, which is what rules usually need, comes with each input anyway.
    /// </summary>
    protected virtual bool SendMembers => false;

    protected override async Task<object?> OnCommand(string name, PlayerId player, RoomPayload data)
    {
        RulesDecision decision = await DecideAsync(
            new RulesInput("command") { Name = name, Player = player.Value, Data = data.IsEmpty ? null : JsonNode.Parse(data.Raw.Span) },
            throwOnReject: false);
        if (decision.Reject is { } reject)
        {
            if (reject.Code == "unknown-command")
            {
                UnknownCommand(name);
            }

            Reject(reject.Reason, reject.Code);
        }

        return null;
    }

    protected override async Task<CreateResult> OnCreate(CreateContext context)
    {
        RulesDecision decision = await DecideAsync(
            new RulesInput("create") { Player = context.Creator.Value, Data = context.Options.As<JsonNode>() },
            throwOnReject: false);
        return decision.Reject is { } reject ? CreateResult.Deny(reject.Reason) : CreateResult.Allow();
    }

    protected override Task<JoinResult> OnJoin(JoinContext context) =>
        JoinAsync(new RulesInput("join") { Player = context.Player.Value, Data = context.Data.As<JsonNode>(), IsCreator = context.IsCreator });

    protected override Task<JoinResult> OnRejoin(JoinContext context) =>
        JoinAsync(new RulesInput("rejoin") { Player = context.Player.Value, Data = context.Data.As<JsonNode>() });

    /// <summary>
    /// Records the departure and hands it to the rules service through a deadline, not with a call from this hook.
    /// </summary>
    /// <remarks>
    /// GrainWire removes the member even when <see cref="RoomGrain{TState}.OnPlayerLeft"/> fails, so a call from here
    /// that timed out would be lost for good: the rules would never hear that the player left (in chess, their seat
    /// would stay taken and the game would never end). This hook cannot fail, since it makes no call. The deadline
    /// it sets is due at once, and GrainWire retries a deadline whose hook fails until it succeeds.
    /// </remarks>
    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        State.PendingDepartures.Add(new PendingDeparture(player.Value, reason == LeaveReason.GraceExpired ? "grace-expired" : "removed"));
        Schedule(DeliverDepartures, Now);
        return Task.CompletedTask;
    }

    protected override async Task OnDeadline(string name)
    {
        if (name != DeliverDepartures)
        {
            await DecideAsync(new RulesInput("deadline") { Name = name });
            return;
        }

        // All or nothing: if one call fails, the deadline's rollback undoes the decisions already applied, and the
        // retry sends every departure again. The rules are a pure function of the state, so that is safe.
        foreach (PendingDeparture departure in State.PendingDepartures.ToList())
        {
            await DecideAsync(new RulesInput("left") { Player = departure.Player, Reason = departure.Reason });
        }

        State.PendingDepartures.Clear();
    }

    /// <summary>
    /// Sends the view the rules service made for this viewer, or else the one for everyone else: the state itself when
    /// the service said so, otherwise the <see cref="EveryoneElse"/> view. <see cref="GetSnapshot"/> cannot call the
    /// service, so views come with each decision. A top-level <c>serverNow</c> field, if the view has one, is set to
    /// the time the snapshot is sent, so clients can correct their clocks.
    /// </summary>
    protected override object? GetSnapshot(PlayerId viewer)
    {
        string? json = State.Views.TryGetValue(viewer.Value, out string? own) ? own
            : State.StateIsPublicView ? State.Game
            : State.Views.GetValueOrDefault(EveryoneElse);
        if (json is null)
        {
            return null;
        }

        JsonNode? view = JsonNode.Parse(json);
        if (view is JsonObject obj && obj.ContainsKey("serverNow"))
        {
            obj["serverNow"] = Now;
        }

        return view;
    }

    private async Task<JoinResult> JoinAsync(RulesInput input)
    {
        RulesDecision decision = await DecideAsync(input, throwOnReject: false);
        return decision.Reject is { } reject ? JoinResult.Reject(reject.Reason) : JoinResult.Accept(decision.Role);
    }

    /// <summary>
    /// Sends one input to the rules service with the current state, and applies the decision unless it is a rejection.
    /// </summary>
    /// <param name="input">What happened. The sender's role is filled in here.</param>
    /// <param name="throwOnReject">True to end the operation with <see cref="RoomGrain{TState}.Reject"/> on a rejection.</param>
    /// <returns>The decision, applied unless it is a rejection.</returns>
    /// <exception cref="RulesServiceException">The service failed or sent an invalid decision. Nothing was changed.</exception>
    private protected async Task<RulesDecision> DecideAsync(RulesInput input, bool throwOnReject = true)
    {
        RulesDecision decision = await rules.DecideAsync(new RulesRequest(
            RoomType,
            RoomId,
            Now,
            State.Game is null ? null : JsonNode.Parse(State.Game),
            SendMembers ? Members.Select(m => new RulesMember(m.Player.Value, m.Role, Presence(m.Presence))).ToList() : null,
            input with { Role = input.Player is null ? null : FindMember(new PlayerId(input.Player))?.Role }));

        if (decision.Reject is { } reject)
        {
            if (throwOnReject)
            {
                Reject(reject.Reason, reject.Code);
            }

            return decision;
        }

        // Checked before anything changes. A decision with no state would be stored as "no game", and the next
        // request would then ask the rules to start a new one: a malformed answer must not silently reset the room.
        if (decision.State is null)
        {
            throw new RulesServiceException("The rules service sent a decision with no state.");
        }

        Apply(decision.State, decision);
        return decision;
    }

    private void Apply(JsonNode state, RulesDecision decision)
    {
        State.Game = state.ToJsonString();

        // Neither field: keep the views of the previous decision.
        if (decision.Views is not null || decision.StateIsPublicView is not null)
        {
            State.StateIsPublicView = decision.StateIsPublicView == true;
            State.Views = (decision.Views ?? [])
                .Where(v => v.Value is not null && !(State.StateIsPublicView && v.Key == EveryoneElse))
                // Not null: filtered out just above.
                .ToDictionary(v => v.Key, v => v.Value!.ToJsonString());
        }

        foreach (RulesEffect effect in decision.Effects ?? [])
        {
            switch (effect.Kind)
            {
                case "broadcast":
                    Broadcast(Required(effect.Name, effect), effect.Data, effect.Except is null ? null : new PlayerId(effect.Except));
                    break;
                case "sendTo":
                    SendTo(new PlayerId(Required(effect.Player, effect)), Required(effect.Name, effect), effect.Data);
                    break;
                case "setRole":
                    SetRole(new PlayerId(Required(effect.Player, effect)), effect.Role);
                    break;
                case "kick":
                    Kick(new PlayerId(Required(effect.Player, effect)), effect.Reason);
                    break;
                case "removeMember":
                    RemoveMember(new PlayerId(Required(effect.Player, effect)));
                    break;
                case "schedule":
                    Schedule(RulesDeadline(effect), effect.At ?? throw Invalid(effect));
                    break;
                case "cancelSchedule":
                    CancelSchedule(RulesDeadline(effect));
                    break;
                case "close":
                    CloseRoom(effect.Reason);
                    break;
                default:
                    // Throwing undoes the whole operation: better than applying half of a decision.
                    throw Invalid(effect);
            }
        }
    }

    private static string Required(string? value, RulesEffect effect) => value ?? throw Invalid(effect);

    private static string RulesDeadline(RulesEffect effect)
    {
        string name = Required(effect.Name, effect);
        return name.StartsWith(ReservedDeadlinePrefix, StringComparison.Ordinal) ? throw Invalid(effect) : name;
    }

    private static RulesServiceException Invalid(RulesEffect effect) =>
        new($"The rules service sent an invalid effect: {effect}");

    private static string Presence(PresenceStatus status) => status switch
    {
        PresenceStatus.Online => "online",
        PresenceStatus.Reconnecting => "reconnecting",
        _ => "left",
    };
}

/// <summary>
/// An <see cref="ExternalRoomGrain"/> that also sends presence changes (<c>online</c>, <c>reconnecting</c>) to the
/// rules service, for games that react to them.
/// </summary>
/// <remarks>
/// A separate class, not a switch: GrainWire runs <see cref="RoomGrain{TState}.OnPresenceChanged"/> only for rooms
/// that override it, and running it means a state copy and a save on every connect and disconnect. Rooms that do
/// not need presence keep that fast path by deriving from <see cref="ExternalRoomGrain"/> instead.
/// </remarks>
public abstract class PresenceForwardingRoomGrain(RulesClient rules) : ExternalRoomGrain(rules)
{
    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status) =>
        DecideAsync(new RulesInput("presence")
        {
            Player = player.Value,
            Status = status == PresenceStatus.Online ? "online" : "reconnecting",
        });
}

/// <summary>
/// What the grain stores for an external room: the rules service's state and views, kept as JSON text.
/// </summary>
[GenerateSerializer]
public sealed class ExternalRoomState
{
    /// <summary>The state the rules service returned last, or null before the room was created.</summary>
    [Id(0)] public string? Game { get; set; }

    /// <summary>The snapshot views, keyed by player id, with <see cref="ExternalRoomGrain.EveryoneElse"/> for everyone else.</summary>
    [Id(1)] public Dictionary<string, string> Views { get; set; } = [];

    /// <summary>True when players without a view of their own get <see cref="Game"/> itself, stored only once.</summary>
    [Id(3)] public bool StateIsPublicView { get; set; }

    /// <summary>Players who left and whom the rules service has not been told about yet, oldest first.</summary>
    [Id(2)] public List<PendingDeparture> PendingDepartures { get; set; } = [];
}

/// <summary>
/// A departure waiting to be sent to the rules service as a <c>left</c> input.
/// </summary>
/// <param name="Player">The player who left.</param>
/// <param name="Reason"><c>grace-expired</c> or <c>removed</c>.</param>
[GenerateSerializer, Immutable]
public sealed record PendingDeparture([property: Id(0)] string Player, [property: Id(1)] string Reason);
