using System.Text.RegularExpressions;

namespace GrainWire.Client.Internal;

/// <summary>Names used on the wire. See docs/protocol.md.</summary>
internal static partial class Wire
{
    public const string Snapshot = "$snapshot";
    public const string Presence = "$presence";
    public const string Reply = "$reply";
    public const string Closed = "$closed";

    public const string Join = "sys/join";
    public const string Leave = "sys/leave";
    public const string Sync = "sys/sync";
    public const string History = "sys/history";
    public const string CommandPrefix = "cmd/";

    public const string InSync = "in-sync";
    public const string Resynced = "resynced";
    public const string RoomNotFound = "room-not-found";
    public const string NotMember = "not-member";
    public const string NotJoined = "not-joined";
    public const string StaleRoom = "stale-room";
    public const string Unavailable = "unavailable";

    /// <summary>The CONNACK user property that carries the player id the server derived from the credentials.</summary>
    public const string PlayerProperty = "gw-player";

    /// <summary>The CONNACK user property that names the version of the protocol the server speaks on this connection.</summary>
    public const string ProtocolProperty = "gw-protocol";

    /// <summary>
    /// The version of the protocol this client speaks. A server that sends no <see cref="ProtocolProperty"/> speaks it too:
    /// the property came after the first servers.
    /// </summary>
    public const string ProtocolVersion = "1";

    /// <summary>The CONNACK user property that says the server offers this connection a user channel.</summary>
    public const string UserChannelProperty = "gw-user-channel";

    /// <summary>
    /// The query parameter a client asks for a format with, and the CONNACK user property that says the connection has it.
    /// </summary>
    public const string FormatName = "gw-format";

    /// <summary>The value of <see cref="FormatName"/> for MessagePack.</summary>
    public const string MessagePackFormat = "msgpack";

    /// <summary>The user channel's room type and id, as a client names them: its own channel, <c>$user/me</c>.</summary>
    public const string UserChannelType = "$user";

    /// <inheritdoc cref="UserChannelType"/>
    public const string UserChannelId = "me";

    public static string InboxTopic(string clientId) => $"clients/{clientId}/inbox";

    public static string RoomTopic(string roomKey, string path) => $"rooms/{roomKey}/{path}";

    /// <summary>
    /// The address to connect to: <paramref name="url"/>, with the parameter that asks for <paramref name="format"/> added
    /// to its query. An address that names a format itself is left as it is, since a server grants nothing to a client
    /// that names two.
    /// </summary>
    public static Uri Endpoint(Uri url, WireFormat format)
    {
        if (format == WireFormat.Json || NamesFormat(url.Query))
        {
            return url;
        }

        string query = url.Query.TrimStart('?');
        string asked = $"{FormatName}={MessagePackFormat}";
        return new UriBuilder(url) { Query = query.Length == 0 ? asked : $"{query}&{asked}" }.Uri;
    }

    public static bool IsClientId(string value) => ClientIdRegex().IsMatch(value);

    /// <summary>Throws unless <paramref name="value"/> may be used as a room type, a room id or a command name.</summary>
    public static void EnsureName(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (!NameRegex().IsMatch(value))
        {
            throw new ArgumentException("Must be 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' or '-'.", parameterName);
        }
    }

    public static MemberStatus ParseMemberStatus(string? value) => value switch
    {
        "reconnecting" => MemberStatus.Reconnecting,
        "left" => MemberStatus.Left,
        _ => MemberStatus.Online,
    };

    public static RoomClosedReason ParseClosedReason(string? value) => value switch
    {
        "kicked" => RoomClosedReason.Kicked,
        "removed" => RoomClosedReason.Removed,
        "lost" => RoomClosedReason.Lost,
        _ => RoomClosedReason.Closed,
    };

    private static bool NamesFormat(string query)
    {
        foreach (string parameter in query.TrimStart('?').Split('&'))
        {
            // ASP.NET Core reads the names of a query without regard to case.
            string name = Uri.UnescapeDataString(parameter.Split('=', 2)[0]);
            if (name.Equals(FormatName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex ClientIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_.~-]{1,128}$")]
    private static partial Regex NameRegex();
}
