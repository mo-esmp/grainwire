using System.Text.Json;

namespace GrainWire.Rules.Internal;

/// <summary>
/// The views in a <see cref="RulesRoomState"/>: what each player sees in a snapshot. A decision that sets views
/// replaces them all.
/// </summary>
internal static class RulesViews
{
    /// <summary>The key of the view of everyone without one of their own.</summary>
    public const string EveryoneElse = "*";

    /// <summary>
    /// Copies the views out of a decision that sets them.
    /// </summary>
    /// <param name="decision">A checked decision with <see cref="RulesDecision.SetsViews"/>.</param>
    /// <returns>The views, each an exact copy of the decision's bytes, in the decision's order; empty when it has none.</returns>
    public static RulesView[] CopyOf(RulesDecision decision)
    {
        List<RulesView> views = [];
        if (decision.Views.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty view in decision.Views.EnumerateObject())
            {
                // A null view is no view; and with the state as the public view, '*' would never be read.
                if (view.Value.ValueKind == JsonValueKind.Null || (decision.StateIsPublicView && view.Name == EveryoneElse))
                {
                    continue;
                }

                views.Add(new RulesView { Player = view.Name, Json = RulesDecision.Copy(view.Value) });
            }
        }

        return [.. views];
    }

    /// <summary>
    /// The view of one player: their own, else the state when it is the public view, else everyone else's.
    /// </summary>
    /// <param name="state">The room's state.</param>
    /// <param name="viewer">The player.</param>
    /// <returns>The view (UTF-8 JSON), or null for none.</returns>
    public static byte[]? ViewOf(this RulesRoomState state, string viewer) =>
        Find(state.Views, viewer) ?? (state.StateIsPublicView ? state.State : Find(state.Views, EveryoneElse));

    // A scan: a snapshot is rare next to a command, and the views are at most one for each member. The decision was
    // refused if it named a player twice, so the first match is the only one.
    private static byte[]? Find(RulesView[]? views, string player)
    {
        if (views is null)
        {
            return null;
        }

        foreach (RulesView view in views)
        {
            if (string.Equals(view.Player, player, StringComparison.Ordinal))
            {
                return view.Json;
            }
        }

        return null;
    }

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
            bool match = IsField(ref reader, field);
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

    private static bool IsField(ref Utf8JsonReader reader, string field)
    {
        try
        {
            return reader.ValueTextEquals(field);
        }
        catch (InvalidOperationException)
        {
            // The name has an escape that is half of a surrogate pair, which is valid JSON and no text: another field.
            return false;
        }
    }
}
