using System.Text.Json.Serialization;

namespace GrainWire.Tests.Support;

// A room with a contract, for the tests of both clients. The test host compiles this file too, and its build writes
// the contract as TypeScript to clients/ts/test/generated/contracts.ts, which the TypeScript tests use and
// RoomContractTypeScriptTests compares with what the generator writes.

/// <summary>
/// What members of a scoreboard say to each other, apart from the scores. The scoreboard's contract inherits it.
/// </summary>
public interface IScoreboardChat
{
    /// <summary>
    /// Tells the other members how the sender feels. Nothing answers it.
    /// </summary>
    [RoomCommand("cheer")]
    void Cheer(CheerRequest request);

    /// <summary>
    /// A member cheered.
    /// </summary>
    [RoomEvent("cheered")]
    void Cheered(Cheered cheered);
}

/// <summary>
/// The contract of the scoreboard room: members add points to their own score.
/// </summary>
[RoomContract("scoreboard", View = typeof(ScoreboardView))]
public interface IScoreboardRoom : IScoreboardChat
{
    /// <summary>
    /// Adds points to the sender's score, and answers with the new score.
    /// </summary>
    [RoomCommand("add-points")]
    Task<ScoreChange> AddPoints(AddPointsRequest request);

    /// <summary>
    /// Looks up one player's score. Null when the player has none.
    /// </summary>
    [RoomCommand("find")]
    Task<PlayerScore?> Find(string player);

    /// <summary>
    /// Sets every score back to zero.
    /// </summary>
    [RoomCommand("reset")]
    Task Reset();

    /// <summary>
    /// A member's score changed.
    /// </summary>
    [RoomEvent("points-added")]
    void PointsAdded(ScoreChange change);

    /// <summary>
    /// Every score is zero again. It has the wire name of the command that causes it.
    /// </summary>
    [RoomEvent("reset")]
    void WasReset();
}

/// <summary>
/// The medal a score earns. Sent as a number.
/// </summary>
public enum Medal
{
    None,
    Bronze,
    Silver,
    Gold,
}

/// <summary>
/// How a cheer sounds. Sent by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<Mood>))]
public enum Mood
{
    Happy,
    Wild,
}

/// <summary>
/// The payload of <c>add-points</c>.
/// </summary>
/// <param name="Points">How many points to add: more than zero.</param>
/// <param name="Note">A remark that goes out with the change.</param>
public sealed record AddPointsRequest(int Points, string? Note = null);

/// <summary>
/// One player's score.
/// </summary>
/// <param name="Player">The player.</param>
/// <param name="Points">Their points.</param>
/// <param name="Medal">The medal the points earn.</param>
public sealed record PlayerScore(string Player, int Points, Medal Medal);

/// <summary>
/// A change of one player's score.
/// </summary>
/// <param name="Score">The score after the change.</param>
/// <param name="Added">The points that were added.</param>
/// <param name="Note">The remark sent with the points, if any.</param>
/// <param name="At">When the room applied it.</param>
public sealed record ScoreChange(PlayerScore Score, int Added, string? Note, DateTimeOffset At);

/// <summary>
/// The payload of <c>cheer</c>.
/// </summary>
/// <param name="Mood">How it sounds.</param>
/// <param name="Times">How often.</param>
public sealed record CheerRequest(Mood Mood, int Times = 1);

/// <summary>
/// A cheer, as the other members get it.
/// </summary>
public sealed class Cheered
{
    /// <summary>
    /// Who cheered.
    /// </summary>
    [JsonPropertyName("from")]
    public required string Player { get; init; }

    /// <summary>
    /// How it sounds.
    /// </summary>
    public required Mood Mood { get; init; }

    /// <summary>
    /// How often.
    /// </summary>
    public int Times { get; init; }

    /// <summary>
    /// Never sent.
    /// </summary>
    [JsonIgnore]
    public string Internal { get; init; } = "";
}

/// <summary>
/// What a member sees of the scoreboard.
/// </summary>
/// <param name="Scores">Every score, by player.</param>
/// <param name="Ranking">The scores, best first.</param>
/// <param name="LastChange">When a score last changed. Null before the first change.</param>
/// <param name="Viewer">The player the view was made for.</param>
public sealed record ScoreboardView(
    Dictionary<string, int> Scores, List<PlayerScore> Ranking, DateTimeOffset? LastChange, string Viewer);

[GenerateSerializer]
public sealed class ScoreboardState
{
    [Id(0)] public Dictionary<string, int> Scores { get; set; } = [];

    [Id(1)] public DateTimeOffset? LastChange { get; set; }
}

/// <summary>
/// The scoreboard room. Its handlers are checked against <see cref="IScoreboardRoom"/> when this file is compiled, and
/// its events are sent with the methods generated from that contract.
/// </summary>
[RoomType("scoreboard")]
[ImplementsContract(typeof(IScoreboardRoom))]
public sealed partial class ScoreboardRoom : RoomGrain<ScoreboardState>
{
    [OnMessage("add-points")]
    public ScoreChange AddPoints(PlayerId player, AddPointsRequest request)
    {
        if (request.Points <= 0)
        {
            Reject("Add at least one point.", "no-points");
        }

        int points = State.Scores.GetValueOrDefault(player.Value) + request.Points;
        State.Scores[player.Value] = points;
        DateTimeOffset now = Now;
        State.LastChange = now;
        ScoreChange change = new(Score(player.Value, points), request.Points, request.Note, now);
        BroadcastPointsAdded(change);
        return change;
    }

    [OnMessage("find")]
    public Task<PlayerScore?> Find(string player) =>
        Task.FromResult(State.Scores.TryGetValue(player, out int points) ? Score(player, points) : null);

    [OnMessage("reset")]
    public void Reset()
    {
        State.Scores.Clear();
        State.LastChange = Now;
        BroadcastWasReset();
    }

    [OnMessage("cheer")]
    public void Cheer(PlayerId player, CheerRequest request)
    {
        Cheered cheered = new() { Player = player.Value, Mood = request.Mood, Times = request.Times };
        foreach (RoomMember member in Members)
        {
            if (member.Player != player)
            {
                SendCheeredTo(member.Player, cheered);
            }
        }
    }

    protected override object GetSnapshot(PlayerId viewer) => new ScoreboardView(
        new Dictionary<string, int>(State.Scores),
        [.. State.Scores.OrderByDescending(score => score.Value).ThenBy(score => score.Key, StringComparer.Ordinal).Select(score => Score(score.Key, score.Value))],
        State.LastChange,
        viewer.Value);

    private static PlayerScore Score(string player, int points) => new(player, points, points switch
    {
        >= 30 => Medal.Gold,
        >= 20 => Medal.Silver,
        >= 10 => Medal.Bronze,
        _ => Medal.None,
    });
}
