namespace GrainWire.Client.Protocol;

/// <summary>Replace the local state with this snapshot, after giving the app the kept events it missed.</summary>
/// <param name="Snapshot">The snapshot.</param>
public sealed record SnapshotAction(SnapshotEnvelope Snapshot) : OrderingAction
{
    /// <summary>
    /// The kept events of the snapshot's catch-up that the app has not been given, oldest first. They come before the
    /// snapshot.
    /// </summary>
    public IReadOnlyList<HistoryEvent> Replayed { get; init; } = [];

    /// <summary>True when kept events may have been missed that are not in <see cref="Replayed"/>.</summary>
    public bool HistoryGap { get; init; }

    /// <summary>
    /// The client's place in the room's history before this snapshot. A caller that cannot give the app the snapshot
    /// and its replayed events passes it, plus one, to <see cref="OrderingEngine.HistoryNotGiven"/>.
    /// </summary>
    public long Place { get; init; }
}
