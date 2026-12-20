using GrainWire;

namespace ChessFromScratch.Contracts;

// What travels between the chess room and its clients, declared once. The server's room, the Blazor client and the
// browser client all work from this file: a name or a shape that does not match it fails their build.
// On the wire these are JSON with camelCase names.

/// <summary>
/// The chess room: two players and any number of people who watch.
/// </summary>
[RoomContract("chess", View = typeof(GameView))]
public interface IChessRoom
{
    /// <summary>
    /// Plays a move. Only the player whose turn it is may send it.
    /// </summary>
    [RoomCommand("move")]
    Task Move(MoveRequest request);

    /// <summary>
    /// Gives up the game. Only the two players may send it.
    /// </summary>
    [RoomCommand("resign")]
    Task Resign();

    /// <summary>
    /// The second player sat down and white's clock started.
    /// </summary>
    [RoomEvent("started")]
    void Started(StartedEvent data);

    /// <summary>
    /// A move was played.
    /// </summary>
    [RoomEvent("moved")]
    void Moved(MovedEvent data);

    /// <summary>
    /// The game is over.
    /// </summary>
    [RoomEvent("finished")]
    void Finished(FinishedEvent data);
}

/// <summary>
/// The whole game as the server sends it in a snapshot: after joining, after a reconnect, and after catching up.
/// </summary>
/// <param name="Fen">The position, in Forsyth-Edwards notation.</param>
/// <param name="Turn">The side to move: "white" or "black".</param>
/// <param name="Check">True when the side to move is in check.</param>
/// <param name="Status">"waiting", "playing" or "finished".</param>
/// <param name="White">The player with the white pieces, or null while the seat is empty.</param>
/// <param name="Black">The player with the black pieces, or null while the seat is empty.</param>
/// <param name="Moves">The moves so far, in standard algebraic notation.</param>
/// <param name="LastFrom">The square the last move left.</param>
/// <param name="LastTo">The square the last move went to.</param>
/// <param name="WhiteMs">The time white has left, in milliseconds, as of <paramref name="TurnStartedAt"/>.</param>
/// <param name="BlackMs">The time black has left, in milliseconds, as of <paramref name="TurnStartedAt"/>.</param>
/// <param name="InitialMs">The time each player started with, in milliseconds.</param>
/// <param name="TurnStartedAt">When the clock of the side to move started. Null when no clock runs.</param>
/// <param name="Result">The winner ("white" or "black") or "draw". Null until the game is over.</param>
/// <param name="Reason">Why the game ended, such as "checkmate" or "timeout".</param>
/// <param name="ServerNow">The server's time when it made the snapshot, to run the clocks against.</param>
public sealed record GameView(
    string Fen,
    string Turn,
    bool Check,
    string Status,
    string? White,
    string? Black,
    List<string> Moves,
    string? LastFrom,
    string? LastTo,
    long WhiteMs,
    long BlackMs,
    long InitialMs,
    DateTimeOffset? TurnStartedAt,
    string? Result,
    string? Reason,
    DateTimeOffset ServerNow);

/// <summary>
/// The payload of the <c>move</c> command.
/// </summary>
/// <param name="From">The square the piece is on, such as "e2".</param>
/// <param name="To">The square it goes to.</param>
/// <param name="Promotion">The piece a pawn becomes on the last rank: "q", "r", "b" or "n".</param>
public sealed record MoveRequest(string From, string To, string? Promotion = null);

/// <summary>
/// The second player sat down and white's clock started.
/// </summary>
public sealed record StartedEvent(string White, string Black, DateTimeOffset At);

/// <summary>
/// A move was played. It carries the new position, so a client never works out a position itself.
/// </summary>
public sealed record MovedEvent(
    string From,
    string To,
    string San,
    string Fen,
    string Turn,
    bool Check,
    long WhiteMs,
    long BlackMs,
    DateTimeOffset At);

/// <summary>
/// The game is over.
/// </summary>
public sealed record FinishedEvent(string Result, string Reason, long WhiteMs, long BlackMs);

/// <summary>
/// The options sent when a game is created.
/// </summary>
public sealed record CreateGameOptions(int? Minutes);

/// <summary>
/// The names of the roles in a game.
/// </summary>
public static class Seats
{
    public const string White = "white";
    public const string Black = "black";
    public const string Spectator = "spectator";

    public static string Opponent(string seat) => seat == White ? Black : White;
}

/// <summary>
/// The names of the stages of a game.
/// </summary>
public static class GameStatus
{
    public const string Waiting = "waiting";
    public const string Playing = "playing";
    public const string Finished = "finished";
}
