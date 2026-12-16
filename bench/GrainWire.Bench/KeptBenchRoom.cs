namespace GrainWire.Bench;

/// <summary>
/// A "say" of the room <c>drops</c> uses. <c>Ts</c> is the sender's clock when it published. <c>Mark</c> names the
/// dropped player that the event is sent for, right after its reconnect; it is null in the rooms' ordinary traffic.
/// </summary>
public sealed record KeptMessage(long Ts, string? Pad, string? Mark);

/// <summary>
/// The room of <c>drops</c>: <see cref="BenchRoom"/>, except that it keeps its events, as a chat room does, so that a
/// member who comes back gets what it missed in its snapshot's catch-up.
/// </summary>
[RoomType("bench-kept")]
public sealed class KeptBenchRoom : RoomGrain<BenchState>
{
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        int bytes = Math.Clamp(context.Options.As<BenchCreateOptions>()?.SnapshotBytes ?? 0, 0, 1_000_000);
        State.Blob = new string('s', bytes);
        return Task.FromResult(CreateResult.Allow());
    }

    [OnMessage("say")]
    public void Say(PlayerId player, KeptMessage message)
    {
        State.Events++;
        Broadcast("said", message, keep: true);
    }
}
