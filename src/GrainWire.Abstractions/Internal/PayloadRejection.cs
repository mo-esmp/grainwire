namespace GrainWire.Internal;

/// <summary>
/// Words the rejection of a payload that a serializer could not read.
/// </summary>
internal static class PayloadRejection
{
    /// <summary>
    /// How many characters of the serializer's message go to the client. A client can make that message long: for a
    /// dictionary System.Text.Json repeats the key it was sent. A reply over the gateway's limit is never delivered,
    /// so the client would not learn that it was rejected, and would send the same data again.
    /// </summary>
    public const int MaxDetailLength = 500;

    /// <summary>
    /// The reason for the client. Never throws, whatever the serializer's exception does.
    /// </summary>
    /// <param name="what">What could not be read, as a sentence without its full stop.</param>
    /// <param name="failure">The serializer's exception.</param>
    /// <returns>The sentence with the serializer's message, cut when it is long, or by itself when there is none.</returns>
    public static string Reason(string what, Exception failure)
    {
        string? detail;
        try
        {
            detail = failure.Message;
        }
        catch (Exception)
        {
            // A custom serializer's exception may throw here. The client is told without the detail.
            detail = null;
        }

        if (string.IsNullOrEmpty(detail))
        {
            return what + ".";
        }

        if (detail.Length <= MaxDetailLength)
        {
            return what + ": " + detail;
        }

        // Not between the two halves of a character.
        int length = char.IsHighSurrogate(detail[MaxDetailLength - 1]) ? MaxDetailLength - 1 : MaxDetailLength;
        return string.Concat(what, ": ", detail.AsSpan(0, length), "…");
    }
}
