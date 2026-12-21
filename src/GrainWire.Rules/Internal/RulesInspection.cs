namespace GrainWire.Rules.Internal;

/// <summary>
/// What an operator sees of a rules room on the dashboard: the state and the views as JSON (not as base64, which is
/// how a serializer would show the arrays), and the departures not delivered yet.
/// </summary>
internal sealed class RulesInspection
{
    /// <summary>The state, or null before the service made one.</summary>
    public RawJson? State { get; init; }

    /// <summary>The views by player id, with <c>*</c> for everyone else; null before a decision set views.</summary>
    public Dictionary<string, RawJson>? Views { get; init; }

    /// <summary>Whether the state is the view of everyone without one of their own.</summary>
    public bool StateIsPublicView { get; init; }

    /// <summary>The field of a view set to the room's clock in a snapshot, or null.</summary>
    public string? ClockField { get; init; }

    /// <summary>The departures the service has not been told about yet, oldest first.</summary>
    public IReadOnlyList<PendingDeparture> PendingDepartures { get; init; } = [];

    /// <summary>Shows a room's state. The arrays are the stored ones, which are never changed in place.</summary>
    /// <param name="state">The room's state.</param>
    /// <returns>What the dashboard shows.</returns>
    public static RulesInspection Of(RulesRoomState state)
    {
        Dictionary<string, RawJson>? views = null;
        if (state.Views is { } stored)
        {
            views = new(stored.ByViewer.Count, StringComparer.Ordinal);
            foreach ((string viewer, byte[] view) in stored.ByViewer)
            {
                views[viewer] = new RawJson(view);
            }
        }

        return new RulesInspection
        {
            State = state.State is { } bytes ? new RawJson(bytes) : null,
            Views = views,
            StateIsPublicView = state.Views?.StateIsPublicView ?? false,
            ClockField = state.Views?.ClockField,
            PendingDepartures = state.Departures ?? [],
        };
    }
}
