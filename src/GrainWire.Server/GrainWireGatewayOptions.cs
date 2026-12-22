namespace GrainWire.Server;

/// <summary>
/// Settings of the MQTT gateway. The defaults are a starting point; see docs/benchmarks.md. They are checked when
/// the gateway is mapped and when the host starts: a gateway with an invalid value does not start.
/// </summary>
public sealed class GrainWireGatewayOptions
{
    private const int MaxPayloadBytesLimit = 16 * 1024 * 1024;
    private const int MinOutgoingBytes = 64 * 1024;
    private static readonly TimeSpan s_maxExpirySpread = TimeSpan.FromMinutes(5);

    /// <summary>Path of the MQTT-over-WebSockets endpoint. It starts with '/'.</summary>
    public string Path { get; set; } = "/mqtt";

    /// <summary>
    /// Largest message a client may publish, in bytes, from 1 to 16,777,216. A larger one is refused and the
    /// connection stays open; a packet of more than 16 times this limit ends the connection.
    /// </summary>
    public int MaxPayloadBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// Connections one player may have open on this gateway, at least 1. A connection that reconnects with a client
    /// id its player still has open takes that connection's place and needs no second slot.
    /// </summary>
    public int MaxConnectionsPerPlayer { get; set; } = 5;

    /// <summary>
    /// Connections this gateway holds at once, for all players together: at least 1, or <see langword="null"/>, the
    /// default, for no limit. A client that connects while the gateway is full is refused with 0x97 (quota exceeded)
    /// after it has been authenticated, so the refusal tells a client that has not signed in nothing. A connection
    /// that reconnects with a client id the gateway still holds takes that connection's place and is never refused
    /// for it. A client that has been connected and is refused when it reconnects tries again with its back-off. A
    /// first connect that is refused is not tried again: <c>GrainWireClient.ConnectAsync</c> throws a
    /// <c>ConnectException</c> and <c>connect</c> in <c>@grainwire/client</c> rejects with a <c>ConnectError</c>, both
    /// with reason code 0x97, and an app that wants to wait for room schedules its own retry, with a back-off.
    /// </summary>
    public int? MaxConnections { get; set; }

    /// <summary>Rooms one connection may be attached to at the same time, at least 1.</summary>
    public int MaxRoomsPerConnection { get; set; } = 20;

    /// <summary>Sustained commands per second for one connection. Zero or more; with zero, a connection gets its burst and no more.</summary>
    public double CommandsPerSecond { get; set; } = 20;

    /// <summary>Commands one connection may send in a burst, at least 1.</summary>
    public int CommandBurst { get; set; } = 40;

    /// <summary>Requests of one connection that may be waiting for a room at the same time, at least 1.</summary>
    public int MaxPendingRequests { get; set; } = 32;

    /// <summary>
    /// Messages that may wait to be sent to one connection, at least 1. Only messages that are waiting count: a
    /// connection that reads what it is sent is not affected by a burst. A connection that falls further behind is
    /// disconnected; it reconnects and gets a snapshot.
    /// </summary>
    public int MaxOutgoingQueue { get; set; } = 1000;

    /// <summary>
    /// Bytes that may wait to be sent to one connection, at least 65,536; the default is 1 MiB. It is a hard bound:
    /// a connection that falls further behind is disconnected, and a single message larger than this is never sent
    /// and closes the connection it was meant for. Choose about four times the largest snapshot the app expects.
    /// </summary>
    public int MaxOutgoingBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Bytes that may wait to be sent to all connections of this gateway together: at least
    /// <see cref="MaxOutgoingBytes"/>, or <see langword="null"/>, the default, for no limit. Without it, the memory
    /// that slow connections can hold grows with their number, up to <see cref="MaxOutgoingBytes"/> each. When a
    /// message that has to wait would pass it, the connection with the most waiting is disconnected, as one that
    /// passes its own limit is: it reconnects and gets a snapshot. Only a connection with nothing waiting is never
    /// disconnected for it. A client that reads promptly can still have bytes waiting behind a snapshot that is being
    /// written, and be the one disconnected when a burst fills the total; so size it above what bursts queue across
    /// connections at once, or readers reconnect and take more snapshots.
    /// <para>
    /// It is a budget for queues, not for the process. It does not count the message being written to each
    /// connection, nor the events the gateway holds for a connection while it joins a room, up to a quarter of
    /// <see cref="MaxOutgoingBytes"/>. Leave room beyond it for those: up to 1¼ × <see cref="MaxOutgoingBytes"/> for
    /// each connection, which <see cref="MaxConnections"/> bounds.
    /// </para>
    /// </summary>
    public long? MaxTotalOutgoingBytes { get; set; }

    /// <summary>
    /// The highest MQTT quality of service the gateway accepts from clients and delivers with: 1 or 2; the default
    /// is 2. A client chooses the QoS of its commands and of its inbox subscription up to this; a higher QoS adds
    /// no guarantee across reconnects, which come from command ids, sequence numbers and sync.
    /// </summary>
    public int MaxQoS { get; set; } = 2;

    /// <summary>
    /// Whether clients get a user channel: one room for each player, outside any room the app has, on which server code
    /// sends them notices with <c>IRoomCommands.SendToUserAsync</c>. When it is on, the gateway says so in every
    /// CONNACK, and a client joins the channel (<c>$user/me</c>) the first time its app reads <c>client.User</c>
    /// (<c>client.user</c> in the browser). The channel does not count against <see cref="MaxRoomsPerConnection"/> or
    /// <see cref="RoomCreationsPerMinute"/>. Off by default: an app that does not use it pays nothing for it.
    /// </summary>
    public bool UserChannels { get; set; }

    /// <summary>
    /// Whether clients may have their messages in MessagePack: the same messages as in JSON, in both directions, for as
    /// long as the connection lasts. When it is on, a client that asks for it when it connects, with
    /// <c>gw-format=msgpack</c> in the query of the endpoint's URL (<c>GrainWireClientOptions.Format</c> in the .NET
    /// client), gets it, and the gateway says so in CONNACK. Every other client stays on JSON, and clients of both
    /// kinds share a room. Rooms do not see the difference: they read and write JSON as before, and the gateway
    /// converts, each event once for all the connections it goes to. So it saves bytes on the wire, most for small
    /// messages, and costs the gateway the conversion. Off by default: a client that asks then stays on JSON.
    /// </summary>
    public bool MessagePack { get; set; }

    /// <summary>Rooms one player may create per minute through this gateway. Zero or more; with zero, nobody creates rooms here.</summary>
    public int RoomCreationsPerMinute { get; set; } = 10;

    /// <summary>How often the gateway renews its lease with every room it holds connections in. Greater than zero.</summary>
    public TimeSpan LeaseRenewInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after its <see cref="AuthenticationResult.ExpiresAt"/> a connection may stay open, from zero to 5
    /// minutes; the default is 5 seconds. The gateway closes a connection whose token expires at a moment it draws
    /// at random between the expiry and this much after it, never before, so that clients whose tokens were issued
    /// together do not all reconnect in the same instant, and so that a token provider that keeps a token until its
    /// expiry is not asked for a new one while the old one is still valid. <see cref="TimeSpan.Zero"/> closes every
    /// connection at its expiry.
    /// </summary>
    public TimeSpan ExpirySpread { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The built-in development authenticator refuses to run in the Production environment unless this is set.</summary>
    public bool AllowDevelopmentAuthenticatorInProduction { get; set; }

    /// <summary>Checks every option.</summary>
    /// <exception cref="ArgumentException">
    /// An option has a value the gateway cannot run with. The parameter name is the option's name. Nothing changes.
    /// </exception>
    internal void Validate()
    {
        if (Path is not { Length: > 0 } || Path[0] != '/')
        {
            throw new ArgumentException("The path must start with '/'.", nameof(Path));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPayloadBytes, 1, nameof(MaxPayloadBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPayloadBytes, MaxPayloadBytesLimit, nameof(MaxPayloadBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConnectionsPerPlayer, 1, nameof(MaxConnectionsPerPlayer));
        if (MaxConnections is { } maxConnections)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1, nameof(MaxConnections));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRoomsPerConnection, 1, nameof(MaxRoomsPerConnection));
        if (!double.IsFinite(CommandsPerSecond) || CommandsPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CommandsPerSecond), "Must be a number that is zero or more.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(CommandBurst, 1, nameof(CommandBurst));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPendingRequests, 1, nameof(MaxPendingRequests));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxOutgoingQueue, 1, nameof(MaxOutgoingQueue));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxOutgoingBytes, MinOutgoingBytes, nameof(MaxOutgoingBytes));
        if (MaxTotalOutgoingBytes is { } maxTotal && maxTotal < MaxOutgoingBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalOutgoingBytes), maxTotal, $"Must be at least MaxOutgoingBytes ({MaxOutgoingBytes}).");
        }

        if (MaxQoS is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(MaxQoS), "Must be 1 or 2.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(RoomCreationsPerMinute, nameof(RoomCreationsPerMinute));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseRenewInterval, TimeSpan.Zero, nameof(LeaseRenewInterval));
        ArgumentOutOfRangeException.ThrowIfLessThan(ExpirySpread, TimeSpan.Zero, nameof(ExpirySpread));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ExpirySpread, s_maxExpirySpread, nameof(ExpirySpread));
    }
}
