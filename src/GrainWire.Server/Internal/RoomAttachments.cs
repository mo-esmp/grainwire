using System.Collections.Concurrent;

namespace GrainWire.Server.Internal;

/// <summary>
/// The connections this gateway holds in one room, by client id. Delivery reads it without a lock; a connection's
/// own list of rooms points at these objects, so a room's key exists once however many connections are in it.
/// <para>
/// A connection's membership is in two places: this table, and the connection's list. <see cref="TryAdd"/> and
/// <see cref="Remove"/> change both in one step under this table's lock, so the two never disagree: a join and a
/// drop of the same connection at the same moment end with the connection in both or in neither. The table's lock
/// is always taken before the connection's, never the other way round.
/// </para>
/// </summary>
/// <param name="key">The room's address as <c>type/id</c>.</param>
/// <param name="address">The room's address.</param>
internal sealed class RoomAttachments(string key, RoomAddress address)
{
    private readonly Lock _gate = new();
    private bool _retired;

    public string Key { get; } = key;

    public RoomAddress Address { get; } = address;

    /// <summary>
    /// The connections, by client id; change it only through <see cref="TryAdd"/> and <see cref="Remove"/>. One lock
    /// and a small table to start with: most rooms hold a few connections of one gateway, and the default is sized
    /// for many writers. Reads take no lock at any size.
    /// </summary>
    public ConcurrentDictionary<string, GatewayConnection> Connections { get; } = new(concurrencyLevel: 1, capacity: 2, StringComparer.Ordinal);

    /// <summary>
    /// Puts a connection in the room: in this table, in place of an older connection with the same client id, and
    /// in the connection's own list.
    /// </summary>
    /// <returns>
    /// False when the table was retired, and nothing changed; the caller gets the room's new table from the
    /// directory and adds there.
    /// </returns>
    public bool TryAdd(GatewayConnection connection)
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            Connections[connection.ClientId] = connection;
            connection.AddRoom(this);
            return true;
        }
    }

    /// <summary>
    /// Takes a connection out of the room: out of its own list, and out of this table unless a newer connection
    /// with its client id has taken its place there.
    /// </summary>
    public void Remove(GatewayConnection connection)
    {
        lock (_gate)
        {
            connection.RemoveRoom(this);
            Connections.TryRemove(new KeyValuePair<string, GatewayConnection>(connection.ClientId, connection));
        }
    }

    /// <summary>
    /// Retires the table if it is empty, so that it can leave the directory: nothing is added to it afterwards.
    /// Checking and retiring are one step, so a connection that joins at that moment is not left in a table nobody reads.
    /// </summary>
    /// <returns>True when the table is retired, now or earlier.</returns>
    public bool TryRetire()
    {
        lock (_gate)
        {
            if (_retired)
            {
                return true;
            }

            if (!Connections.IsEmpty)
            {
                return false;
            }

            _retired = true;
            return true;
        }
    }
}
