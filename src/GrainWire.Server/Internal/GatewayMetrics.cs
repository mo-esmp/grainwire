using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// The instruments of the <c>GrainWire.Server</c> meter. The meter comes from the host's <see cref="IMeterFactory"/>
/// when there is one, so that two hosts in one process do not mix their numbers, and is created directly otherwise.
/// A listener that throws never reaches the gateway (see <see cref="SafeInstruments"/>).
/// </summary>
internal sealed class GatewayMetrics : IDisposable
{
    /// <summary>The name of the meter.</summary>
    public const string MeterName = "GrainWire.Server";

    private const string RoomTypeTag = "grainwire.room.type";
    private const string KindTag = "grainwire.request.kind";
    private const string OutcomeTag = "grainwire.outcome";
    private const string ReasonTag = "grainwire.refusal.reason";

    private readonly Histogram<double> _requestDuration;
    private readonly Histogram<double> _requestWait;
    private readonly Counter<long> _requestRefusals;
    private readonly Counter<long> _connectionRefusals;
    private readonly Counter<long> _deliveries;
    private readonly Counter<long> _batchesDropped;
    private readonly Meter _meter;

    /// <summary>Creates the meter and its instruments.</summary>
    /// <param name="factory">The host's meter factory, or null to create the meter directly.</param>
    public GatewayMetrics(IMeterFactory? factory = null)
    {
        string? version = typeof(GatewayMetrics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // Without the source revision that follows a plus sign: a meter's version is the package's.
        version = version?.Split('+')[0];
        _meter = factory is null
            ? new Meter(MeterName, version)
            : factory.Create(new MeterOptions(MeterName) { Version = version });
        _requestDuration = _meter.CreateHistogram("grainwire.gateway.request.duration", "s",
            "From the arrival of a request at the gateway to the end of its handling.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = RoomMetrics.DurationBuckets });
        _requestWait = _meter.CreateHistogram("grainwire.gateway.request.wait", "s",
            "The part of that time in which the request waited behind earlier requests of its own connection.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = RoomMetrics.DurationBuckets });
        _requestRefusals = _meter.CreateCounter<long>("grainwire.gateway.request.refusals", "{request}",
            "Requests refused by a rule of the gateway's own.");
        _connectionRefusals = _meter.CreateCounter<long>("grainwire.gateway.connection.refusals", "{connection}",
            "Connections that GrainWire's own rules refused.");
        _deliveries = _meter.CreateCounter<long>("grainwire.gateway.deliveries", "{message}",
            "Copies of events and notices handed to connections.");
        _batchesDropped = _meter.CreateCounter<long>("grainwire.gateway.batches.dropped", "{batch}",
            "Batches dropped because a room sent faster than they could be published.");
    }

    /// <summary>
    /// Whether anyone listens to <c>request.duration</c> or <c>request.wait</c>. The gateway reads the clock for a
    /// request (<see cref="Request"/>) only when it is true.
    /// </summary>
    public bool TimesRequests => _requestDuration.Enabled || _requestWait.Enabled;

    /// <summary>
    /// The value of <c>grainwire.request.kind</c> for a request: <c>command</c> for a command, the name of the
    /// system command it is, or <see cref="RoomMetrics.Other"/> for a system command that does not exist.
    /// </summary>
    /// <param name="topic">The request's topic.</param>
    public static string KindOf(in ClientTopic topic) => topic.Kind == TopicKind.Command
        ? "command"
        : topic.Name switch
        {
            Wire.Sys.Join => "join",
            Wire.Sys.Leave => "leave",
            Wire.Sys.Sync => "sync",
            Wire.Sys.History => "history",
            _ => RoomMetrics.Other,
        };

    /// <summary>
    /// Reports a request that was let in, once, when the gateway is done with it: the time since it arrived, and the
    /// part of that in which it waited behind earlier requests of its connection.
    /// </summary>
    /// <param name="roomType">The room type if it exists in the cluster, otherwise <see cref="RoomMetrics.Other"/>.</param>
    /// <param name="kind">See <see cref="KindOf"/>.</param>
    /// <param name="outcome">One of the <see cref="Outcomes"/>.</param>
    /// <param name="arrivedAt">A <see cref="Stopwatch.GetTimestamp"/> read when the request arrived and <see cref="TimesRequests"/> was true; 0 records nothing.</param>
    /// <param name="startedAt">A <see cref="Stopwatch.GetTimestamp"/> read when the gateway began to handle the request.</param>
    public void Request(string roomType, string kind, string outcome, long arrivedAt, long startedAt)
    {
        if (arrivedAt == 0)
        {
            return;
        }

        KeyValuePair<string, object?> type = new(RoomTypeTag, roomType);
        if (_requestDuration.Enabled)
        {
            SafeInstruments.Record(_requestDuration, Stopwatch.GetElapsedTime(arrivedAt).TotalSeconds, type,
                new KeyValuePair<string, object?>(KindTag, kind), new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }

        if (startedAt != 0 && _requestWait.Enabled)
        {
            SafeInstruments.Record(_requestWait, Stopwatch.GetElapsedTime(arrivedAt, startedAt).TotalSeconds, type);
        }
    }

    /// <summary>Counts a request that a rule of the gateway's own refused.</summary>
    /// <param name="reason">One of the reasons of <c>request.refusals</c>, as <see cref="RefusalReasons"/> lists them.</param>
    public void RequestRefused(string reason) =>
        SafeInstruments.Add(_requestRefusals, 1, new KeyValuePair<string, object?>(ReasonTag, reason));

    /// <summary>Counts a connection that a rule of GrainWire's own refused.</summary>
    /// <param name="reason">One of the reasons of <c>connection.refusals</c>, as <see cref="RefusalReasons"/> lists them.</param>
    public void ConnectionRefused(string reason) =>
        SafeInstruments.Add(_connectionRefusals, 1, new KeyValuePair<string, object?>(ReasonTag, reason));

    /// <summary>Counts the copies of one event or notice that MqttWire took for connections: one measurement, whatever the number.</summary>
    /// <param name="roomType">The room's type.</param>
    /// <param name="copies">How many copies were taken. Nothing is counted for none.</param>
    public void Delivered(string roomType, int copies)
    {
        if (copies > 0)
        {
            SafeInstruments.Add(_deliveries, copies, new KeyValuePair<string, object?>(RoomTypeTag, roomType));
        }
    }

    /// <summary>Counts a batch that was dropped because publishing could not keep up.</summary>
    /// <param name="room">The room's address as <c>type/id</c>. The batch comes from the room, so its type exists; the id is not reported.</param>
    public void BatchDropped(string room)
    {
        // The room type is cut out of the address only when a listener will see it: with none this costs a check.
        if (_batchesDropped.Enabled)
        {
            int slash = room.IndexOf('/', StringComparison.Ordinal);
            SafeInstruments.Add(_batchesDropped, 1, new KeyValuePair<string, object?>(RoomTypeTag, slash > 0 ? room[..slash] : RoomMetrics.Other));
        }
    }

    /// <summary>Disposes the meter. One the host's factory made goes away with the factory, too.</summary>
    public void Dispose() => _meter.Dispose();
}

/// <summary>The values of <c>grainwire.refusal.reason</c>.</summary>
internal static class RefusalReasons
{
    // Requests refused before the room is asked, or before they are let in.
    public const string Retained = "retained";
    public const string BadTopic = "bad_topic";
    public const string RateLimited = "rate_limited";
    public const string TooManyRequests = "too_many_requests";
    public const string BadPayload = "bad_payload";
    public const string UnknownRoomType = "unknown_room_type";
    public const string UnknownCommand = "unknown_command";
    public const string NotJoined = "not_joined";
    public const string TooManyRooms = "too_many_rooms";
    public const string CreationLimited = "creation_limited";

    // Connections.
    public const string BadClientId = "bad_client_id";
    public const string AuthenticationFailed = "authentication_failed";
    public const string AuthenticatorError = "authenticator_error";
    public const string ClientIdInUse = "client_id_in_use";
    public const string TooManyConnections = "too_many_connections";
}
