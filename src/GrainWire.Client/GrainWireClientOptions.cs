using System.Net.WebSockets;
using System.Text.Json;
using GrainWire.Client.Internal;

namespace GrainWire.Client;

/// <summary>How a <see cref="GrainWireClient"/> connects and behaves.</summary>
public sealed class GrainWireClientOptions
{
    private const int DefaultMaxIncomingMessageBytes = 1_048_576;
    private const int MinIncomingMessageBytes = 4_096;

    // The largest packet MQTT can carry: a five-byte fixed header and 268,435,455 bytes after it.
    private const int MaxIncomingMessageBytesLimit = 268_435_460;
    private static readonly TimeSpan s_longestPatience = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_minKeepAlive = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_maxKeepAlive = TimeSpan.FromSeconds(ushort.MaxValue);

    /// <summary>The gateway's WebSocket endpoint, for example <c>wss://example.com/mqtt</c>.</summary>
    public required Uri Url { get; set; }

    /// <summary>Access token, sent as the MQTT password. Ignored when <see cref="AccessTokenProvider"/> is set.</summary>
    public string? AccessToken { get; set; }

    /// <summary>
    /// Returns the access token. Called before the first connection and again before every reconnect, so an expired
    /// token can be replaced. A server that closes the connection because its token has expired (MQTT reason code
    /// 0xA0) is reconnected to after <see cref="ReconnectDelay"/>, with the token this returns then.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; set; }

    /// <summary>MQTT user name. What it means is up to the server's authenticator. Default <c>token</c>.</summary>
    public string Username { get; set; } = "token";

    /// <summary>
    /// The MQTT client id: 16 to 128 characters of A-Z, a-z, 0-9, '-' or '_'. It names this client's inbox, so never
    /// share it. Defaults to a random id, which the client keeps when it reconnects.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>A room that has been silent this long is checked against the server. Default 15 s.</summary>
    public TimeSpan SyncInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long to wait for a missing event before asking for a snapshot. Default 250 ms.</summary>
    public TimeSpan GapWait { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a request waits for a reply before failing with <see cref="OutcomeUnknownException"/>. Default 15 s, at
    /// most 5 minutes: it is sent again until then, and the server remembers a command for 10 minutes only.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A request without a reply is re-sent this often, with the same command id. Default 3 s.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// First reconnect delay; it doubles with every attempt, up to <see cref="MaxReconnectDelay"/>. It starts from
    /// here again once a connection has lasted as long as <see cref="MaxReconnectDelay"/>: a connection that ends
    /// sooner, such as one the server ends as soon as a room is joined again, keeps the delay it had reached. It
    /// also starts from here again, however long the connection lasted, when the server closes it because its token
    /// has expired. Default 500 ms.
    /// </summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The longest wait before a reconnect attempt, and how long a connection has to last before the delay starts
    /// from <see cref="ReconnectDelay"/> again. Default 15 s.
    /// </summary>
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long one connection attempt may take: getting the access token, connecting and subscribing to the inbox.
    /// Default 10 s. The MQTT handshake inside an attempt ends after 10 s at the latest, so a longer value gives only
    /// the access token provider and the subscription more time.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The MQTT keep-alive: the connection is checked with a ping when nothing else was sent for this long, and it
    /// counts as lost when the server does not answer. From 1 s to 65,535 s; a fraction is rounded up to whole
    /// seconds. Default 15 s.
    /// </summary>
    public TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The MQTT quality of service that requests (joins, commands, syncs) are published with:
    /// <see cref="QosLevel.AtLeastOnce"/> or <see cref="QosLevel.ExactlyOnce"/>. Default
    /// <see cref="QosLevel.AtLeastOnce"/>.
    /// </summary>
    /// <remarks>
    /// A level holds inside one connection only. <see cref="QosLevel.ExactlyOnce"/> costs two more packets for every
    /// request and adds no guarantee across reconnects: those come from the command id, which makes a request safe
    /// to send again, whatever the level.
    /// </remarks>
    public QosLevel CommandQoS { get; set; } = QosLevel.AtLeastOnce;

    /// <summary>
    /// The MQTT quality of service the inbox is subscribed with: the highest level the server may deliver events,
    /// snapshots and replies at. Default <see cref="QosLevel.AtMostOnce"/>.
    /// </summary>
    /// <remarks>
    /// The server may grant a lower level, and the client then works at that. A higher level costs more packets and
    /// adds no guarantee across reconnects: a missing event is found by its sequence number and made up for with a
    /// snapshot, whatever the level.
    /// </remarks>
    public QosLevel InboxQoS { get; set; } = QosLevel.AtMostOnce;

    /// <summary>
    /// The largest MQTT packet the client accepts, in bytes, which bounds the largest snapshot, event or reply it can
    /// receive. From 4,096 to 268,435,460. Default 1,048,576 (1 MiB). The server is told the limit; a larger packet
    /// ends the connection, and the client reconnects as after any other loss.
    /// </summary>
    /// <remarks>
    /// It also decides how much the client keeps: the messages that wait for the app's handlers have at most 16 times as
    /// many bytes together, and so have the events of one room that wait for a missing one.
    /// </remarks>
    public int MaxIncomingMessageBytes { get; set; } = DefaultMaxIncomingMessageBytes;

    /// <summary>
    /// The format to ask the server for. Default <see cref="WireFormat.Json"/>. The client asks and the server decides,
    /// anew for every connection: a server that does not offer MessagePack (<c>GrainWireGatewayOptions.MessagePack</c>
    /// is off there) leaves the connection on JSON, and everything works as it does with it.
    /// <see cref="GrainWireClient.Format"/> says what the current connection has.
    /// </summary>
    /// <remarks>
    /// The client asks with <c>gw-format=msgpack</c> in the query of <see cref="Url"/>. A URL that has a <c>gw-format</c>
    /// of its own is left as it is.
    /// </remarks>
    public WireFormat Format { get; set; } = WireFormat.Json;

    /// <summary>
    /// How command data, join data, views, events and results are converted to and from JSON. Defaults to
    /// <see cref="JsonSerializerDefaults.Web"/> (camelCase names), which matches a server that uses its default serializer.
    /// </summary>
    public JsonSerializerOptions? SerializerOptions { get; set; }

    /// <summary>
    /// Extra settings for the WebSocket underneath, such as TLS options, a proxy or request headers. Called for every
    /// connection attempt, before the WebSocket connects. An exception it throws fails that attempt. In a browser
    /// (Blazor WebAssembly) most of these settings are not supported and throw
    /// <see cref="PlatformNotSupportedException"/>.
    /// </summary>
    public Action<ClientWebSocketOptions>? ConfigureWebSocket { get; set; }

    /// <summary>
    /// How many handler calls may wait for the app. Handlers run one at a time, so calls queue up when messages arrive
    /// faster than the handlers return. Once this many wait, a room stops queueing calls for its events: it skips
    /// ahead. When the app has caught up, the room asks the server for a snapshot and carries on from there, as it does
    /// after a reconnect: the snapshot handler is called with the state as it is now, and the events in between are
    /// not delivered. Defaults to 1,000.
    /// </summary>
    public int MaxPendingHandlerCalls { get; set; } = 1000;

    /// <summary>
    /// Called when one of the app's handlers throws. The client carries on with the next handler. Without this, such
    /// exceptions are ignored.
    /// </summary>
    public Action<Exception>? OnHandlerError { get; set; }

    /// <summary>
    /// Adds the handlers of the user channel (<see cref="GrainWireClient.User"/>), before the client connects. It is
    /// called once, with the channel, during <see cref="GrainWireClient.ConnectAsync"/> and before the first connection
    /// is made. When the server offers the channel, the client joins it as part of every connection, so the notices of
    /// that first join, the ones kept for the user while nothing was open among them, reach only handlers added here.
    /// It is called whether or not the server offers the channel.
    /// </summary>
    public Action<UserChannel>? OnUserChannel { get; set; }

    /// <summary>
    /// The most bytes that may wait for the app, and in each room for a missing event: a few of the largest messages, so
    /// that one of them never fills it alone.
    /// </summary>
    internal long MaxWaitingBytes => 16L * MaxIncomingMessageBytes;

    /// <summary>The time of day, which goes on while the device sleeps. Tests put their own clock here.</summary>
    internal TimeProvider TimeOfDay { get; set; } = TimeProvider.System;

    /// <summary>Returns a checked copy, so later changes to these options do not affect a running client.</summary>
    internal GrainWireClientOptions Validated()
    {
        GrainWireClientOptions copy = (GrainWireClientOptions)MemberwiseClone();
        ArgumentNullException.ThrowIfNull(copy.Url, nameof(Url));
        if (!copy.Url.IsAbsoluteUri || copy.Url.Scheme is not ("ws" or "wss"))
        {
            throw new ArgumentException("The URL must be an absolute ws:// or wss:// address.", nameof(Url));
        }

        copy.ClientId ??= Guid.NewGuid().ToString("N");
        if (!Wire.IsClientId(copy.ClientId))
        {
            throw new ArgumentException("The client id must be 16 to 128 characters of A-Z, a-z, 0-9, '-' or '_'.", nameof(ClientId));
        }

        ArgumentException.ThrowIfNullOrEmpty(copy.Username, nameof(Username));
        Positive(copy.SyncInterval, nameof(SyncInterval));
        Positive(copy.GapWait, nameof(GapWait));
        Positive(copy.RequestTimeout, nameof(RequestTimeout));
        EnsurePatience(copy.RequestTimeout, nameof(RequestTimeout));
        Positive(copy.RetryInterval, nameof(RetryInterval));
        Positive(copy.ReconnectDelay, nameof(ReconnectDelay));
        Positive(copy.ConnectTimeout, nameof(ConnectTimeout));
        if (copy.KeepAlive < s_minKeepAlive || copy.KeepAlive > s_maxKeepAlive)
        {
            throw new ArgumentOutOfRangeException(nameof(KeepAlive), "Must be from 1 to 65,535 seconds.");
        }

        if (copy.CommandQoS is not (QosLevel.AtLeastOnce or QosLevel.ExactlyOnce))
        {
            throw new ArgumentOutOfRangeException(nameof(CommandQoS), "Must be AtLeastOnce or ExactlyOnce.");
        }

        if (copy.InboxQoS is not (QosLevel.AtMostOnce or QosLevel.AtLeastOnce or QosLevel.ExactlyOnce))
        {
            throw new ArgumentOutOfRangeException(nameof(InboxQoS), "Must be AtMostOnce, AtLeastOnce or ExactlyOnce.");
        }

        if (copy.Format is not (WireFormat.Json or WireFormat.MessagePack))
        {
            throw new ArgumentOutOfRangeException(nameof(Format), "Must be Json or MessagePack.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(copy.MaxIncomingMessageBytes, MinIncomingMessageBytes, nameof(MaxIncomingMessageBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(copy.MaxIncomingMessageBytes, MaxIncomingMessageBytesLimit, nameof(MaxIncomingMessageBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(copy.MaxPendingHandlerCalls, 1, nameof(MaxPendingHandlerCalls));
        if (copy.MaxReconnectDelay < copy.ReconnectDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxReconnectDelay), "Must not be shorter than ReconnectDelay.");
        }

        copy.SerializerOptions ??= JsonSerializerOptions.Web;
        return copy;
    }

    /// <summary>
    /// Refuses a wait after which the server may have forgotten the id of a command: sent again then, the command would run
    /// a second time.
    /// </summary>
    internal static void EnsurePatience(TimeSpan value, string name) =>
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, s_longestPatience, name);

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, "Must be greater than zero.");
        }
    }
}
