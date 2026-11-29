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
public sealed record LoadOptions(
    int Rooms,
    int Members,
    int Seconds,
    int Runs = 1,
    string? Only = null,
    int Rate = 1,
    int InboxQos = 0,
    int MaxOutgoingQueue = 0,
    int MaxOutgoingBytes = 0)
{
    private const int BasePeriodMs = 5000;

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

    /// <summary>The gateway process's arguments for the limits that were asked for; empty when none was.</summary>
    public string GatewayArguments =>
        (MaxOutgoingQueue > 0 ? $" --max-outgoing-queue {MaxOutgoingQueue}" : "")
        + (MaxOutgoingBytes > 0 ? $" --max-outgoing-bytes {MaxOutgoingBytes}" : "");

    /// <summary>What is wrong with these options, or <see langword="null"/> when the benchmark can run with them.</summary>
    public string? Problem()
    {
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

        return null;
    }
}
