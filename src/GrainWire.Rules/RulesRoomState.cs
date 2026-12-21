using GrainWire.Rules.Internal;

namespace GrainWire.Rules;

/// <summary>
/// What a <see cref="RulesRoomGrain"/> stores: the state and the views its rules service decided last, as UTF-8 JSON,
/// and the departures the service has not been told about yet. Public because it is the room's state type; what it
/// holds is the bridge's own.
/// </summary>
/// <remarks>
/// Each member is replaced whole, never changed in place, and is marked <see cref="ImmutableAttribute"/>: the copy
/// the room makes before every operation (<see cref="RollbackMode.Copy"/>) shares the arrays instead of copying them.
/// </remarks>
[GenerateSerializer]
public sealed class RulesRoomState
{
    /// <summary>The state the service returned last (UTF-8 JSON), or null before it has made one.</summary>
    [Id(0), Immutable]
    internal byte[]? State { get; set; }

    /// <summary>The views of the last decision that set them, or null before one did.</summary>
    [Id(1), Immutable]
    internal RulesViews? Views { get; set; }

    /// <summary>Players who left and whom the service has not been told about yet, oldest first; null for none.</summary>
    [Id(2), Immutable]
    internal PendingDeparture[]? Departures { get; set; }
}
