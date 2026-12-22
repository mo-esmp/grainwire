namespace GrainWire.Internal;

/// <summary>
/// What a log line about a room logs in place of an exception when the host does not write ids (see
/// <see cref="LogIds.Exception(System.Exception?, RoomAddress)"/>): the original's type name, message, stack trace and
/// text, with the room's id replaced in each, laid out as the original's text was (its type name, its message, its inner
/// exceptions and its stack). Its own type is this one, and it carries nothing else of the original: no
/// <see cref="Exception.Data"/>, no inner exception and none of the original type's own properties, so that a structured
/// log that writes them finds no id there either.
/// </summary>
internal sealed class RedactedException : Exception
{
    private readonly string _text;
    private readonly string? _stackTrace;

    /// <summary>Creates the stand-in.</summary>
    /// <param name="originalType">The full name of the original's type.</param>
    /// <param name="message">The original's message, with the id replaced.</param>
    /// <param name="text">The original's <see cref="Exception.ToString"/>, with the id replaced.</param>
    /// <param name="stackTrace">The original's stack trace, with the id replaced.</param>
    /// <param name="hResult">The original's <see cref="Exception.HResult"/>.</param>
    public RedactedException(string originalType, string message, string text, string? stackTrace, int hResult)
        : base(message)
    {
        OriginalType = originalType;
        _text = text;
        _stackTrace = stackTrace;
        HResult = hResult;
    }

    /// <summary>The full name of the type of the exception this one stands for.</summary>
    public string OriginalType { get; }

    /// <inheritdoc />
    public override string? StackTrace => _stackTrace;

    /// <inheritdoc />
    public override string ToString() => _text;
}
