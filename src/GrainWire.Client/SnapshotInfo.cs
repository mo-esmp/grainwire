namespace GrainWire.Client;

/// <summary>What a snapshot says besides the view: who is in the room, and this player's own membership.</summary>
/// <param name="Members">The members of the room.</param>
/// <param name="You">This player's own membership.</param>
/// <param name="HistoryGap">
/// True when events the room keeps may have been missed and were not replayed before this snapshot: more were missed
/// than one catch-up carries, or the room no longer keeps them. <see cref="Room.GetHistoryAsync"/> pages back to
/// the ones that are still kept.
/// </param>
public sealed record SnapshotInfo(IReadOnlyList<Member> Members, Member You, bool HistoryGap = false);
