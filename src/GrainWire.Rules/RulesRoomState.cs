namespace GrainWire.Rules;

/// <summary>
/// What a <see cref="RulesRoomGrain"/> stores: the state and the views its rules service decided last, as UTF-8 JSON,
/// and the departures the service has not been told about yet. It is the bridge's own stored data. It is public
/// because it is the room's state type, and its properties are public so that any storage serializer can write and
/// read them; an app does not need them, and must not change them.
/// </summary>
/// <remarks>
/// Never changed in place, arrays and dictionary included: every change makes a new object. That is what
/// <see cref="ImmutableAttribute"/> promises, and why the copy the room makes before every operation
/// (<see cref="RollbackMode.Copy"/>) is the same object and costs nothing.
/// </remarks>
[GenerateSerializer, Immutable]
public sealed record RulesRoomState
{
    /// <summary>The state the service returned last (UTF-8 JSON), or null before it has made one.</summary>
    [Id(0)]
    public byte[]? State { get; init; }

    /// <summary>
    /// The views of the last decision that set them, one for each player id, with <c>*</c> for everyone without one of
    /// their own; null before a decision set views. An array and not a dictionary, so that a player id is never a
    /// property name in JSON storage: Orleans' JSON storage serializer reads names such as <c>$type</c> and
    /// <c>$id</c> as its own, and a record with such a name could not be read back.
    /// </summary>
    [Id(1)]
    public RulesView[]? Views { get; init; }

    /// <summary>True: a player without a view of their own sees <see cref="State"/> itself.</summary>
    [Id(2)]
    public bool StateIsPublicView { get; init; }

    /// <summary>The top-level field of a view that is set to the room's clock when a snapshot is sent, or null.</summary>
    [Id(3)]
    public string? ClockField { get; init; }

    /// <summary>Players who left and whom the service has not been told about yet, oldest first; null for none.</summary>
    [Id(4)]
    public RulesDeparture[]? Departures { get; init; }
}

/// <summary>
/// What one player sees in a snapshot: part of <see cref="RulesRoomState"/>, the bridge's own stored data.
/// </summary>
[GenerateSerializer, Immutable]
public sealed record RulesView
{
    /// <summary>The id of the player, or <c>*</c> for everyone without a view of their own.</summary>
    [Id(0)]
    public required string Player { get; init; }

    /// <summary>The view (UTF-8 JSON).</summary>
    [Id(1)]
    public required byte[] Json { get; init; }
}

/// <summary>
/// A departure waiting to be sent to the rules service as a <c>left</c> input: part of <see cref="RulesRoomState"/>,
/// the bridge's own stored data.
/// </summary>
[GenerateSerializer, Immutable]
public sealed record RulesDeparture
{
    /// <summary>The id of the player who left.</summary>
    [Id(0)]
    public required string Player { get; init; }

    /// <summary>Why they left: <c>grace-expired</c> or <c>removed</c>.</summary>
    [Id(1)]
    public required string Reason { get; init; }
}
