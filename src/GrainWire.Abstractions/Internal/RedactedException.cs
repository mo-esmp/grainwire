namespace GrainWire.Internal;

/// <summary>
/// What a log line logs in place of an exception whose text holds a room's id (see <see cref="LogIds.Exception(System.Exception?, RoomAddress)"/>):
/// its text is the original's, with the id replaced, laid out the same way (the original's type name, its message,
/// its inner exceptions and its stack). Its own type is this one, and it carries none of the original's other
/// properties, so a structured log that reads them does not find the id there either.
/// </summary>
internal sealed class RedactedException : Exception
{
    private readonly string _text;
    private readonly string? _stackTrace;

    /// <summary>Creates the stand-in.</summary>
    /// <param name="original">The exception it stands for; only its <see cref="Exception.HResult"/> is kept.</param>
    /// <param name="message">The original's message, with the id replaced.</param>
    /// <param name="text">The original's <see cref="Exception.ToString"/>, with the id replaced.</param>
    /// <param name="stackTrace">The original's stack trace, with the id replaced.</param>
    public RedactedException(Exception original, string message, string text, string? stackTrace)
        : base(message)
    {
        _text = text;
        _stackTrace = stackTrace;
        HResult = original.HResult;
    }

    /// <inheritdoc />
    public override string? StackTrace => _stackTrace;

    /// <inheritdoc />
    public override string ToString() => _text;
}
