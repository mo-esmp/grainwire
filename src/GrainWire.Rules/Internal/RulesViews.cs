using System.Text.Json;

namespace GrainWire.Rules.Internal;

/// <summary>
/// The views of one decision: what each player sees in a snapshot. Never changed once made; a decision that sets
/// views replaces the whole object.
/// </summary>
[GenerateSerializer, Immutable]
internal sealed class RulesViews
{
    /// <summary>The key of the view of everyone without one of their own.</summary>
    public const string EveryoneElse = "*";

    /// <summary>The views by player id (UTF-8 JSON), with <see cref="EveryoneElse"/> for everyone else.</summary>
    [Id(0)]
    public required Dictionary<string, byte[]> ByViewer { get; init; }

    /// <summary>True: a player without a view of their own sees the state itself, and <see cref="EveryoneElse"/> is not kept.</summary>
    [Id(1)]
    public bool StateIsPublicView { get; init; }

    /// <summary>The top-level field of a view that is set to the room's clock when a snapshot is sent, or null.</summary>
    [Id(2)]
    public string? ClockField { get; init; }

    /// <summary>
    /// Copies the views out of a decision that sets them.
    /// </summary>
    /// <param name="decision">A checked decision with <see cref="RulesDecision.SetsViews"/>.</param>
    /// <returns>The views, each an exact copy of the decision's bytes.</returns>
    public static RulesViews From(RulesDecision decision)
    {
        Dictionary<string, byte[]> byViewer = new(StringComparer.Ordinal);
        if (decision.Views.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty view in decision.Views.EnumerateObject())
            {
                // A null view is no view; and with the state as the public view, '*' would never be read.
                if (view.Value.ValueKind == JsonValueKind.Null || (decision.StateIsPublicView && view.Name == EveryoneElse))
                {
                    continue;
                }

                byViewer[view.Name] = RulesDecision.Copy(view.Value);
            }
        }

        return new RulesViews { ByViewer = byViewer, StateIsPublicView = decision.StateIsPublicView, ClockField = decision.ClockField };
    }

    /// <summary>
    /// The view of one player: their own, else the state when it is the public view, else everyone else's.
    /// </summary>
    /// <param name="viewer">The player.</param>
    /// <param name="state">The stored state.</param>
    /// <returns>The view (UTF-8 JSON), or null for none.</returns>
    public byte[]? For(string viewer, byte[]? state) =>
        ByViewer.TryGetValue(viewer, out byte[]? own) ? own
        : StateIsPublicView ? state
        : ByViewer.GetValueOrDefault(EveryoneElse);

    /// <summary>
    /// Sets the top-level field <paramref name="field"/> of a view to <paramref name="now"/>, if the view is an object
    /// that has it. One pass of a reader finds the field; the bytes around it are copied once into the result.
    /// </summary>
    /// <param name="view">The view (UTF-8 JSON).</param>
    /// <param name="field">The field's name.</param>
    /// <param name="now">The time to write, as System.Text.Json writes a <see cref="DateTimeOffset"/>.</param>
    /// <returns>A new array with the field set, or <paramref name="view"/> itself when there is no such field.</returns>
    public static byte[] WithClock(byte[] view, string field, DateTimeOffset now)
    {
        Utf8JsonReader reader = new(view);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return view;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool match = reader.ValueTextEquals(field);
            reader.Read();
            long start = reader.TokenStartIndex;
            reader.Skip();
            if (!match)
            {
                continue;
            }

            long end = reader.BytesConsumed;
            byte[] value = JsonSerializer.SerializeToUtf8Bytes(now);
            byte[] result = new byte[view.Length - (end - start) + value.Length];
            view.AsSpan(0, (int)start).CopyTo(result);
            value.CopyTo(result.AsSpan((int)start));
            view.AsSpan((int)end).CopyTo(result.AsSpan((int)start + value.Length));
            return result;
        }

        return view;
    }
}

/// <summary>
/// A departure waiting to be sent to the rules service as a <c>left</c> input.
/// </summary>
/// <param name="Player">The player who left.</param>
/// <param name="Reason"><c>grace-expired</c> or <c>removed</c>.</param>
[GenerateSerializer, Immutable]
internal sealed record PendingDeparture([property: Id(0)] string Player, [property: Id(1)] string Reason);
