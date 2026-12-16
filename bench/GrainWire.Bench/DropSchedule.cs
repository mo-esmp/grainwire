namespace GrainWire.Bench;

/// <summary>When a player drops, counted from the start of the commands.</summary>
public readonly record struct PlannedDrop(int Player, TimeSpan At);

/// <summary>Plans the drops of a <c>drops</c> run.</summary>
public static class DropSchedule
{
    /// <summary>
    /// <paramref name="drops"/> different players, each dropping once at a time spread uniformly between
    /// <paramref name="start"/> and <paramref name="end"/>, in time order. The same arguments give the same plan, so
    /// that a control run can send its marked commands at the moments the run with drops did.
    /// </summary>
    public static IReadOnlyList<PlannedDrop> Plan(int players, int drops, TimeSpan start, TimeSpan end, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(drops);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(drops, players);
        Random random = new(seed);
        int[] chosen = [.. Enumerable.Range(0, players)];
        random.Shuffle(chosen);
        double span = (end - start).TotalMilliseconds;
        return
        [
            .. chosen.Take(drops)
                .Select(player => new PlannedDrop(player, start + TimeSpan.FromMilliseconds(random.NextDouble() * span)))
                .OrderBy(drop => drop.At),
        ];
    }
}
