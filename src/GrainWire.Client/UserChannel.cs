using System.Text.Json;

namespace GrainWire.Client;

/// <summary>
/// This user's channel: notices the server sends the user outside any room (<c>IRoomCommands.SendToUserAsync</c> on
/// the server), such as an invite or a message in a chat the user does not have open. Every connection of the user
/// that has the channel open gets them, in order, each once. Get it from <see cref="GrainWireClient.User"/> or
/// <see cref="GrainWireClientOptions.OnUserChannel"/>; there is nothing to join or leave.
/// </summary>
/// <remarks>
/// <para>
/// The client joins the channel as part of every connection to a server that offers it: <c>ConnectAsync</c> completes
/// once it is joined. Every join catches up: a new client gets the notices the server still keeps for the user, and a
/// client that comes back gets those kept since it left, marked as replayed (<see cref="EventMeta.Replayed"/>), before
/// newer ones. One catch-up carries at most 100 notices; <see cref="SnapshotInfo.HistoryGap"/> then says so, and
/// <see cref="GetHistoryAsync"/> reads older ones. Handlers added in <see cref="GrainWireClientOptions.OnUserChannel"/>
/// see the catch-up of the first join; handlers added later see what arrives after them.
/// </para>
/// <para>
/// The channel never closes for the client. If the server loses it, the client joins it again.
/// </para>
/// </remarks>
public sealed class UserChannel
{
    private readonly Room<JsonElement> _room;

    internal UserChannel(Room<JsonElement> room) => _room = room;

    /// <summary>Calls <paramref name="handler"/> for every notice with this name, in order. Dispose the result to stop.</summary>
    /// <typeparam name="TData">The type the notice's payload is deserialized to.</typeparam>
    /// <param name="name">The notice's name, as the server sent it.</param>
    /// <param name="handler">Called with the payload and where the notice stands in the channel.</param>
    /// <returns>A subscription; dispose it to stop.</returns>
    public IDisposable On<TData>(string name, Action<TData, EventMeta> handler) => _room.On(name, handler);

    /// <summary>Calls <paramref name="handler"/> for every notice with this name, in order. Dispose the result to stop.</summary>
    /// <typeparam name="TData">The type the notice's payload is deserialized to.</typeparam>
    /// <param name="name">The notice's name, as the server sent it.</param>
    /// <param name="handler">Called with the payload.</param>
    /// <returns>A subscription; dispose it to stop.</returns>
    public IDisposable On<TData>(string name, Action<TData> handler) => _room.On(name, handler);

    /// <summary>Calls <paramref name="handler"/> for every notice, in order, with its name and raw data.</summary>
    /// <param name="handler">Called with the name, the payload and where the notice stands in the channel.</param>
    /// <returns>A subscription; dispose it to stop.</returns>
    public IDisposable OnAny(Action<string, JsonElement, EventMeta> handler) => _room.OnAny(handler);

    /// <summary>
    /// Calls <paramref name="handler"/> each time the client has (re)joined the channel and caught up: after the first
    /// join, after a reconnect, and whenever it had to catch up. Notices may have been missed before it; when
    /// <see cref="SnapshotInfo.HistoryGap"/> is true, kept notices were, and <see cref="GetHistoryAsync"/> reads them.
    /// If the channel has caught up already, the handler is called at once.
    /// </summary>
    /// <param name="handler">Called with what the channel's snapshot says.</param>
    /// <returns>A subscription; dispose it to stop.</returns>
    public IDisposable OnSnapshot(Action<SnapshotInfo> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return _room.OnSnapshot((_, info) => handler(info));
    }

    /// <summary>
    /// Reads a page of the notices the server kept for this user (<c>keep: true</c>), backwards, oldest first in the
    /// page. They are returned, not passed to the handlers. See <see cref="Room.GetHistoryAsync"/>.
    /// </summary>
    /// <param name="limit">The most notices to return, 1 to 100. The server returns 50 when it is null.</param>
    /// <param name="before">Return notices before this history position. Null continues where the last call without it ended.</param>
    /// <param name="cancellationToken">Stops waiting for the reply.</param>
    /// <returns>The page, and whether older kept notices may still be read.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is not 1 to 100, or <paramref name="before"/> is less than 1.</exception>
    /// <exception cref="NotConnectedException">There is no connection, or its server does not offer the channel.</exception>
    /// <exception cref="RoomException">The channel could not answer.</exception>
    /// <exception cref="OutcomeUnknownException">No reply arrived in time.</exception>
    public async Task<HistoryPage> GetHistoryAsync(int? limit = null, long? before = null, CancellationToken cancellationToken = default)
    {
        // Pages without a position continue from where the channel's first snapshot starts, so the first one waits for
        // it: asked for earlier, it would not know where that is.
        await _room.WhenReadyAsync(cancellationToken).ConfigureAwait(false);
        return await _room.GetHistoryAsync(limit, before, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks the channel against the server now, instead of waiting for the next automatic check.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes when the check is over.</returns>
    /// <exception cref="NotConnectedException">There is no connection right now.</exception>
    public Task SyncAsync(CancellationToken cancellationToken = default) => _room.SyncAsync(cancellationToken);
}
