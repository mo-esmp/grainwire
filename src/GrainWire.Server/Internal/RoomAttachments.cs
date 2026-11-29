using System.Collections.Concurrent;

namespace GrainWire.Server.Internal;

/// <summary>
/// The connections this gateway holds in one room, by client id. Delivery reads it without a lock; a connection's
/// own list of rooms points at these objects, so a room's key exists once however many connections are in it.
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
    /// The connections, by client id. One lock and a small table to start with: most rooms hold a few connections of
    /// one gateway, and the default is sized for many writers. Reads take no lock at any size.
    /// </summary>
    public ConcurrentDictionary<string, GatewayConnection> Connections { get; } = new(concurrencyLevel: 1, capacity: 2, StringComparer.Ordinal);

    /// <summary>Adds a connection, in place of an older one with the same client id.</summary>
    /// <returns>False when the table was retired; the caller gets the room's new table from the directory and adds there.</returns>
    public bool TryAdd(GatewayConnection connection)
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            Connections[connection.ClientId] = connection;
            return true;
        }
    }

    /// <summary>Removes a connection, unless a newer one with its client id has taken its place.</summary>
    public void Remove(GatewayConnection connection) =>
        Connections.TryRemove(new KeyValuePair<string, GatewayConnection>(connection.ClientId, connection));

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
