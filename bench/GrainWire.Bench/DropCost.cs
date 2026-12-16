namespace GrainWire.Bench;

/// <summary>What one run of a <c>drops</c> pair measured over its window, from the start of the commands to their declared end.</summary>
/// <param name="Drops">The drops made; 0 in the control.</param>
/// <param name="Calls">Calls to rooms the silo received.</param>
/// <param name="Presence">"$presence" events the clients received, copies not counted.</param>
/// <param name="Snapshots">Snapshots the clients received.</param>
/// <param name="SnapshotBytes">Their bytes on the wire.</param>
/// <param name="CaughtUp">Kept events that reached a client in a snapshot's catch-up.</param>
/// <param name="Lost">Kept events that never reached a member they were sent to, live or caught up.</param>
/// <param name="Silo">What the silo process used.</param>
/// <param name="Gateways">What the two gateway processes used together.</param>
public readonly record struct PairReading(
    int Drops,
    GrainCalls Calls,
    long Presence,
    long Snapshots,
    long SnapshotBytes,
    long CaughtUp,
    long Lost,
    ProcessCounters Silo,
    ProcessCounters Gateways);

/// <summary>What a drop costs: the difference between a run with drops and its control, divided by the drops.</summary>
public static class DropCost
{
    /// <summary>The room methods reported one by one; the rest are in the total.</summary>
    public static readonly string[] Methods = ["Join", "Detach", "Sync", "Renew", "Command"];

    /// <summary>
    /// The per-drop figures of a pair. Grain calls and presence events are also given per room a dropped player left
    /// (<paramref name="roomsPerPlayer"/>). Empty when the run made no drop.
    /// </summary>
    public static IReadOnlyList<Figure> PerDrop(PairReading withDrops, PairReading control, int roomsPerPlayer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(roomsPerPlayer, 1);
        if (withDrops.Drops == 0)
        {
            return [];
        }

        double drops = withDrops.Drops;
        GrainCalls calls = withDrops.Calls - control.Calls;
        ProcessCounters silo = withDrops.Silo - control.Silo;
        ProcessCounters gateways = withDrops.Gateways - control.Gateways;
        double presence = (withDrops.Presence - control.Presence) / drops;
        List<Figure> figures = [];
        foreach (string method in Methods)
        {
            figures.Add(new Figure($"{method} per drop", calls[method] / drops, "F2"));
        }

        figures.Add(new Figure("Grain calls per drop", calls.Total / drops, "F2"));
        figures.Add(new Figure("Join per room left", calls["Join"] / drops / roomsPerPlayer, "F2"));
        figures.Add(new Figure("Detach per room left", calls["Detach"] / drops / roomsPerPlayer, "F2"));
        figures.Add(new Figure("Grain calls per room left", calls.Total / drops / roomsPerPlayer, "F2"));
        figures.Add(new Figure("Presence events per drop", presence, "F1"));
        figures.Add(new Figure("Presence events per room left", presence / roomsPerPlayer, "F1"));
        figures.Add(new Figure("Snapshots per drop", (withDrops.Snapshots - control.Snapshots) / drops, "F2"));
        figures.Add(new Figure("Snapshot KB per drop", (withDrops.SnapshotBytes - control.SnapshotBytes) / 1024.0 / drops, "F1"));
        figures.Add(new Figure("Caught-up events per drop", (withDrops.CaughtUp - control.CaughtUp) / drops, "F1"));
        figures.Add(new Figure("Lost events per drop", (withDrops.Lost - control.Lost) / drops, "F1"));
        figures.Add(new Figure("Silo CPU per drop (ms)", silo.CpuMs / drops, "F2"));
        figures.Add(new Figure("Gateways CPU per drop (ms)", gateways.CpuMs / drops, "F2"));
        figures.Add(new Figure("Silo KB allocated per drop", silo.AllocatedBytes / 1024.0 / drops, "F0"));
        figures.Add(new Figure("Gateways KB allocated per drop", gateways.AllocatedBytes / 1024.0 / drops, "F0"));
        return figures;
    }

    /// <summary>
    /// Kept events owed and never received, counted per member of each room: a room where a member got more than was
    /// counted as owed (a command that committed although its reply was lost at a drop) does not make up for another.
    /// </summary>
    public static long Lost(IEnumerable<(long Owed, long Received)> perMemberOfRoom) =>
        perMemberOfRoom.Sum(member => Math.Max(0, member.Owed - member.Received));

    /// <summary>
    /// How much a figure of the controls varies from one control run to the next (its maximum less its minimum),
    /// divided by the drops: a per-drop cost below it is noise, not a cost. 0 with fewer than two controls or no drops.
    /// </summary>
    public static double NoisePerDrop(IReadOnlyList<double> controls, double drops) =>
        controls.Count < 2 || drops <= 0 ? 0 : (controls.Max() - controls.Min()) / drops;
}
