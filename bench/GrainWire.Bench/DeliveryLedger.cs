using System.Globalization;

namespace GrainWire.Bench;

/// <summary>
/// Tells the events one client has received apart. A room numbers every event of a player's stream, counting up within
/// an epoch, so an event whose room, epoch and number this client has had before is the same event again: a copy that
/// QoS 1 sent twice, not a second delivery. Not thread-safe: MQTTnet hands one client its messages one at a time.
/// </summary>
/// <remarks>
/// Events arrive in order almost always, so a stream is kept as the number everything has arrived up to, with a set
/// only for the numbers that came early or late.
/// </remarks>
public sealed class DeliveryLedger
{
    private readonly Dictionary<(string Room, string? Epoch), Stream> _streams = [];

    /// <summary>Notes an event. False when this client has received the same event before.</summary>
    public bool Observe(string room, string? epoch, long seq)
    {
        ArgumentNullException.ThrowIfNull(room);
        if (!_streams.TryGetValue((room, epoch), out Stream? stream))
        {
            _streams[(room, epoch)] = new Stream { First = seq, Through = seq };
            return true;
        }

        if (seq == stream.Through + 1)
        {
            stream.Through = seq;
            while (stream.Apart is not null && stream.Apart.Remove(stream.Through + 1))
            {
                stream.Through++;
            }

            return true;
        }

        if (seq >= stream.First && seq <= stream.Through)
        {
            return false;
        }

        // Ahead of what has arrived in order, or before the first event this client saw.
        return (stream.Apart ??= []).Add(seq);
    }

    private sealed class Stream
    {
        public long First;
        public long Through;
        public HashSet<long>? Apart;
    }
}

/// <summary>What the recipients of a workload received, each compared with what it should have received.</summary>
/// <param name="Expected">Deliveries that should have been made, over all recipients.</param>
/// <param name="Distinct">Different events that arrived, over all recipients.</param>
/// <param name="Missing">Events that a recipient should have had and did not, summed over the recipients.</param>
/// <param name="Duplicates">Copies of an event that its recipient already had.</param>
/// <param name="Unexpected">
/// Events a recipient had beyond those expected of it: the event of a command that was delivered although its sender
/// never had an answer.
/// </param>
public readonly record struct DeliveryTally(long Expected, long Distinct, long Missing, long Duplicates, long Unexpected)
{
    /// <summary>
    /// Adds the recipients up one by one, so that what one recipient has too much of never makes up for what another
    /// lacks.
    /// </summary>
    public static DeliveryTally Of(IEnumerable<(long Expected, long Distinct, long Duplicates)> recipients)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        long expected = 0, distinct = 0, missing = 0, duplicates = 0, unexpected = 0;
        foreach ((long Expected, long Distinct, long Duplicates) recipient in recipients)
        {
            expected += recipient.Expected;
            distinct += recipient.Distinct;
            duplicates += recipient.Duplicates;
            missing += Math.Max(0, recipient.Expected - recipient.Distinct);
            unexpected += Math.Max(0, recipient.Distinct - recipient.Expected);
        }

        return new DeliveryTally(expected, distinct, missing, duplicates, unexpected);
    }

    /// <summary>The tally in words, for a report line.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Distinct - Unexpected:N0} of {Expected:N0} deliveries arrived, {Missing:N0} missing, {Duplicates:N0} duplicates")
        + (Unexpected > 0 ? string.Create(CultureInfo.InvariantCulture, $", {Unexpected:N0} not expected") : "");
}
