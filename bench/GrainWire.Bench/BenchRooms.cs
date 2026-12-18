namespace GrainWire.Bench;

[GenerateSerializer]
public sealed class BenchState
{
    /// <summary>Padding that makes the snapshot (and the saved state) as large as the workload asks for.</summary>
    [Id(0)] public string Blob { get; set; } = "";
    [Id(1)] public long Events { get; set; }
}

public sealed record BenchCreateOptions(int SnapshotBytes);

/// <summary><c>Ts</c> is the sender's clock when it published; receivers use it to measure delivery latency.</summary>
public sealed record BenchMessage(long Ts, string? Pad);

/// <summary>
/// The room both workloads use: a command changes the state and broadcasts one event to every member. The command
/// <c>fail</c> always throws, as a room with a bug does, for <c>run --failing</c>.
/// </summary>
[RoomType("bench")]
public sealed class BenchRoom : RoomGrain<BenchState>
{
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        int bytes = Math.Clamp(context.Options.As<BenchCreateOptions>()?.SnapshotBytes ?? 0, 0, 1_000_000);
        State.Blob = new string('s', bytes);
        return Task.FromResult(CreateResult.Allow());
    }

    [OnMessage("say")]
    public void Say(PlayerId player, BenchMessage message)
    {
        State.Events++;
        Broadcast("said", message);
    }

    /// <summary>Throws, so that the command fails and the silo records a problem of the room.</summary>
    /// <exception cref="InvalidOperationException">Always.</exception>
    [OnMessage("fail")]
    public void Fail(PlayerId player) => throw new InvalidOperationException($"The benchmark's command 'fail' fails on purpose, for {player}.");
}
