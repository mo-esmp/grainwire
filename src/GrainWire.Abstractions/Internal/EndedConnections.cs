using GrainWire.Protocol;

namespace GrainWire.Internal;

/// <summary>
/// The connections a room was told have ended, or has put out itself, a short while ago. A lease renewal lists the
/// connections its gateway held when it was made, and can reach the room after the end of one of them: without this, the
/// room would take that connection for one it does not know yet and attach it, and nobody would ever detach it.
/// <para>
/// Bounded in time and number. A connection is forgotten after <see cref="Lifetime"/>, and the oldest one is forgotten
/// when there are more than <see cref="MaxEntries"/>. A renewal that comes later than that attaches the connection,
/// as if the room had never heard of it.
/// </para>
/// </summary>
internal sealed class EndedConnections
{
    /// <summary>How many ends are remembered: those of a room of the largest size GrainWire is meant for, all at once.</summary>
    public const int MaxEntries = 1024;

    /// <summary>
    /// How long an end is remembered. Longer than a renewal can be on its way: Orleans drops a call that has not
    /// been run within its response timeout, 30 s unless the host changes it.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    // The newest generation that ended, by client id, and every end in the order it was added. An end in the queue that
    // the table no longer holds was replaced or forgotten; it leaves the queue in its turn.
    private readonly Dictionary<string, End> _byClient = new(StringComparer.Ordinal);
    private readonly Queue<(string ClientId, End End)> _oldestFirst = new();

    /// <summary>Remembers that a connection ended. The end of an older generation than one remembered changes nothing.</summary>
    public void Add(ConnectionId connection, DateTimeOffset now)
    {
        DropExpired(now);
        if (_byClient.TryGetValue(connection.ClientId, out End known) && known.Generation > connection.Generation)
        {
            return;
        }

        if (_oldestFirst.Count >= MaxEntries)
        {
            DropOldest();
        }

        End end = new(connection.Generation, now);
        _byClient[connection.ClientId] = end;
        _oldestFirst.Enqueue((connection.ClientId, end));
    }

    /// <summary>
    /// True when the connection, or a newer one of the same client id, ended within <see cref="Lifetime"/>: a newer one
    /// had taken its place, so it is gone too.
    /// </summary>
    public bool Contains(ConnectionId connection, DateTimeOffset now) =>
        _byClient.TryGetValue(connection.ClientId, out End end) && connection.Generation <= end.Generation && !IsExpired(end, now);

    /// <summary>Forgets the end of a client id's connection, because the client is attached again.</summary>
    public void Forget(string clientId) => _byClient.Remove(clientId);

    /// <summary>Forgets the ends older than <see cref="Lifetime"/>.</summary>
    /// <returns>True when none is left.</returns>
    public bool DropExpired(DateTimeOffset now)
    {
        while (_oldestFirst.TryPeek(out (string ClientId, End End) oldest) && IsExpired(oldest.End, now))
        {
            DropOldest();
        }

        return _oldestFirst.Count == 0;
    }

    private void DropOldest()
    {
        (string clientId, End end) = _oldestFirst.Dequeue();
        if (_byClient.TryGetValue(clientId, out End current) && current == end)
        {
            _byClient.Remove(clientId);
        }
    }

    private static bool IsExpired(End end, DateTimeOffset now) => now - end.At > Lifetime;

    private readonly record struct End(long Generation, DateTimeOffset At);
}
