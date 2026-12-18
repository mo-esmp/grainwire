using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;

namespace GrainWire.Tests;

/// <summary>The problems a silo keeps: how many, how large, and what is kept of an exception that is hard to read.</summary>
public sealed class ProblemLogTests
{
    private static readonly DateTimeOffset s_at = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static RoomProblem Problem(string type, string id, string message) => Problem(type, id, message, s_at);

    private static RoomProblem Problem(string type, string id, string message, DateTimeOffset at) =>
        RoomProblem.Create(at, ProblemKind.Command, type, id, "i1", "move", "alice", new InvalidOperationException(message));

    private static string[] Messages(IEnumerable<RoomProblem> problems) => [.. problems.Select(p => p.Message)];

    [Fact]
    public void The_silo_keeps_the_latest_1000_problems_and_10_of_one_room()
    {
        ProblemLog log = new();
        for (int i = 0; i < 15; i++)
        {
            log.Add(Problem("t", "a", $"a{i}"));
        }

        // One room that keeps failing pushes out only its own oldest.
        Assert.Equal(["a14", "a13", "a12", "a11", "a10", "a9", "a8", "a7", "a6", "a5"], Messages(log.OfRoom("t", "a")));
        Assert.Equal(10, log.Latest(null, 2_000).Count);

        // A thousand more from 200 rooms, five each, push out the oldest of the silo.
        for (int i = 0; i < 1_000; i++)
        {
            log.Add(Problem("u", $"r{i % 200}", $"u{i}"));
        }

        IReadOnlyList<RoomProblem> latest = log.Latest(null, 2_000);
        Assert.Equal(ProblemLog.Capacity, latest.Count);
        Assert.Equal("u999", latest[0].Message);
        Assert.Equal("u0", latest[^1].Message);
        Assert.Empty(log.OfRoom("t", "a"));
        Assert.Empty(log.Latest("t", 10));
        Assert.Equal(["u999", "u998", "u997"], Messages(log.Latest("u", 3)));
        Assert.Equal(["u999", "u799", "u599", "u399", "u199"], Messages(log.OfRoom("u", "r199")));
        Assert.Empty(log.Latest(null, 0));

        // The room that was pushed out can keep ten again, and each that comes pushes out the oldest of the silo.
        for (int i = 0; i < 12; i++)
        {
            log.Add(Problem("t", "a", $"b{i}"));
        }

        // The first ten pushed out u0 to u9; the last two pushed out the room's own b0 and b1.
        Assert.Equal(["b11", "b10", "b9", "b8", "b7", "b6", "b5", "b4", "b3", "b2"], Messages(log.OfRoom("t", "a")));
        Assert.Equal(ProblemLog.Capacity, log.Latest(null, 2_000).Count);
        Assert.Equal("u10", log.Latest(null, 2_000)[^1].Message);
        Assert.Equal(4, log.OfRoom("u", "r0").Count);
        Assert.Equal(5, log.OfRoom("u", "r10").Count);
    }

    /// <summary>
    /// A problem's time is taken before it is formatted and added, so two rooms can add theirs in the other order. The
    /// latest are the latest by time, also at both limits.
    /// </summary>
    [Fact]
    public void Problems_are_kept_by_their_time_whatever_order_they_arrive_in()
    {
        ProblemLog log = new();
        log.Add(Problem("t", "a", "late", s_at.AddSeconds(10)));
        log.Add(Problem("t", "b", "early", s_at.AddSeconds(1)));
        Assert.Equal(["late"], Messages(log.Latest(null, 1)));
        Assert.Equal(["late", "early"], Messages(log.Latest(null, 2)));

        // At the limit of a room: one older than all it keeps is the oldest, and goes; one in between pushes out the oldest.
        for (int i = 0; i < ProblemLog.PerRoom; i++)
        {
            log.Add(Problem("t", "c", $"c{i}", s_at.AddSeconds(100 + (10 * i))));
        }

        log.Add(Problem("t", "c", "too-old", s_at.AddSeconds(50)));
        Assert.Equal([.. Enumerable.Range(0, ProblemLog.PerRoom).Reverse().Select(i => $"c{i}")], Messages(log.OfRoom("t", "c")));
        log.Add(Problem("t", "c", "between", s_at.AddSeconds(105)));
        Assert.Equal(["c9", "c8", "c7", "c6", "c5", "c4", "c3", "c2", "c1", "between"], Messages(log.OfRoom("t", "c")));

        // At the limit of the silo: the same, with the silo's oldest.
        ProblemLog full = new();
        for (int i = 0; i < ProblemLog.Capacity; i++)
        {
            full.Add(Problem("u", $"r{i / ProblemLog.PerRoom}", $"u{i}", s_at.AddSeconds(100 + i)));
        }

        full.Add(Problem("t", "new", "too-old", s_at.AddSeconds(50)));
        Assert.Empty(full.OfRoom("t", "new"));
        Assert.Equal(("u999", "u0"), (full.Latest(null, 2_000)[0].Message, full.Latest(null, 2_000)[^1].Message));
        full.Add(Problem("t", "new", "between", s_at.AddSeconds(100.5)));
        IReadOnlyList<RoomProblem> latest = full.Latest(null, 2_000);
        Assert.Equal(ProblemLog.Capacity, latest.Count);
        Assert.Equal(["u2", "u1", "between"], Messages(latest.TakeLast(3)));
        Assert.Equal(["between"], Messages(full.OfRoom("t", "new")));
        Assert.Equal(ProblemLog.PerRoom - 1, full.OfRoom("u", "r0").Count);
    }

    [Fact]
    public void A_problem_is_at_most_4000_characters_with_a_message_of_500()
    {
        RoomProblem problem = RoomProblem.Create(s_at, ProblemKind.Save, "chess", "room", "i1", "WriteStateAsync", "alice",
            new TracedException(new string('m', 10_000), new string('s', 10_000)));

        Assert.Equal(500, problem.Message.Length);
        Assert.Equal(RoomProblem.MaxCharacters, Length(problem));
        Assert.Equal(4_000, RoomProblem.MaxCharacters);
        Assert.StartsWith("sss", problem.StackTrace, StringComparison.Ordinal);

        // Everything counts, the room's id and the player's too, which clients choose: what is kept first is what
        // says most of the problem, and the stack trace gets what is left, here nothing.
        RoomProblem large = RoomProblem.Create(s_at, ProblemKind.Command, "chess", new string('r', 3_000), "i1",
            "move", new string('p', 2_000), new TracedException("short", new string('s', 10_000)));
        Assert.Equal(RoomProblem.MaxCharacters, Length(large));
        Assert.Equal(("chess", "move", "i1", "short"), (large.RoomType, large.Name, large.Incarnation, large.Message));
        Assert.Equal(typeof(TracedException).FullName, large.ExceptionType);
        Assert.Equal(new string('r', 3_000), large.RoomId);
        Assert.StartsWith("ppp", large.Player, StringComparison.Ordinal);
        Assert.Empty(large.StackTrace);

        // A short one is kept whole.
        RoomProblem small = RoomProblem.Create(s_at, ProblemKind.Hook, "chess", "room", null, "OnJoin", null, new TracedException("short", "trace"));
        Assert.Equal(("short", "trace", null, null), (small.Message, small.StackTrace, small.Player, small.Incarnation));
        Assert.Equal(typeof(TracedException).FullName, small.ExceptionType);
        Assert.Equal((s_at, ProblemKind.Hook, "chess", "room", "OnJoin"), (small.At, small.Kind, small.RoomType, small.RoomId, small.Name));
    }

    [Fact]
    public void A_cut_never_splits_a_character_in_two()
    {
        // 499 letters, then a character that takes two UTF-16 units: it does not fit whole in 500.
        RoomProblem problem = RoomProblem.Create(s_at, ProblemKind.Command, "chess", "room", null, "move", null,
            new TracedException(new string('m', 499) + "\U0001F600" + "tail", "trace"));

        Assert.Equal(new string('m', 499), problem.Message);
    }

    [Fact]
    public void An_exception_with_no_stack_trace_or_whose_message_throws_is_still_kept()
    {
        ProblemLog log = new();
        log.Add(RoomProblem.Create(s_at, ProblemKind.Command, "chess", "room", null, "move", "alice", new InvalidOperationException("never thrown")));
        log.Add(RoomProblem.Create(s_at, ProblemKind.Command, "chess", "room", null, "move", "alice", new UnreadableException()));
        log.Add(RoomProblem.Create(s_at, ProblemKind.Command, "chess", "room", null, "move", "alice", new TracedException("message", null)));

        IReadOnlyList<RoomProblem> kept = log.OfRoom("chess", "room");
        Assert.Equal(3, kept.Count);
        Assert.Equal("message", kept[0].Message);
        Assert.Equal("", kept[0].StackTrace);
        Assert.Equal(typeof(UnreadableException).FullName, kept[1].ExceptionType);
        Assert.Equal(RoomProblem.UnreadableMessage, kept[1].Message);
        Assert.Equal("never thrown", kept[2].Message);
        Assert.Equal("", kept[2].StackTrace);
    }

    [Fact]
    public void A_problem_reaches_another_silo_whole()
    {
        ServiceCollection services = new();
        services.AddSerializer();
        using ServiceProvider provider = services.BuildServiceProvider();
        Serializer serializer = provider.GetRequiredService<Serializer>();
        RoomProblem problem = RoomProblem.Create(s_at, ProblemKind.Snapshot, "chess", "room", "i1", "GetSnapshot", "alice",
            new TracedException("message", "trace"));

        RoomProblem? copy = serializer.Deserialize<RoomProblem>(serializer.SerializeToArray(problem));

        Assert.Equal(problem, copy);
    }

    private static int Length(RoomProblem problem) =>
        problem.RoomType.Length + problem.RoomId.Length + (problem.Incarnation?.Length ?? 0) + problem.Name.Length
        + (problem.Player?.Length ?? 0) + problem.ExceptionType.Length + problem.Message.Length + problem.StackTrace.Length;

    /// <summary>An exception with the message and stack trace a test chooses, or none.</summary>
    private sealed class TracedException(string message, string? stackTrace) : Exception(message)
    {
        public override string? StackTrace => stackTrace;
    }
}
