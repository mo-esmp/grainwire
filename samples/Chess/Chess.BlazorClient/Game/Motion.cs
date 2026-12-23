namespace ChessFromScratch.BlazorClient.Game;

/// <summary>
/// What changed between two positions, so that the board can show it as movement.
/// </summary>
/// <param name="Slides">The squares a piece came to, and where it came from.</param>
/// <param name="Taken">The pieces that are gone, by the square they stood on.</param>
public sealed record Motion(IReadOnlyDictionary<string, string> Slides, IReadOnlyDictionary<string, Piece> Taken)
{
    public static readonly Motion None = new(new Dictionary<string, string>(), new Dictionary<string, Piece>());

    /// <summary>
    /// Pairs each piece that is new on its square with one of its kind that left another square.
    /// </summary>
    public static Motion Between(IReadOnlyDictionary<string, Piece> before, IReadOnlyDictionary<string, Piece> after)
    {
        List<KeyValuePair<string, Piece>> left = [.. before.Where(old => !Stands(after, old))];
        Dictionary<string, string> slides = [];
        foreach (KeyValuePair<string, Piece> arrived in after.Where(now => !Stands(before, now)))
        {
            Piece piece = arrived.Value;
            int index = left.FindIndex(old => old.Value == piece);
            if (index < 0)
            {
                // A pawn that was promoted has no piece of its new kind to come from.
                index = left.FindIndex(old => old.Value == new Piece(piece.Color, 'p'));
            }

            if (index >= 0)
            {
                slides[arrived.Key] = left[index].Key;
                left.RemoveAt(index);
            }
        }

        return new Motion(slides, new Dictionary<string, Piece>(left));
    }

    private static bool Stands(IReadOnlyDictionary<string, Piece> position, KeyValuePair<string, Piece> piece) =>
        position.TryGetValue(piece.Key, out Piece found) && found == piece.Value;
}
