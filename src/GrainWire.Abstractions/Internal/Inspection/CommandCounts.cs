using System.Collections.Frozen;
using System.Diagnostics;

namespace GrainWire.Internal;

/// <summary>
/// What the rooms of one type on a silo did with each command: how many times it ran, how it ended and how long it took.
/// Rooms add to it in their own turns, several at once, and the silo's inspector reads it without a lock. It holds one
/// counter for each command the room class declares and one for every other name, so it does not grow with what clients
/// send. The counts never go down while the silo runs.
/// </summary>
internal sealed class CommandCounts
{
    private readonly FrozenDictionary<string, CommandCounter> _declared;
    private readonly CommandCounter _other = new(RoomMetrics.Other);

    /// <summary>Creates the counters of a room type, all at 0.</summary>
    /// <param name="roomType">The room type name.</param>
    /// <param name="commands">The names of the commands the room class declares a handler for.</param>
    public CommandCounts(string roomType, IEnumerable<string> commands)
    {
        ArgumentNullException.ThrowIfNull(roomType);
        ArgumentNullException.ThrowIfNull(commands);
        RoomType = roomType;
        _declared = commands.ToFrozenDictionary(static name => name, static name => new CommandCounter(name), StringComparer.Ordinal);
    }

    /// <summary>The room type name.</summary>
    public string RoomType { get; }

    /// <summary>
    /// The counter of a command: its own when the room class declares it, and otherwise the one all other names share,
    /// <see cref="RoomMetrics.Other"/>, because clients choose those.
    /// </summary>
    /// <param name="name">The name the command was sent with.</param>
    /// <returns>The counter.</returns>
    public CommandCounter Of(string name) => _declared.GetValueOrDefault(name, _other);

    /// <summary>The commands that ran at least once, in no order.</summary>
    /// <returns>A row for each, as it was when it was read.</returns>
    public IEnumerable<CommandCount> Read()
    {
        foreach (CommandCounter counter in _declared.Values.Append(_other))
        {
            CommandCount count = counter.Read(RoomType);
            if (count.Count > 0)
            {
                yield return count;
            }
        }
    }
}

/// <summary>The counts of one command of a room type on a silo. Any thread may add and read.</summary>
/// <param name="name">The command's name, or <see cref="RoomMetrics.Other"/>.</param>
internal sealed class CommandCounter(string name)
{
    private long _count;
    private long _rejections;
    private long _failures;
    private long _elapsed;

    /// <summary>The command's name, or <see cref="RoomMetrics.Other"/>.</summary>
    public string Name { get; } = name;

    /// <summary>Counts one run of the command.</summary>
    /// <param name="outcome">One of the <see cref="Outcomes"/>.</param>
    /// <param name="elapsed">How long it took, in ticks of <see cref="Stopwatch"/>.</param>
    public void Add(string outcome, long elapsed)
    {
        // The time first and the count last, so that a reader, who reads the count first, never finds a run without its time.
        Interlocked.Add(ref _elapsed, elapsed);
        if (outcome == Outcomes.Rejected)
        {
            Interlocked.Increment(ref _rejections);
        }
        else if (outcome == Outcomes.Error)
        {
            Interlocked.Increment(ref _failures);
        }

        Interlocked.Increment(ref _count);
    }

    /// <summary>
    /// Reads the counts. Each is read whole, and they may be a moment apart: a run that is being added can be in the
    /// others and not in the count yet.
    /// </summary>
    /// <param name="roomType">The room type name.</param>
    /// <returns>The counts now.</returns>
    public CommandCount Read(string roomType)
    {
        long count = Interlocked.Read(ref _count);
        return new CommandCount(roomType, Name, count, Interlocked.Read(ref _rejections), Interlocked.Read(ref _failures),
            Interlocked.Read(ref _elapsed) * 1_000.0 / Stopwatch.Frequency);
    }
}
