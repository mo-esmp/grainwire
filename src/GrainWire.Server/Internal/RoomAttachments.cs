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
    /// <para>
    /// A connection is not put in the room when a newer one with its client id is already there. That is a join
    /// the older connection had under way when it was replaced, finishing after the replacement's own join. Were it
    /// to take the entry, the older connection's clean-up would then remove it, and the replacement would be in
    /// its own list and not in the table: joined, as far as it knows, with no events and no lease. The room
    /// decides the same way, by generation.
    /// </para>
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="joining">
    /// True when the room has not answered the connection's join yet. The connection is put in the room all the
    /// same, so that nothing the room sends it from its join on finds it missing; what the room sends is held
    /// (<see cref="GatewayConnection.ReserveHeld"/>) until the join has ended. The caller ends the join, and takes the
    /// connection out again if the room refuses it.
    /// </param>
    /// <returns>
    /// False when the table was retired, and nothing changed; the caller gets the room's new table from the
    /// directory and adds there. True when the table is in use, also when a newer connection kept its place and
    /// nothing changed.
    /// </returns>
    public bool TryAdd(GatewayConnection connection, bool joining = false)
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            if (Connections.TryGetValue(connection.ClientId, out GatewayConnection? listed) && listed.Generation > connection.Generation)
            {
                return true;
            }

            if (joining)
            {
                // Before the connection is in the table: delivery, which reads the table without a lock, then
                // never finds the connection without finding its join.
                connection.BeginJoin(this);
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
