namespace GrainWire.Bench;

/// <summary>What <c>drops</c> was asked for.</summary>
/// <param name="Players">Connections, half on each gateway.</param>
/// <param name="Members">Players in every room.</param>
/// <param name="RoomsPerPlayer">Rooms every player is in.</param>
/// <param name="DropSeconds">How long a dropped player stays away before it reconnects.</param>
/// <param name="DropFraction">The fraction of the players that drop, once each, in a run with drops.</param>
/// <param name="Seconds">How long each run sends commands; its counters cover this span.</param>
/// <param name="PeriodMs">Milliseconds between two commands of one room.</param>
/// <param name="Runs">How many pairs (a run with drops and its control) are made, each run in fresh server processes.</param>
/// <param name="GcAdaptationOff">Starts the servers with <c>DOTNET_GCDynamicAdaptationMode=0</c>, for bytes allocated.</param>
/// <param name="Out">A file the report is also written to.</param>
public sealed record DropsOptions(
    int Players = 2000,
    int Members = 2,
    int RoomsPerPlayer = 1,
    int DropSeconds = 5,
    double DropFraction = 0.1,
    int Seconds = 60,
    int PeriodMs = 5000,
    int Runs = 3,
    bool GcAdaptationOff = false,
    string? Out = null)
{
    /// <summary>The most rooms one connection may be in (the gateway's <c>MaxRoomsPerConnection</c>).</summary>
    public const int MaxRoomsPerPlayer = 20;

    /// <summary>Rooms in a run.</summary>
    public int Rooms => Players / Members * RoomsPerPlayer;

    /// <summary>Players that drop in a run with drops.</summary>
    public int Drops => (int)Math.Round(Players * DropFraction);

    /// <summary>Outbound ports a run takes: every player, and a new connection for every drop.</summary>
    public int Connections => Players + Drops;

    /// <summary>
    /// The earliest a drop happens: after every room has had its first command, so that every player has a place in
    /// its rooms' history, and never in the first 5 seconds.
    /// </summary>
    public TimeSpan WindowStart => TimeSpan.FromMilliseconds(Math.Max(5000, PeriodMs + 1000));

    /// <summary>The latest a drop happens: early enough that its rejoin is over well before the counters are read.</summary>
    public TimeSpan WindowEnd => TimeSpan.FromSeconds(Seconds - DropSeconds - 10);

    /// <summary>What is wrong with these options, or <see langword="null"/> when the benchmark can run with them.</summary>
    public string? Problem()
    {
        if (Players < 2 || Players % 2 != 0)
        {
            return "--players must be an even number, at least 2: half of them are on each gateway.";
        }

        if (Members < 2 || Members > Players || Players % Members != 0)
        {
            return "--members must be at least 2, at most --players, and divide --players: every room is full.";
        }

        if (RoomsPerPlayer is < 1 or > MaxRoomsPerPlayer)
        {
            return $"--rooms-per-player must be from 1 to {MaxRoomsPerPlayer}.";
        }

        if (DropFraction is < 0 or > 1 || double.IsNaN(DropFraction))
        {
            return "--drop-fraction must be from 0 to 1.";
        }

        if (DropSeconds < 1 || PeriodMs < 1 || Runs < 1)
        {
            return "--drop-seconds, --period-ms and --runs must be at least 1.";
        }

        if (WindowEnd <= WindowStart)
        {
            return $"--seconds is too short: drops of {DropSeconds} s need it above {(WindowStart.TotalSeconds + DropSeconds + 10):F0}.";
        }

        return null;
    }
}
