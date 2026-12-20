namespace GrainWire.Internal;

/// <summary>
/// The names of the user channel: a room of the framework's own, one for each player, that server code reaches with
/// <see cref="IRoomCommands.SendToUserAsync"/> and every connection of the player joins as <c>$user/me</c>.
/// </summary>
internal static class UserChannel
{
    /// <summary>The room type. No app's room type starts with a dollar sign.</summary>
    public const string RoomType = "$user";

    /// <summary>The room id a client names: its own channel, whoever the player is.</summary>
    public const string WireId = "me";

    /// <summary>The room as clients see it, in topics and in every inbox message: <c>$user/me</c>.</summary>
    public const string WireKey = RoomType + "/" + WireId;

    /// <summary>What the key of every user channel (<c>$user/{player}</c>) begins with.</summary>
    public const string KeyPrefix = RoomType + "/";

    /// <summary>The longest player id the gateway accepts from an authenticator.</summary>
    public const int MaxPlayerLength = 256;

    /// <summary>The address of <paramref name="player"/>'s channel. The id is the player id, whatever its characters.</summary>
    /// <param name="player">The player id.</param>
    /// <returns>The channel's address.</returns>
    public static RoomAddress For(string player) => new(RoomType, player);

    /// <summary>
    /// The name a client knows a room by: <see cref="WireKey"/> for a user channel, the key itself for any other room.
    /// One character is compared, since only the framework's rooms have a key that starts with a dollar sign.
    /// </summary>
    /// <param name="roomKey">The room's key, <c>type/id</c>.</param>
    /// <returns>The name to write in the room's messages.</returns>
    public static string WireName(string roomKey) =>
        roomKey.Length > 0 && roomKey[0] == '$' && roomKey.StartsWith(KeyPrefix, StringComparison.Ordinal) ? WireKey : roomKey;
}
