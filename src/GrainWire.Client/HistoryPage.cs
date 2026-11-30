namespace GrainWire.Client;

/// <summary>A page of the events a room keeps.</summary>
/// <param name="Events">The events sent to this player, oldest first.</param>
/// <param name="More">True when older kept events may still be read with another call.</param>
public sealed record HistoryPage(IReadOnlyList<HistoryEvent> Events, bool More);
