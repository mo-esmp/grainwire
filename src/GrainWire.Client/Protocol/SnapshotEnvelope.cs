using System.Text.Json;

namespace GrainWire.Client.Protocol;

/// <summary>A baseline: the room's state as this player may see it, and the stream position it corresponds to.</summary>
public sealed record SnapshotEnvelope : InboxEnvelope
{
    /// <summary>The room incarnation (<c>ri</c>).</summary>
    public required string Incarnation { get; init; }

    /// <summary>The stream epoch (<c>se</c>).</summary>
    public required string Epoch { get; init; }

    /// <summary>The <c>seq</c> this snapshot corresponds to (<c>at</c>). The next event after it has <c>seq = at + 1</c>.</summary>
    public required long At { get; init; }

    /// <summary>The view (<c>d</c>). <see cref="JsonValueKind.Undefined"/> when the room has none.</summary>
    public JsonElement Data { get; init; }

    public required IReadOnlyList<Member> Members { get; init; }

    /// <summary>This player's own membership.</summary>
    public required Member You { get; init; }

    /// <summary>
    /// The position of the room's newest kept event when the snapshot was made (<c>h</c>). Null when the room has
    /// kept none.
    /// </summary>
    public long? History { get; init; }

    /// <summary>
    /// The history position the catch-up was computed from (<c>after</c>): the one this client sent. Null when the
    /// room was not told where the client is.
    /// </summary>
    public long? After { get; init; }

    /// <summary>The kept events sent to this player after <see cref="After"/> (<c>missed</c>), oldest first.</summary>
    public IReadOnlyList<HistoryEvent> Missed { get; init; } = [];

    /// <summary>
    /// True (<c>gap</c>) when kept events between <see cref="After"/> and the first of <see cref="Missed"/> may exist
    /// and are not in this snapshot.
    /// </summary>
    public bool Gap { get; init; }

    /// <summary>How many bytes the message has as JSON.</summary>
    public int Size { get; init; }
}
