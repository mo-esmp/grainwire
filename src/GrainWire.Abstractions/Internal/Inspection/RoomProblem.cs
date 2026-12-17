namespace GrainWire.Internal;

/// <summary>
/// Something in a room that its developer or an operator should look at, as the silo keeps it. At most
/// <see cref="MaxCharacters"/> characters in all its strings, so that the silo's <see cref="ProblemLog"/> stays within
/// its bound however large an exception or an id is. Make one with <see cref="Create"/>.
/// </summary>
[GenerateSerializer, Immutable]
internal sealed record RoomProblem
{
    /// <summary>The most characters a problem holds, in all its strings together.</summary>
    public const int MaxCharacters = 4_000;

    /// <summary>The most characters of the exception's message that a problem holds.</summary>
    public const int MaxMessage = 500;

    /// <summary>What is kept as the message of an exception whose message cannot be read.</summary>
    public const string UnreadableMessage = "(The exception's message could not be read.)";

    /// <summary>When it happened.</summary>
    [Id(0)] public DateTimeOffset At { get; init; }

    /// <summary>What went wrong.</summary>
    [Id(1)] public ProblemKind Kind { get; init; }

    /// <summary>The room type name.</summary>
    [Id(2)] public string RoomType { get; init; } = "";

    /// <summary>The room's id.</summary>
    [Id(3)] public string RoomId { get; init; } = "";

    /// <summary>The room's incarnation, or null when the room had none yet.</summary>
    [Id(4)] public string? Incarnation { get; init; }

    /// <summary>The command, hook or call that failed.</summary>
    [Id(5)] public string Name { get; init; } = "";

    /// <summary>The player whose request it was, or null when there was none.</summary>
    [Id(6)] public string? Player { get; init; }

    /// <summary>The full name of the exception's type.</summary>
    [Id(7)] public string ExceptionType { get; init; } = "";

    /// <summary>The exception's message, cut to <see cref="MaxMessage"/> characters.</summary>
    [Id(8)] public string Message { get; init; } = "";

    /// <summary>The exception's stack trace, cut to what is left of <see cref="MaxCharacters"/>; empty when it had none.</summary>
    [Id(9)] public string StackTrace { get; init; } = "";

    /// <summary>
    /// Makes a problem of an exception, cut to its bound. The strings are kept in the order of what says most of the
    /// problem: the room type, the name, the exception's type, the incarnation, the message, the room's id and the
    /// player, which clients choose, and last the stack trace, which gets what is left. Never throws for the exception:
    /// a message or stack trace that cannot be read is replaced.
    /// </summary>
    /// <param name="at">When it happened.</param>
    /// <param name="kind">What went wrong.</param>
    /// <param name="roomType">The room type name.</param>
    /// <param name="roomId">The room's id.</param>
    /// <param name="incarnation">The room's incarnation, or null.</param>
    /// <param name="name">The command, hook or call that failed.</param>
    /// <param name="player">The player whose request it was, or null.</param>
    /// <param name="exception">The exception.</param>
    /// <returns>The problem.</returns>
    public static RoomProblem Create(DateTimeOffset at, ProblemKind kind, string roomType, string roomId, string? incarnation,
        string name, string? player, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(roomType);
        ArgumentNullException.ThrowIfNull(roomId);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(exception);
        Type type = exception.GetType();
        int left = MaxCharacters;
        string cutType = Cut(roomType, ref left);
        string cutName = Cut(name, ref left);
        string exceptionType = Cut(type.FullName ?? type.Name, ref left);
        string? cutIncarnation = incarnation is null ? null : Cut(incarnation, ref left);
        int messageRoom = Math.Min(left, MaxMessage);
        string message = Cut(MessageOf(exception), ref messageRoom);
        left -= message.Length;
        string cutId = Cut(roomId, ref left);
        string? cutPlayer = player is null ? null : Cut(player, ref left);
        string stackTrace = Cut(StackTraceOf(exception), ref left);
        return new RoomProblem
        {
            At = at,
            Kind = kind,
            RoomType = cutType,
            RoomId = cutId,
            Incarnation = cutIncarnation,
            Name = cutName,
            Player = cutPlayer,
            ExceptionType = exceptionType,
            Message = message,
            StackTrace = stackTrace,
        };
    }

    // An exception's message and stack trace are virtual: an app's exception may throw from either.
    private static string MessageOf(Exception exception)
    {
        try
        {
            return exception.Message ?? "";
        }
        catch (Exception)
        {
            return UnreadableMessage;
        }
    }

    private static string StackTraceOf(Exception exception)
    {
        try
        {
            return exception.StackTrace ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// Takes at most <paramref name="left"/> characters of <paramref name="text"/>, and counts them off. A character
    /// that takes two UTF-16 units is never cut in two.
    /// </summary>
    private static string Cut(string text, ref int left)
    {
        int length = Math.Min(text.Length, left);
        if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        left -= length;
        return length == text.Length ? text : text[..length];
    }
}
