using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GrainWire.Internal;

namespace GrainWire.Dashboard.Internal;

/// <summary>
/// The JSON of the dashboard's API, version 1 (design 6.8): names in camelCase, enums as kebab-case strings, times in
/// ISO 8601 in UTC, a silo as its parsable address. Made from the inspector's answers without changing their meaning.
/// </summary>
internal static class ApiModels
{
    /// <summary>
    /// The options of every answer, the app's own JSON options aside. The depth leaves room for a state that was read
    /// with <see cref="StateDepth"/> under the answer's own levels.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        MaxDepth = StateDepth + 16,

        // Text beyond ASCII as it is: the default encoder writes each such character as \uXXXX, which makes a state of
        // Persian or Chinese text about three times as long. Leaving HTML's characters unescaped too is safe here: every
        // answer is application/json or application/problem+json with nosniff, so no browser reads it as HTML, and the
        // page puts what it reads into the document only as text (textContent), never as markup.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>How deep a room's state may be to be shown: the default of <see cref="JsonDocumentOptions.MaxDepth"/>.</summary>
    private const int StateDepth = 64;

    private static readonly JsonDocumentOptions s_state = new() { MaxDepth = StateDepth };

    /// <summary>The answer of <c>overview</c>.</summary>
    public static ApiOverview Overview(string cluster, ClusterOverview overview) => new(
        cluster,
        [
            .. overview.Silos.Select(static silo => new ApiSilo(
                silo.Silo.ToParsableString(),
                silo.At.UtcDateTime,
                silo.Attention,
                silo.Commands,
                silo.Rejections,
                silo.Problems,
                [.. silo.Types.Select(static type => new ApiTypeCount(type.Type, type.Rooms, type.Online))],
                [.. silo.ByCommand.Select(static command => new ApiCommandCount(command.Type, command.Name, command.Count, command.Rejections, command.Failures, command.Milliseconds))])),
        ],
        Missing(overview.Missing));

    /// <summary>The answer of <c>rooms</c>.</summary>
    public static ApiRooms Rooms(ClusterRooms rooms) => new(rooms.Matched, [.. rooms.Rooms.Select(Room)], Missing(rooms.Missing));

    /// <summary>The answer of <c>problems</c>.</summary>
    public static ApiProblems Problems(ClusterProblems problems) =>
        new(problems.Matched, [.. problems.Problems.Select(Problem)], Missing(problems.Missing));

    /// <summary>
    /// The answer of <c>room?type=&amp;id=</c> for a room that was found. Its state is parsed here, so that only JSON is
    /// written into the answer: a state that is not JSON, as one of a serializer of another format, is
    /// <see cref="LookOutcome.StateFailed"/>, with why.
    /// </summary>
    public static ApiRoomDetails Room(RoomDetails details, MissingSilos missing, string logId)
    {
        ArgumentNullException.ThrowIfNull(details);
        LookOutcome look = details.Outcome;
        string? stateError = details.StateError;
        JsonElement? state = null;
        if (look == LookOutcome.Ok && details.State is { } bytes)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(bytes, s_state);
                state = document.RootElement.Clone();
            }
            catch (JsonException notJson)
            {
                look = LookOutcome.StateFailed;
                stateError = Cut("The state is not JSON: " + notJson.Message, RoomLook.MaxStateError);
            }
        }

        return new ApiRoomDetails(
            Room(details.Room),
            look,
            state,
            details.StateBytes,
            stateError,
            [.. details.Members.Select(static member => new ApiMember(member.Player, member.Role, member.Presence, member.JoinedAt.UtcDateTime, member.Connections))],
            details.MemberCount,
            [.. details.Deadlines.Select(static deadline => new ApiDeadline(deadline.Name, deadline.DueAt.UtcDateTime))],
            details.DeadlineCount,
            details.Truncated,
            details.KeptEvents,
            [.. details.Problems.Select(Problem)],
            logId,
            Missing(missing));
    }

    /// <summary>The silos missing from an answer.</summary>
    public static ApiMissing Missing(MissingSilos missing) => new(
        [.. missing.NoAnswer.Select(static silo => silo.ToParsableString())],
        [.. missing.OlderVersion.Select(static silo => silo.ToParsableString())]);

    private static ApiRoom Room(RoomRow row) => new(
        row.Type,
        row.Id,
        row.Silo.ToParsableString(),
        row.Incarnation,
        row.CreatedAt?.UtcDateTime,
        row.ActiveSince.UtcDateTime,
        row.Stored,
        row.Creating,
        row.Members,
        row.Online,
        row.Commands,
        row.Rejections,
        row.Problems,
        row.LastActivity?.UtcDateTime,
        row.Running is { } kind ? new ApiRunning(kind, row.RunningName, row.RunningMs / 1000.0) : null,
        row.Stuck,
        row is { LatestProblemKind: { } problemKind, LatestProblemAt: { } at } ? new ApiLatestProblem(problemKind, row.LatestProblemName, at.UtcDateTime) : null);

    private static ApiProblem Problem(RoomProblem problem) => new(
        problem.At.UtcDateTime,
        problem.Kind,
        problem.RoomType,
        problem.RoomId,
        problem.Incarnation,
        problem.Name,
        problem.Player,
        problem.ExceptionType,
        problem.Message,
        problem.StackTrace);

    /// <summary>At most <paramref name="max"/> characters of <paramref name="text"/>, never cutting a character of two UTF-16 units in two.</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        int length = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..length];
    }
}

/// <summary>The silos an answer lacks, by their parsable addresses; see <see cref="MissingSilos"/>.</summary>
internal sealed record ApiMissing(IReadOnlyList<string> NoAnswer, IReadOnlyList<string> OlderVersion);

/// <summary>The cluster at a glance: its id, each silo that answered, and the silos missing.</summary>
internal sealed record ApiOverview(string Cluster, IReadOnlyList<ApiSilo> Silos, ApiMissing Missing);

/// <summary>A silo's overview; see <see cref="SiloOverview"/>. The totals never go down while the silo runs.</summary>
internal sealed record ApiSilo(
    string Silo,
    DateTime At,
    int Attention,
    long Commands,
    long Rejections,
    long Problems,
    IReadOnlyList<ApiTypeCount> Types,
    IReadOnlyList<ApiCommandCount> ByCommand);

/// <summary>The rooms of one type on a silo, and their members online.</summary>
internal sealed record ApiTypeCount(string Type, int Rooms, int Online);

/// <summary>What the rooms of one type on a silo did with one command; see <see cref="CommandCount"/>.</summary>
internal sealed record ApiCommandCount(string Type, string Name, long Count, long Rejections, long Failures, double Milliseconds);

/// <summary>The list of rooms: how many matched on the silos that answered, the best of them, and the silos missing.</summary>
internal sealed record ApiRooms(int Matched, IReadOnlyList<ApiRoom> Rooms, ApiMissing Missing);

/// <summary>A room's summary; see <see cref="RoomRow"/>.</summary>
internal sealed record ApiRoom(
    string Type,
    string Id,
    string Silo,
    string? Incarnation,
    DateTime? CreatedAt,
    DateTime ActiveSince,
    bool Stored,
    bool Creating,
    int Members,
    int Online,
    long Commands,
    long Rejections,
    long Problems,
    DateTime? LastActivity,
    ApiRunning? Running,
    bool Stuck,
    ApiLatestProblem? LatestProblem);

/// <summary>What has a room's turn: its kind, the command's or deadline's name, and for how long, in seconds.</summary>
internal sealed record ApiRunning(TurnKind Kind, string? Name, double Seconds);

/// <summary>A room's latest problem, without its message or stack trace.</summary>
internal sealed record ApiLatestProblem(ProblemKind Kind, string? Name, DateTime At);

/// <summary>
/// A look into one room; see <see cref="RoomDetails"/>. <see cref="State"/> is the room's state as JSON itself, or
/// null unless <see cref="Look"/> is <c>ok</c>. <see cref="LogId"/> is what this host's log lines write for the room's
/// id (<see cref="GrainWireLogOptions"/>): the value that stands for it, or the id when the host writes ids.
/// </summary>
internal sealed record ApiRoomDetails(
    ApiRoom Room,
    LookOutcome Look,
    JsonElement? State,
    int StateBytes,
    string? StateError,
    IReadOnlyList<ApiMember> Members,
    int MemberCount,
    IReadOnlyList<ApiDeadline> Deadlines,
    int DeadlineCount,
    bool Truncated,
    long KeptEvents,
    IReadOnlyList<ApiProblem> Problems,
    string LogId,
    ApiMissing Missing);

/// <summary>A member of a room; see <see cref="MemberRow"/>.</summary>
internal sealed record ApiMember(string Player, string? Role, PresenceStatus Presence, DateTime JoinedAt, int Connections);

/// <summary>A deadline of a room.</summary>
internal sealed record ApiDeadline(string Name, DateTime DueAt);

/// <summary>The latest problems: how many the silos that answered keep matched, the latest of them, and the silos missing.</summary>
internal sealed record ApiProblems(int Matched, IReadOnlyList<ApiProblem> Problems, ApiMissing Missing);

/// <summary>A problem of a room; see <see cref="RoomProblem"/>. <see cref="Exception"/> is the exception's type.</summary>
internal sealed record ApiProblem(
    DateTime At,
    ProblemKind Kind,
    string Type,
    string Id,
    string? Incarnation,
    string Name,
    string? Player,
    string Exception,
    string Message,
    string StackTrace);

/// <summary>
/// An answer that is not the one asked for, as <c>application/problem+json</c> (RFC 9457): a question that is not valid,
/// a room that is not active or may be on a silo that did not answer, or a dashboard that is closed.
/// </summary>
internal sealed record ApiFailure(
    string Title,
    int Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApiMissing? Missing = null);
