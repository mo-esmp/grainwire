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

    // Null when a listener threw while it was told of the instrument: see SafeInstruments.Create.
    private readonly Histogram<double>? _requestDuration;
    private readonly Histogram<double>? _requestWait;
    private readonly Counter<long>? _requestRefusals;
    private readonly Counter<long>? _connectionRefusals;
    private readonly Counter<long>? _connectionsExpired;
    private readonly Counter<long>? _deliveries;
    private readonly Counter<long>? _batchesDropped;
    private readonly Meter _meter;

    // The refusals of the admission step, and the connections closed by the expiry timer, which are reported after
    // the step or the close.
    private readonly LaterCount _clientIdInUse;
    private readonly LaterCount _tooManyConnections;
    private readonly LaterCount _expired;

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
        _requestDuration = SafeInstruments.Create(() => _meter.CreateHistogram("grainwire.gateway.request.duration", "s",
            "From the arrival of a request at the gateway to the end of its handling.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = RoomMetrics.DurationBuckets }));
        _requestWait = SafeInstruments.Create(() => _meter.CreateHistogram("grainwire.gateway.request.wait", "s",
            "The part of that time in which the request waited behind earlier requests of its own connection.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = RoomMetrics.DurationBuckets }));
        _requestRefusals = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.gateway.request.refusals", "{request}",
            "Requests refused by a rule of the gateway's own."));
        _connectionRefusals = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.gateway.connection.refusals", "{connection}",
            "Connections that GrainWire's own rules refused."));
        _connectionsExpired = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.gateway.connections.expired", "{connection}",
            "Connections the gateway closed because their token expired."));
        _deliveries = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.gateway.deliveries", "{message}",
            "Copies of events and notices handed to connections."));
        _clientIdInUse = new LaterCount(_connectionRefusals, new KeyValuePair<string, object?>(ReasonTag, RefusalReasons.ClientIdInUse));
        _tooManyConnections = new LaterCount(_connectionRefusals, new KeyValuePair<string, object?>(ReasonTag, RefusalReasons.TooManyConnections));
        _expired = new LaterCount(_connectionsExpired, null);
        _batchesDropped = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.gateway.batches.dropped", "{batch}",
            "Batches dropped because a room sent faster than they could be published."));
    }

    /// <summary>
    /// Whether anyone listens to <c>request.duration</c> or <c>request.wait</c>. The gateway reads the clock for a
    /// request (<see cref="Request"/>) only when it is true.
    /// </summary>
    public bool TimesRequests => _requestDuration is { Enabled: true } || _requestWait is { Enabled: true };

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
        if (_requestDuration is { Enabled: true })
        {
            SafeInstruments.Record(_requestDuration, Stopwatch.GetElapsedTime(arrivedAt).TotalSeconds, type,
                new KeyValuePair<string, object?>(KindTag, kind), new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }

        if (startedAt != 0 && _requestWait is { Enabled: true })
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

    /// <summary>
    /// Counts a connection that a rule of GrainWire's own refused in the admission step. That step runs under a lock of
    /// MqttWire's server, which every new connection needs, and a listener runs inside the call that counts: so it is
    /// counted on another thread, a moment later.
    /// </summary>
    /// <param name="reason"><see cref="RefusalReasons.ClientIdInUse"/> or <see cref="RefusalReasons.TooManyConnections"/>.</param>
    public void ConnectionRefusedAtAdmission(string reason)
    {
        if (_connectionRefusals is { Enabled: true })
        {
            (reason == RefusalReasons.ClientIdInUse ? _clientIdInUse : _tooManyConnections).Add();
        }
    }

    /// <summary>
    /// Counts a connection the gateway closed because its token expired. It is called as the connection ends, and a
    /// listener runs inside the call that counts: so it is counted on another thread, a moment later, and a slow
    /// listener holds up neither the end of the connection nor the gateway's one timer that closes the next ones.
    /// </summary>
    public void ConnectionExpired()
    {
        if (_connectionsExpired is { Enabled: true })
        {
            _expired.Add();
        }
    }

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

    /// <summary>
    /// Whether anyone listens to <c>batches.dropped</c>. A caller finds out the room type for
    /// <see cref="BatchesDropped"/> only when it is true.
    /// </summary>
    public bool CountsDroppedBatches => _batchesDropped is { Enabled: true };

    /// <summary>Counts batches of a room that were dropped because publishing could not keep up: one measurement, whatever the number.</summary>
    /// <param name="roomType">The room's type.</param>
    /// <param name="batches">How many batches were dropped.</param>
    public void BatchesDropped(string roomType, int batches) =>
        SafeInstruments.Add(_batchesDropped, batches, new KeyValuePair<string, object?>(RoomTypeTag, roomType));

    /// <summary>Disposes the meter. One the host's factory made goes away with the factory, too.</summary>
    public void Dispose() => _meter.Dispose();

    /// <summary>
    /// Adds to a counter from the thread pool, with one tag or none. What waits to be added is one number and at most
    /// one work item, however slow a listener is and however often something is counted.
    /// </summary>
    /// <param name="counter">The counter; null when a listener threw while it was told of it, and nothing is counted.</param>
    /// <param name="tag">The tag of every measurement, or null for none.</param>
    private sealed class LaterCount(Counter<long>? counter, KeyValuePair<string, object?>? tag)
    {
        private long _waiting;
        private int _reporting;

        public void Add()
        {
            Interlocked.Increment(ref _waiting);
            if (Interlocked.Exchange(ref _reporting, 1) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static count => count.Report(), this, preferLocal: false);
            }
        }

        private void Report()
        {
            do
            {
                long count = Interlocked.Exchange(ref _waiting, 0);
                if (count > 0 && tag is { } one)
                {
                    SafeInstruments.Add(counter, count, one);
                }
                else if (count > 0)
                {
                    SafeInstruments.Add(counter, count);
                }

                Interlocked.Exchange(ref _reporting, 0);
            }
            while (Interlocked.Read(ref _waiting) > 0 && Interlocked.Exchange(ref _reporting, 1) == 0);
        }
    }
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
    public const string TokenExpired = "token_expired";
    public const string ClientIdInUse = "client_id_in_use";
    public const string TooManyConnections = "too_many_connections";
}
