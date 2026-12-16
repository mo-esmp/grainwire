using System.Diagnostics.Metrics;
using System.Reflection;

namespace GrainWire.Internal;

/// <summary>
/// The instruments of the <c>GrainWire</c> meter. The meter comes from the host's <see cref="IMeterFactory"/> when
/// there is one, so that two hosts in one process do not mix their numbers, and is created directly otherwise.
/// </summary>
internal sealed class RoomMetrics : IDisposable
{
    /// <summary>The name of the meter.</summary>
    public const string MeterName = "GrainWire";

    private const string RoomTypeTag = "grainwire.room.type";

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
        _meter.CreateObservableUpDownCounter("grainwire.room.active", ObserveActive, unit: "{room}",
            description: "Rooms active on this silo.");
        _meter.CreateObservableUpDownCounter("grainwire.room.members.online", ObserveOnline, unit: "{member}",
            description: "Members online in the rooms active on this silo.");
    }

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
/// The table and metrics that rooms use in a silo where <c>AddGrainWire</c> was not called: one pair for the process,
/// created when the first room asks, so that a listener sees one instrument of each name and not one for every room.
/// It is a type of its own because a static field of <see cref="RoomGrain{TState}"/> would exist once per room class.
/// </summary>
internal static class FallbackInspection
{
    private static readonly Lazy<(RoomTable Table, RoomMetrics Metrics)> s_shared = new(static () =>
    {
        RoomTable table = new();
        return (table, new RoomMetrics(table));
    });

    /// <summary>The table of the rooms of every such silo in the process.</summary>
    public static RoomTable Table => s_shared.Value.Table;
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
