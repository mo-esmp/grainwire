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
        Observe(static room => 1);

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

        List<Measurement<int>> measurements = new(byType.Count);
        foreach ((string type, int count) in byType)
        {
            measurements.Add(new Measurement<int>(count, new KeyValuePair<string, object?>(RoomTypeTag, type)));
        }

        return measurements;
    }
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
