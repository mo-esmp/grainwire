using System.Globalization;

namespace GrainWire.Bench;

/// <summary>What <c>run</c> was asked for.</summary>
/// <param name="Rooms">Rooms of two in "many small rooms".</param>
/// <param name="Members">Members of the big room.</param>
/// <param name="Seconds">How long each workload sends commands.</param>
/// <param name="Runs">How many times the workloads run, each time in fresh server processes.</param>
/// <param name="Only"><c>small</c> or <c>big</c> for one workload; <see langword="null"/> for both.</param>
/// <param name="Rate">The command rate of "many small rooms", as a multiple of one command per room every 5 seconds.</param>
/// <param name="InboxQos">The QoS every client subscribes to its inbox with: 0, 1 or 2.</param>
/// <param name="MaxOutgoingQueue">The gateways' <c>MaxOutgoingQueue</c>; 0 leaves the default.</param>
/// <param name="MaxOutgoingBytes">The gateways' <c>MaxOutgoingBytes</c>; 0 leaves the default.</param>
/// <param name="Look">
/// Whether someone looks at the rooms: the first gateway maps the dashboard, and while the commands run the benchmark
/// asks it for the list of rooms and for one room of the workload, each every <see cref="LookPeriodMs"/> after the last
/// answer, as the page does. Needs a build with the dashboard (<see cref="DashboardBuilt"/>).
/// </param>
/// <param name="Failing">
/// Whether every room's first player also sends the command <c>fail</c>, whose handler throws, every
/// <see cref="FailPeriodMs"/> while the commands run. Those commands are not in the latencies or the commands counted.
/// </param>
/// <param name="GcDump">
/// The directory a heap dump of the silo is written to at the end of every run, after its last workload, with its
/// report; <see langword="null"/> for none.
/// </param>
/// <param name="Format">
/// The wire format of every client: <c>json</c>, or <c>msgpack</c>, which the gateways are then started to offer. Needs a
/// version of the repository that has MessagePack (<see cref="MessagePackBuilt"/>).
/// </param>
public sealed record LoadOptions(
    int Rooms,
    int Members,
    int Seconds,
    int Runs = 1,
    string? Only = null,
    int Rate = 1,
    int InboxQos = 0,
    int MaxOutgoingQueue = 0,
    int MaxOutgoingBytes = 0,
    bool Look = false,
    bool Failing = false,
    string? GcDump = null,
    string Format = LoadOptions.Json)
{
    /// <summary>The default <see cref="Format"/>.</summary>
    public const string Json = "json";

    /// <summary>The other <see cref="Format"/>, by the name the protocol gives it.</summary>
    public const string MessagePack = "msgpack";

    /// <summary>Milliseconds from an answer of the dashboard to the next question of the same kind.</summary>
    public const int LookPeriodMs = 2000;

    /// <summary>Milliseconds between two failing commands of one room.</summary>
    public const int FailPeriodMs = 2000;

    private const int BasePeriodMs = 5000;

    /// <summary>
    /// Whether this build has the dashboard: the constant <c>DASHBOARD</c>, set when <c>src/GrainWire.Dashboard</c>
    /// exists, so that the benchmark still builds against a version of the repository without it.
    /// </summary>
    public static bool DashboardBuilt =>
#if DASHBOARD
        true;
#else
        false;
#endif

    /// <summary>
    /// Whether this build can run with MessagePack: it has the codec (the constant <c>MESSAGEPACK</c>, set when
    /// <c>src/Shared/MessagePack</c> exists), and the gateway has the option.
    /// </summary>
    public static bool MessagePackBuilt => MessagePackWire.Built && MessagePackWire.GatewayOption is not null;

    /// <summary>
    /// An option of <see cref="FromArguments"/> whose value was missing or was the next option, which
    /// <see cref="Problem()"/> refuses; null when every option had its value. The first of them when there are several.
    /// </summary>
    public string? MissingValue { get; init; }

    /// <summary>
    /// The options of <c>run</c> in its arguments (the mode first). An option that is not given takes its default. One
    /// whose value is missing, or is the next option, is named in <see cref="MissingValue"/>, so that
    /// <see cref="Problem()"/> refuses the options rather than run with a default nobody asked for.
    /// </summary>
    /// <exception cref="FormatException">The value of a number option is not a number.</exception>
    public static LoadOptions FromArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? missing = null;
        LoadOptions options = new(
            Number("--rooms", 5000), Number("--members", 1000), Number("--seconds", 30), Number("--runs", 1), Text("--only"),
            Number("--rate", 1), Number("--inbox-qos", 0), Number("--max-outgoing-queue", 0), Number("--max-outgoing-bytes", 0),
            Flag("--look"), Flag("--failing"), Text("--gcdump"), Text("--format") ?? Json);
        return options with { MissingValue = missing };

        bool Flag(string name) => Array.IndexOf(args, name) >= 0;

        string? Text(string name)
        {
            int i = Array.IndexOf(args, name);
            if (i < 0)
            {
                return null;
            }

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return args[i + 1];
            }

            missing ??= name;
            return null;
        }

        int Number(string name, int fallback) => Text(name) is string value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
    }

    /// <summary>Whether the clients use MessagePack.</summary>
    public bool UsesMessagePack => Format == MessagePack;

    /// <summary>Whether "many small rooms" runs.</summary>
    public bool SmallRooms => Only is null or "small";

    /// <summary>Whether the big room runs.</summary>
    public bool BigRoom => Only is null or "big";

    /// <summary>Milliseconds between two commands of one small room.</summary>
    public int PeriodMs => BasePeriodMs / Rate;

    /// <summary>
    /// Outbound ports one run takes: every connection of the workloads that run, and the big room's second half
    /// again, which reconnects after its gateway is killed.
    /// </summary>
    public int Connections => (SmallRooms ? Rooms * 2 : 0) + (BigRoom ? Members + (Members / 2) : 0);

    /// <summary>The gateway process's arguments for the limits and the format that were asked for; empty when none was.</summary>
    public string GatewayArguments =>
        (MaxOutgoingQueue > 0 ? $" --max-outgoing-queue {MaxOutgoingQueue}" : "")
        + (MaxOutgoingBytes > 0 ? $" --max-outgoing-bytes {MaxOutgoingBytes}" : "")
        + (UsesMessagePack ? " --message-pack" : "");

    /// <summary>
    /// The file name of the silo's heap dump of a run: the set (<c>failing</c>, <c>look</c>, <c>gc-adaptation-off</c>,
    /// those that apply) and the run, so that the dumps of several sets in one directory never replace each other's.
    /// </summary>
    /// <param name="run">The run, from 1.</param>
    /// <param name="gcAdaptationOff">Whether the servers run with <c>DOTNET_GCDynamicAdaptationMode=0</c>.</param>
    public string SiloDumpName(int run, bool gcAdaptationOff) =>
        $"silo{(Failing ? "-failing" : "")}{(Look ? "-look" : "")}{(gcAdaptationOff ? "-gc-adaptation-off" : "")}-run{run}.gcdump";

    /// <summary>The first gateway's arguments: <see cref="GatewayArguments"/>, and the dashboard when someone looks.</summary>
    public string FirstGatewayArguments => GatewayArguments + (Look ? " --dashboard" : "");

    /// <summary>What is wrong with these options, or <see langword="null"/> when this build of the benchmark can run with them.</summary>
    public string? Problem() => Problem(DashboardBuilt, MessagePackBuilt);

    /// <summary>What is wrong with these options, or <see langword="null"/> when the benchmark can run with them.</summary>
    /// <param name="dashboardBuilt">Whether the build has the dashboard, which <see cref="Look"/> needs.</param>
    /// <param name="messagePackBuilt">Whether the build has MessagePack, which <see cref="Format"/> may name.</param>
    public string? Problem(bool dashboardBuilt, bool messagePackBuilt = true)
    {
        if (MissingValue is not null)
        {
            return $"{MissingValue} needs a value.";
        }

        if (Rooms < 1 || Members < 2 || Seconds < 1 || Runs < 1)
        {
            return "--rooms, --seconds and --runs must be at least 1, and --members at least 2.";
        }

        if (Only is not (null or "small" or "big"))
        {
            return $"--only takes 'small' or 'big', not '{Only}'.";
        }

        if (Rate is < 1 or > BasePeriodMs)
        {
            return $"--rate must be from 1 to {BasePeriodMs}.";
        }

        if (InboxQos is < 0 or > 2)
        {
            return "--inbox-qos must be 0, 1 or 2.";
        }

        if (MaxOutgoingQueue < 0 || MaxOutgoingBytes < 0)
        {
            return "--max-outgoing-queue and --max-outgoing-bytes cannot be negative.";
        }

        if (Look && !dashboardBuilt)
        {
            return "--look needs the dashboard, and this version of the repository has none (src/GrainWire.Dashboard).";
        }

        if (Format is not (Json or MessagePack))
        {
            return $"--format takes '{Json}' or '{MessagePack}', not '{Format}'.";
        }

        if (UsesMessagePack && !messagePackBuilt)
        {
            return "--format msgpack needs MessagePack, and this version of the repository has none (src/Shared/MessagePack and GrainWireGatewayOptions.MessagePack).";
        }

        if (GcDump is "")
        {
            return "--gcdump needs the directory the silo's heap dumps go to.";
        }

        return null;
    }
}
