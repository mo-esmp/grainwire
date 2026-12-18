using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using GrainWire.Protocol;

namespace GrainWire.Internal;

/// <summary>
/// The instruments of the <c>GrainWire</c> meter. The meter comes from the host's <see cref="IMeterFactory"/> when
/// there is one, so that two hosts in one process do not mix their numbers, and is created directly otherwise.
/// </summary>
internal sealed class RoomMetrics : IDisposable
{
    /// <summary>The name of the meter.</summary>
    public const string MeterName = "GrainWire";

    /// <summary>What a name that a client chose, and that the room class does not declare, is reported as.</summary>
    public const string Other = "_OTHER";

    /// <summary>
    /// The boundaries of the duration histograms, in seconds: 1 ms to 10 s. .NET's default boundaries are made for
    /// milliseconds. The gateway's meter uses these too.
    /// </summary>
    public static readonly double[] DurationBuckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    private static readonly long[] s_sizeBuckets = [256, 1_024, 4_096, 16_384, 65_536, 262_144, 1_048_576];

    // Indexed by ProblemKind.
    private static readonly string[] s_kinds = ["command", "hook", "execute", "snapshot", "save", "reload"];

    private const string RoomTypeTag = "grainwire.room.type";
    private const string CommandTag = "grainwire.command";
    private const string OutcomeTag = "grainwire.outcome";
    private const string ReasonTag = "grainwire.departure.reason";
    private const string KindTag = "grainwire.problem.kind";

    // Null when a listener threw while it was told of the instrument: see SafeInstruments.Create.
    private readonly Counter<long>? _created;
    private readonly Counter<long>? _closed;
    private readonly Counter<long>? _joins;
    private readonly Counter<long>? _departures;
    private readonly Histogram<double>? _commandDuration;
    private readonly Histogram<double>? _saveDuration;
    private readonly Histogram<long>? _snapshotSize;
    private readonly Counter<long>? _problems;

    private readonly RoomTable _table;
    private readonly Meter _meter;

    // The room types that have been reported. Each keeps being reported, as zero when it has no rooms: OpenTelemetry
    // .NET before 1.15.1 exports the last value of a series that is no longer observed for ever. Listeners may
    // observe on several threads at once.
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private readonly Lock _typesGate = new();

    /// <summary>
    /// Creates the meter and its instruments, which read <paramref name="table"/> when a listener asks.
    /// </summary>
    /// <param name="table">The table of active rooms.</param>
    /// <param name="factory">The host's meter factory, or null to create the meter directly.</param>
    public RoomMetrics(RoomTable table, IMeterFactory? factory = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        _table = table;
        string? version = typeof(RoomMetrics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // Without the source revision that follows a plus sign: a meter's version is the package's.
        version = version?.Split('+')[0];
        _meter = factory is null
            ? new Meter(MeterName, version)
            : factory.Create(new MeterOptions(MeterName) { Version = version });
        SafeInstruments.Create(() => _meter.CreateObservableUpDownCounter("grainwire.room.active", ObserveActive,
            unit: "{room}", description: "Rooms active on this silo."));
        SafeInstruments.Create(() => _meter.CreateObservableUpDownCounter("grainwire.room.members.online", ObserveOnline,
            unit: "{member}", description: "Members online in the rooms active on this silo."));
        _created = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.room.created", "{room}",
            "Rooms created and committed."));
        _closed = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.room.closed", "{room}",
            "Rooms ended: by CloseRoom, or an in-memory room whose last member is gone."));
        _joins = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.room.joins", "{join}",
            "Players who became members. A member who comes back is not counted."));
        _departures = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.room.departures", "{member}",
            "Members who were removed. A room that closes counts once as closed, not once per member."));
        _commandDuration = SafeInstruments.Create(() => _meter.CreateHistogram("grainwire.room.command.duration", "s",
            "From the start of a command's operation to its commit, the save included.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets }));
        _saveDuration = SafeInstruments.Create(() => _meter.CreateHistogram("grainwire.room.save.duration", "s",
            "One write of the room record.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets }));
        _snapshotSize = SafeInstruments.Create(() => _meter.CreateHistogram("grainwire.room.snapshot.size", "By",
            "The serialized view of one snapshot.",
            advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = s_sizeBuckets }));
        _problems = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.room.problems", "{problem}",
            "Problems a room's developer or an operator should look at. A rejection is none."));
    }

    /// <summary>
    /// Whether anyone listens to <c>command.duration</c>. A caller reads the clock for <see cref="Command"/> only
    /// when it is true.
    /// </summary>
    public bool TimesCommands => _commandDuration is { Enabled: true };

    /// <summary>Whether anyone listens to <c>save.duration</c>. A caller reads the clock for <see cref="Saved"/> only when it is true.</summary>
    public bool TimesSaves => _saveDuration is { Enabled: true };

    /// <summary>Counts a room that was created and committed.</summary>
    /// <param name="roomType">The room type.</param>
    public void Created(string roomType) => SafeInstruments.Add(_created, 1, new KeyValuePair<string, object?>(RoomTypeTag, roomType));

    /// <summary>Counts a room that ended.</summary>
    /// <param name="roomType">The room type.</param>
    public void Closed(string roomType) => SafeInstruments.Add(_closed, 1, new KeyValuePair<string, object?>(RoomTypeTag, roomType));

    /// <summary>Counts a player who became a member.</summary>
    /// <param name="roomType">The room type.</param>
    public void Joined(string roomType) => SafeInstruments.Add(_joins, 1, new KeyValuePair<string, object?>(RoomTypeTag, roomType));

    /// <summary>Counts a member who was removed.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="reason">One of <c>grace_expired</c>, <c>kicked</c> and <c>removed</c> (see <see cref="DepartureReason"/>).</param>
    public void Departed(string roomType, string reason) => SafeInstruments.Add(_departures, 1,
        new KeyValuePair<string, object?>(RoomTypeTag, roomType), new KeyValuePair<string, object?>(ReasonTag, reason));

    /// <summary>The reason a removal is reported with.</summary>
    /// <param name="closedReason">The reason the member was told, or null for a member whose grace period ran out.</param>
    /// <returns>The value of <c>grainwire.departure.reason</c>.</returns>
    public static string DepartureReason(string? closedReason) => closedReason switch
    {
        null => "grace_expired",
        Wire.ClosedReasons.Kicked => "kicked",
        _ => "removed",
    };

    /// <summary>Reports the time a command took, from <paramref name="startedAt"/> to now.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="command">The command's name if the room class declares a handler for it, otherwise <see cref="Other"/>.</param>
    /// <param name="outcome">One of the <see cref="Outcomes"/>.</param>
    /// <param name="startedAt">A <see cref="Stopwatch.GetTimestamp"/> read when <see cref="TimesCommands"/> was true; 0 records nothing.</param>
    public void Command(string roomType, string command, string outcome, long startedAt)
    {
        if (startedAt != 0 && TimesCommands)
        {
            SafeInstruments.Record(_commandDuration, Stopwatch.GetElapsedTime(startedAt).TotalSeconds,
                new KeyValuePair<string, object?>(RoomTypeTag, roomType),
                new KeyValuePair<string, object?>(CommandTag, command),
                new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }
    }

    /// <summary>Reports the time one write of the room record took, from <paramref name="startedAt"/> to now.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="outcome"><see cref="Outcomes.Ok"/> or <see cref="Outcomes.Error"/>.</param>
    /// <param name="startedAt">A <see cref="Stopwatch.GetTimestamp"/> read when <see cref="TimesSaves"/> was true; 0 records nothing.</param>
    public void Saved(string roomType, string outcome, long startedAt)
    {
        if (startedAt != 0 && TimesSaves)
        {
            SafeInstruments.Record(_saveDuration, Stopwatch.GetElapsedTime(startedAt).TotalSeconds,
                new KeyValuePair<string, object?>(RoomTypeTag, roomType),
                new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }
    }

    /// <summary>Reports the size of one serialized snapshot view.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="bytes">The size of the view, in bytes.</param>
    public void Snapshot(string roomType, int bytes) =>
        SafeInstruments.Record(_snapshotSize, bytes, new KeyValuePair<string, object?>(RoomTypeTag, roomType));

    /// <summary>Counts a problem.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="kind">What went wrong.</param>
    public void Problem(string roomType, ProblemKind kind) => SafeInstruments.Add(_problems, 1,
        new KeyValuePair<string, object?>(RoomTypeTag, roomType),
        new KeyValuePair<string, object?>(KindTag, s_kinds[(int)kind]));

    /// <summary>Disposes the meter. One the host's factory made goes away with the factory, too.</summary>
    public void Dispose() => _meter.Dispose();

    // A room that is being created is listed, but counts only once its creation has committed.
    private IEnumerable<Measurement<int>> ObserveActive() =>
        Observe(static _ => 1);

    private IEnumerable<Measurement<int>> ObserveOnline() =>
        Observe(static room => room.Online);

    private List<Measurement<int>> Observe(Func<RoomSummary, int> value)
    {
        Dictionary<string, int> byType = new(StringComparer.Ordinal);
        foreach (RoomSummary room in _table.Rooms)
        {
            if (!room.Creating)
            {
                byType[room.RoomType] = byType.GetValueOrDefault(room.RoomType) + value(room);
            }
        }

        List<Measurement<int>> measurements = [];
        lock (_typesGate)
        {
            _types.UnionWith(byType.Keys);
            foreach (string type in _types)
            {
                measurements.Add(new Measurement<int>(byType.GetValueOrDefault(type),
                    new KeyValuePair<string, object?>(RoomTypeTag, type)));
            }
        }

        return measurements;
    }
}

/// <summary>
/// The table, metrics and log of problems that rooms use in a silo where <c>AddGrainWire</c> was not called: one set
/// for the process, created when the first room asks, so that a listener sees one instrument of each name and not one
/// for every room, and the problems keep their bound. It is a type of its own because a static field of
/// <see cref="RoomGrain{TState}"/> would exist once per room class.
/// </summary>
internal static class FallbackInspection
{
    private static readonly Lazy<(RoomTable Table, RoomMetrics Metrics, ProblemLog Problems)> s_shared = new(static () =>
    {
        RoomTable table = new();
        return (table, new RoomMetrics(table), new ProblemLog());
    });

    /// <summary>The table of the rooms of every such silo in the process.</summary>
    public static RoomTable Table => s_shared.Value.Table;

    /// <summary>The metrics of the rooms of every such silo in the process.</summary>
    public static RoomMetrics Metrics => s_shared.Value.Metrics;

    /// <summary>The problems of the rooms of every such silo in the process.</summary>
    public static ProblemLog Problems => s_shared.Value.Problems;
}

/// <summary>
/// Makes the silo create <see cref="RoomMetrics"/> when it starts, and not with the first room.
/// </summary>
/// <param name="metrics">The metrics, created by the container for this.</param>
internal sealed class RoomMetricsStarter(RoomMetrics metrics) : ILifecycleParticipant<ISiloLifecycle>
{
    /// <inheritdoc />
    public void Participate(ISiloLifecycle lifecycle) => _ = metrics;
}
