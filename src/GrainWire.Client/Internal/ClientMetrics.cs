using System.Diagnostics.Metrics;
using System.Reflection;

namespace GrainWire.Client.Internal;

/// <summary>
/// The instruments of the <c>GrainWire.Client</c> meter. The client has no container to give it a meter factory, so
/// the meter is static: its numbers are those of all clients in the process together. It has no tags. With no
/// listener an instrument costs a check.
/// </summary>
internal static class ClientMetrics
{
    /// <summary>The name of the meter.</summary>
    public const string MeterName = "GrainWire.Client";

    // Without the source revision that follows a plus sign: a meter's version is the package's.
    private static readonly Meter s_meter = new(
        MeterName,
        typeof(ClientMetrics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]);

    // Null when a listener threw while it was told of the counter: see Create.
    private static readonly Counter<long>? s_reconnects = Create(
        "grainwire.client.reconnects", "{reconnect}", "Connections that were made again after one was lost.");

    private static readonly Counter<long>? s_commandsResent = Create(
        "grainwire.client.commands.resent", "{command}", "Commands that were sent again because their reply had not come.");

    private static readonly Counter<long>? s_syncs = Create(
        "grainwire.client.syncs", "{sync}", "Syncs that were sent to the server.");

    /// <summary>Counts a connection that was made again after one was lost. The first connect and a failed attempt are not counted.</summary>
    public static void Reconnected() => Add(s_reconnects);

    /// <summary>Counts a command that the connection took although it had taken an earlier publish of the same command.</summary>
    public static void CommandResent() => Add(s_commandsResent);

    /// <summary>Counts a sync that was sent, whoever asked for it.</summary>
    public static void Synced() => Add(s_syncs);

    /// <summary>
    /// Creates a counter. .NET tells every listener of a new instrument inside the call that creates it. An exception
    /// of a listener would otherwise end this type's initialization, and every later use of it would throw for the
    /// life of the process.
    /// </summary>
    /// <returns>The counter, or null when a listener threw: nothing is counted with it then.</returns>
    private static Counter<long>? Create(string name, string unit, string description)
    {
        try
        {
            return s_meter.CreateCounter<long>(name, unit, description);
        }
        catch (Exception)
        {
            // The listener is the app's own code. The client works without the counter.
            return null;
        }
    }

    private static void Add(Counter<long>? counter)
    {
        if (counter is not { Enabled: true })
        {
            return;
        }

        try
        {
            counter.Add(1);
        }
        catch (Exception)
        {
            // The listener is the app's own code, and the client is already doing what it counts, often under its
            // lock: an exception of the listener must change nothing here. A log line for each measurement would
            // flood the log.
        }
    }
}
