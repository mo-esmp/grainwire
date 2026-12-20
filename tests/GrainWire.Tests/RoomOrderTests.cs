using System.Net;
using GrainWire.Internal;
using GrainWire.Tests.Support;
using Xunit.Abstractions;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// Which rooms a silo lists and in what order, on summaries made by hand. The times of a turn are on the clock of
/// <see cref="Environment.TickCount64"/>, as the summary notes them; the others are UTC ticks.
/// </summary>
public sealed class RoomOrderTests
{
    private static readonly SiloAddress s_silo = SiloAddress.New(IPAddress.Loopback, 11111, 1);

    private static RoomSummary Summary(string id, string type = "chess", long activeSince = 1) =>
        new(new FakeGrainContext(new RoomAddress(type, id).ToGrainId()), type, stored: false, activeSince);

    private static RoomQuery Query(RoomSort sort = RoomSort.Attention, string? type = null, string? search = null, bool attention = false, int limit = 500) =>
        new(type, search, attention, sort, limit);

    private static string[] Ids(IEnumerable<RoomSummary> rooms, RoomQuery query, long now) =>
        [.. RoomOrder.Select(rooms, query, s_silo, now).Rooms.Select(row => row.Id)];

    /// <summary>Gives the room the turn, and returns when it began, after the clock has moved past <paramref name="after"/>.</summary>
    private static async Task<long> EnterTurnAfter(RoomSummary summary, long after)
    {
        await Until(() => Environment.TickCount64 > after, "the clock to move on");
        summary.EnterTurn(TurnKind.Command, "hold");
        Assert.True(summary.TryGetTurn(out _, out _, out long startedAt));
        return startedAt;
    }

    [Fact]
    public async Task Stuck_rooms_come_first_longest_first_then_the_latest_problem_then_the_last_active()
    {
        RoomSummary quietOld = Summary("quiet-old");
        quietOld.LastActivity = 100;
        RoomSummary quietNew = Summary("quiet-new");
        quietNew.LastActivity = 300;
        RoomSummary neverActive = Summary("never-active", activeSince: 150);
        RoomSummary problemOld = Summary("problem-old");
        problemOld.CountProblem(ProblemKind.Command, "move", 50);
        problemOld.LastActivity = 1_000;
        RoomSummary problemNew = Summary("problem-new");
        problemNew.CountProblem(ProblemKind.Hook, "OnJoin", 60);
        RoomSummary stuckLong = Summary("stuck-long");
        RoomSummary stuckShort = Summary("stuck-short");
        stuckShort.CountProblem(ProblemKind.Save, "save", 70);
        long longStart = await EnterTurnAfter(stuckLong, 0);
        long shortStart = await EnterTurnAfter(stuckShort, longStart);

        // Busy, but not for long: it is no stuck room, and is ordered by its last activity.
        RoomSummary busy = Summary("busy");
        busy.LastActivity = 200;
        long now = shortStart + RoomOrder.StuckAfterMs + 1;
        await EnterTurnAfter(busy, shortStart);

        RoomSummary[] rooms = [quietOld, busy, problemOld, stuckShort, neverActive, quietNew, problemNew, stuckLong];

        Assert.Equal(
            ["stuck-long", "stuck-short", "problem-new", "problem-old", "quiet-new", "busy", "never-active", "quiet-old"],
            Ids(rooms, Query(), now));
    }

    [Fact]
    public void A_room_is_stuck_after_5_seconds_and_not_before()
    {
        RoomSummary room = Summary("r1");
        room.EnterTurn(TurnKind.Deadline, "turn-timer");
        Assert.True(room.TryGetTurn(out _, out _, out long startedAt));

        RoomRow atFive = RoomOrder.Row(room, s_silo, startedAt + 5_000);
        Assert.Equal((TurnKind.Deadline, "turn-timer", 5_000L, false), (atFive.Running, atFive.RunningName, atFive.RunningMs, atFive.Stuck));
        Assert.False(RoomOrder.Matches(room, Query(attention: true), startedAt + 5_000));
        Assert.Equal(2, RoomOrder.Rank(room, RoomSort.Attention, startedAt + 5_000).Group);

        RoomRow afterFive = RoomOrder.Row(room, s_silo, startedAt + 5_001);
        Assert.Equal((5_001L, true), (afterFive.RunningMs, afterFive.Stuck));
        Assert.True(RoomOrder.Matches(room, Query(attention: true), startedAt + 5_001));
        Assert.Equal(0, RoomOrder.Rank(room, RoomSort.Attention, startedAt + 5_001).Group);

        // A turn that ended is no turn, however long ago it began.
        room.LeaveTurn();
        RoomRow idle = RoomOrder.Row(room, s_silo, startedAt + 60_000);
        Assert.Equal((null, null, 0L, false), (idle.Running, idle.RunningName, idle.RunningMs, idle.Stuck));
    }

    [Fact]
    public async Task Attention_shows_only_stuck_rooms_and_rooms_with_problems()
    {
        RoomSummary quiet = Summary("quiet");
        quiet.LastActivity = 500;
        RoomSummary busy = Summary("busy");
        RoomSummary problem = Summary("problem");
        problem.CountProblem(ProblemKind.Execute, "work", 10);
        RoomSummary stuck = Summary("stuck");
        long startedAt = await EnterTurnAfter(stuck, 0);
        long now = startedAt + RoomOrder.StuckAfterMs + 1;
        await EnterTurnAfter(busy, startedAt);

        RoomSummary[] rooms = [quiet, busy, problem, stuck];
        (IReadOnlyList<RoomRow> rows, int matched) = RoomOrder.Select(rooms, Query(attention: true), s_silo, now);

        Assert.Equal(["stuck", "problem"], rows.Select(row => row.Id));
        Assert.Equal(2, matched);
        Assert.Equal(4, RoomOrder.Select(rooms, Query(), s_silo, now).Matched);
    }

    [Fact]
    public void Search_finds_a_part_of_the_id_in_any_case()
    {
        RoomSummary[] rooms = [Summary("Game-ABC-1"), Summary("game-abd-2"), Summary("other"), Summary("abc", type: "go")];

        Assert.Equal(["Game-ABC-1", "abc"], Ids(rooms, Query(search: "abc"), 1).Order(StringComparer.Ordinal));
        Assert.Equal(["Game-ABC-1", "game-abd-2"], Ids(rooms, Query(search: "GAME-AB"), 1).Order(StringComparer.Ordinal));
        Assert.Equal(["abc"], Ids(rooms, Query(search: "abc", type: "go"), 1));

        // The search looks at the id, not the type.
        Assert.Empty(Ids(rooms, Query(search: "chess"), 1));

        // A search no id contains matches nothing.
        Assert.Equal(0, RoomOrder.Select(rooms, Query(search: "abc 1"), s_silo, 1).Matched);
        Assert.False(RoomOrder.Matches(rooms[0], Query(search: "ABC/1"), 1));
        Assert.Equal(0, RoomOrder.Select(rooms, Query(search: "ä"), s_silo, 1).Matched);

        Assert.Equal(4, RoomOrder.Select(rooms, Query(search: ""), s_silo, 1).Matched);
        Assert.Equal(4, RoomOrder.Select(rooms, Query(search: null), s_silo, 1).Matched);
    }

    [Fact]
    public void Search_finds_a_user_channel_whose_player_id_has_any_characters()
    {
        // A user channel's id is the player id: it can hold characters an app's room id cannot, and be longer.
        string longId = "bob@example.com/" + new string('x', 200);
        RoomSummary[] rooms = [Summary("Älice@example.com", type: UserChannel.RoomType), Summary(longId, type: UserChannel.RoomType), Summary("alice")];

        Assert.Equal(["Älice@example.com"], Ids(rooms, Query(search: "Älice@EXAMPLE.COM"), 1));
        Assert.Equal([longId], Ids(rooms, Query(search: "COM/" + new string('X', 200)), 1));
        Assert.Equal(["alice"], Ids(rooms, Query(search: "ALICE"), 1));

        // ASCII letters match in any case; other characters only as they are.
        Assert.Empty(Ids(rooms, Query(search: "älice@"), 1));

        // No room id is longer than a player id may be.
        Assert.Equal(0, RoomOrder.Select(rooms, Query(search: new string('x', UserChannel.MaxPlayerLength + 1)), s_silo, 1).Matched);
    }

    [Fact]
    public void Members_order_puts_the_most_members_first()
    {
        RoomSummary few = Summary("few");
        few.Members = 2;
        RoomSummary many = Summary("many");
        many.Members = 9;
        RoomSummary none = Summary("none");
        none.CountProblem(ProblemKind.Command, "move", 10);

        Assert.Equal(["many", "few", "none"], Ids([few, none, many], Query(RoomSort.Members), 1));
    }

    [Fact]
    public void Commands_order_puts_the_most_commands_first()
    {
        RoomSummary one = Summary("one");
        one.CountCommand(rejected: false, at: 10);
        RoomSummary three = Summary("three");
        for (int i = 0; i < 3; i++)
        {
            three.CountCommand(rejected: true, at: 5);
        }

        RoomSummary none = Summary("none");
        none.LastActivity = 50;

        Assert.Equal(["three", "one", "none"], Ids([one, none, three], Query(RoomSort.Commands), 1));
    }

    [Fact]
    public void Newest_order_puts_the_latest_created_first_and_a_room_being_created_by_its_activation()
    {
        RoomSummary old = Summary("old", activeSince: 900);
        old.CreatedAt = 100;
        RoomSummary recent = Summary("recent", activeSince: 950);
        recent.CreatedAt = 400;
        RoomSummary creating = Summary("creating", activeSince: 500);
        creating.Creating = true;

        Assert.Equal(["creating", "recent", "old"], Ids([old, creating, recent], Query(RoomSort.Newest), 1));
    }

    [Fact]
    public void Equal_rooms_are_ordered_by_type_and_id_so_that_the_list_does_not_jump()
    {
        RoomSummary[] rooms = [Summary("b", "go"), Summary("a", "go"), Summary("b", "chess"), Summary("c", "chess"), Summary("a", "chess")];
        foreach (RoomSort sort in Enum.GetValues<RoomSort>())
        {
            for (int shift = 0; shift < rooms.Length; shift++)
            {
                RoomSummary[] shifted = [.. rooms.Skip(shift), .. rooms.Take(shift)];
                Assert.Equal(
                    ["chess/a", "chess/b", "chess/c", "go/a", "go/b"],
                    RoomOrder.Select(shifted, Query(sort), s_silo, 1).Rooms.Select(row => $"{row.Type}/{row.Id}"));
            }
        }
    }

    [Fact]
    public void Rows_merged_from_several_silos_break_ties_as_their_summaries_do()
    {
        // Equal in every order, and named so that an order other than the ordinal one of type, then id, would show.
        (string Type, string Id)[] names =
        [
            ("go", "b"), ("go", "a"), ("chess", "b"), ("chess", "c"), ("chess", "a"), ("Chess", "a"), ("chess", "A"),
            ("chess", "ab"), ("chess", "a-b"), ("chess", "a.b"), ("chess", "a_b"), ("chess", "a9"), ("chess", "aa"), ("go-x", "a"),

            // A user channel's id is a player id, of any characters: UTF-16 would put the pair of surrogates first.
            (UserChannel.RoomType, "user-\uF900"), (UserChannel.RoomType, "user-😀"), (UserChannel.RoomType, "user-é"),
            (UserChannel.RoomType, "user-\uFFFD"), (UserChannel.RoomType, "user-\uD7FF"), (UserChannel.RoomType, "user-z"),
        ];
        RoomSummary[] rooms = [.. names.Select(name => Summary(name.Id, name.Type))];
        foreach (RoomSort sort in Enum.GetValues<RoomSort>())
        {
            (IReadOnlyList<RoomRow> fromSummaries, _) = RoomOrder.Select(rooms, Query(sort), s_silo, 1);

            // Each silo has every other room, so the merge orders rows it did not get in order.
            SiloRooms even = new() { Silo = s_silo, Rooms = [.. fromSummaries.Where((_, i) => i % 2 == 0).Reverse()] };
            SiloRooms odd = new() { Silo = s_silo, Rooms = [.. fromSummaries.Where((_, i) => i % 2 == 1).Reverse()] };
            (IReadOnlyList<RoomRow> merged, _) = RoomOrder.Merge([odd, even], Query(sort));

            Assert.Equal(fromSummaries.Select(row => $"{row.Type}/{row.Id}"), merged.Select(row => $"{row.Type}/{row.Id}"));
        }
    }

    [Fact]
    public void The_best_of_tied_user_channels_is_the_same_whether_they_share_a_silo_or_not()
    {
        RoomSummary bmp = Summary("user-\uF900", type: UserChannel.RoomType);
        RoomSummary pair = Summary("user-😀", type: UserChannel.RoomType);
        foreach (RoomSort sort in Enum.GetValues<RoomSort>())
        {
            RoomQuery query = Query(sort, search: "user-", limit: 1);
            string together = Assert.Single(RoomOrder.Select([bmp, pair], query, s_silo, 1).Rooms).Id;

            SiloRooms one = new() { Silo = s_silo, Rooms = RoomOrder.Select([pair], query, s_silo, 1).Rooms, Matched = 1 };
            SiloRooms other = new() { Silo = s_silo, Rooms = RoomOrder.Select([bmp], query, s_silo, 1).Rooms, Matched = 1 };
            (IReadOnlyList<RoomRow> merged, int matched) = RoomOrder.Merge([one, other], query);

            Assert.Equal(2, matched);
            Assert.Equal(together, Assert.Single(merged).Id);
            Assert.Equal("user-\uF900", together);
        }
    }

    [Fact]
    public void A_name_in_a_row_is_never_cut_between_the_halves_of_a_pair()
    {
        // A character of two units at 256 and 257 of the name.
        string name = new string('d', RoomOrder.MaxText - 1) + "\U0001F600" + "tail";
        RoomSummary summary = Summary("r1");
        summary.EnterTurn(TurnKind.Deadline, name);
        summary.CountProblem(ProblemKind.Hook, name, 10);

        RoomRow row = RoomOrder.Row(summary, s_silo, 1);

        Assert.Equal(name[..(RoomOrder.MaxText - 1)], row.RunningName);
        Assert.Equal(name[..(RoomOrder.MaxText - 1)], row.LatestProblemName);
    }

    [Fact]
    public void The_limit_is_taken_as_1_to_500()
    {
        RoomSummary[] rooms = [.. Enumerable.Range(0, 600).Select(i => Summary($"r{i:D3}"))];

        Assert.Single(RoomOrder.Select(rooms, Query(limit: 0), s_silo, 1).Rooms);
        Assert.Single(RoomOrder.Select(rooms, Query(limit: -5), s_silo, 1).Rooms);
        Assert.Equal(3, RoomOrder.Select(rooms, Query(limit: 3), s_silo, 1).Rooms.Count);
        (IReadOnlyList<RoomRow> rows, int matched) = RoomOrder.Select(rooms, Query(limit: 10_000), s_silo, 1);
        Assert.Equal((RoomOrder.MaxLimit, 600), (rows.Count, matched));

        // The best of all, not the first that came.
        Assert.Equal(["r000", "r001", "r002"], RoomOrder.Select(Enumerable.Reverse(rooms), Query(RoomSort.Members, limit: 3), s_silo, 1).Rooms.Select(row => row.Id));
    }

    [Fact]
    public async Task A_summary_and_its_row_rank_the_same()
    {
        RoomSummary quiet = Summary("quiet", activeSince: 40);
        RoomSummary active = Summary("active", "go", activeSince: 30);
        active.Members = 3;
        active.Online = 2;
        active.CreatedAt = 20;
        active.Incarnation = "i1";
        active.CountCommand(rejected: true, at: 70);
        RoomSummary problem = Summary("problem");
        problem.Members = 5;
        problem.CountProblem(ProblemKind.Reload, "reload", 80);
        RoomSummary creating = Summary("creating", activeSince: 90);
        creating.Creating = true;
        RoomSummary stuck = Summary("stuck");
        long startedAt = await EnterTurnAfter(stuck, 0);
        long now = startedAt + RoomOrder.StuckAfterMs + 30;

        foreach (RoomSort sort in Enum.GetValues<RoomSort>())
        {
            foreach (RoomSummary summary in new[] { quiet, active, problem, creating, stuck })
            {
                RoomRank fromSummary = RoomOrder.Rank(summary, sort, now);
                RowRank fromRow = RoomOrder.Rank(RoomOrder.Row(summary, s_silo, now), sort);
                Assert.Equal((fromSummary.Group, fromSummary.Value), (fromRow.Group, fromRow.Value));
                Assert.Equal(summary.Id, new RoomAddress(fromRow.Type, fromRow.Id).ToGrainId());
            }
        }
    }

    [Fact]
    public void A_row_is_the_summary_with_its_texts_cut()
    {
        RoomSummary summary = Summary("r1", activeSince: new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero).UtcTicks);
        summary.Members = 4;
        summary.Online = 3;
        summary.Incarnation = "inc";
        summary.CreatedAt = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        summary.CountCommand(rejected: true, at: new DateTimeOffset(2026, 12, 18, 10, 1, 0, TimeSpan.Zero).UtcTicks);
        string longName = new('x', 1_000);
        summary.CountProblem(ProblemKind.Hook, longName, new DateTimeOffset(2026, 12, 18, 10, 2, 0, TimeSpan.Zero).UtcTicks);

        RoomRow row = RoomOrder.Row(summary, s_silo, 1);

        Assert.Equal(("chess", "r1", s_silo, "inc"), (row.Type, row.Id, row.Silo, row.Incarnation));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), row.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero), row.ActiveSince);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 1, 0, TimeSpan.Zero), row.LastActivity);
        Assert.Equal((false, false, 4, 3, 1L, 1L, 1L), (row.Stored, row.Creating, row.Members, row.Online, row.Commands, row.Rejections, row.Problems));
        Assert.Equal(ProblemKind.Hook, row.LatestProblemKind);
        Assert.Equal(longName[..RoomOrder.MaxText], row.LatestProblemName);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 10, 2, 0, TimeSpan.Zero), row.LatestProblemAt);

        RoomRow fresh = RoomOrder.Row(Summary("r2"), s_silo, 1);
        Assert.Equal((null, null, null, null, null), (fresh.CreatedAt, fresh.LastActivity, fresh.LatestProblemKind, fresh.LatestProblemName, fresh.LatestProblemAt));
    }

    /// <summary>
    /// What a question allocates grows with the rooms it returns, not with the rooms there are. In the collection that
    /// never runs beside another, so that no other test's allocations on this thread are counted.
    /// </summary>
    [Collection(MetricsAllocationCollection.Name)]
    public sealed class Allocation(ITestOutputHelper output)
    {
        [Fact]
        public void An_unfiltered_question_with_a_small_limit_allocates_the_same_for_many_rooms_as_for_few()
        {
            List<RoomSummary> few = Make(1_000);
            List<RoomSummary> many = Make(100_000);
            long now = Environment.TickCount64;
            List<RoomQuery> queries = [.. Enum.GetValues<RoomSort>().Select(sort => new RoomQuery(null, null, false, sort, 10))];
            queries.Add(new RoomQuery(null, "ROOM-", false, RoomSort.Attention, 10));

            foreach (RoomQuery query in queries)
            {
                // Once first, so that the code is compiled and what it needs is created before the bytes are counted.
                RoomOrder.Select(few, query, s_silo, now);
                RoomOrder.Select(many, query, s_silo, now);

                (long fewBytes, int fewMatched) = Measure(few, query, now);
                (long manyBytes, int manyMatched) = Measure(many, query, now);
                output.WriteLine($"{query.Sort} search={query.Search ?? "-"}: {fewBytes} bytes for 1,000 rooms, {manyBytes} for 100,000");

                Assert.Equal((1_000, 100_000), (fewMatched, manyMatched));
                Assert.Equal(fewBytes, manyBytes);
            }
        }

        [Fact]
        public void Ranking_a_row_allocates_nothing()
        {
            RoomRow[] rows = [.. Make(1_000).Select(summary => RoomOrder.Row(summary, s_silo, 1))];
            foreach (RoomSort sort in Enum.GetValues<RoomSort>())
            {
                Rank(rows, sort);

                long least = long.MaxValue;
                for (int i = 0; i < 5; i++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    Rank(rows, sort);
                    least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
                }

                Assert.Equal(0, least);
            }
        }

        /// <summary>
        /// The host's merge of the rows of every silo allocates for the rows, not for their texts: rows whose ids are
        /// long cost what rows whose ids are short cost.
        /// </summary>
        [Fact]
        public void Merging_the_rows_of_the_silos_allocates_the_same_for_long_ids_as_for_short()
        {
            SiloRooms[] shortIds = Answers(8);
            // The longest id a room can have.
            SiloRooms[] longIds = Answers(128);
            foreach (RoomSort sort in Enum.GetValues<RoomSort>())
            {
                RoomQuery query = new(null, null, false, sort, RoomOrder.MaxLimit);
                RoomOrder.Merge(shortIds, query);
                RoomOrder.Merge(longIds, query);

                long shortBytes = MeasureMerge(shortIds, query);
                long longBytes = MeasureMerge(longIds, query);
                output.WriteLine($"{sort}: {shortBytes} bytes to merge rows with short ids, {longBytes} with long ones");

                Assert.Equal(shortBytes, longBytes);
            }
        }

        private static void Rank(RoomRow[] rows, RoomSort sort)
        {
            foreach (RoomRow row in rows)
            {
                _ = RoomOrder.Rank(row, sort);
            }
        }

        private static long MeasureMerge(SiloRooms[] answers, RoomQuery query)
        {
            long least = long.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                (IReadOnlyList<RoomRow> rows, _) = RoomOrder.Merge(answers, query);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(RoomOrder.MaxLimit, rows.Count);
                least = Math.Min(least, after - before);
            }

            return least;
        }

        /// <summary>The answers of two silos, 500 rows each, whose ids are <paramref name="idLength"/> characters long.</summary>
        private static SiloRooms[] Answers(int idLength) =>
        [
            .. Enumerable.Range(0, 2).Select(silo => new SiloRooms
            {
                Silo = s_silo,
                Matched = RoomOrder.MaxLimit,
                Rooms =
                [
                    .. Make(RoomOrder.MaxLimit).Select(summary => RoomOrder.Row(summary, s_silo, 1) with
                    {
                        Id = $"{silo}-{summary.RoomId}".PadRight(idLength, 'x'),
                    }),
                ],
            }),
        ];

        /// <summary>
        /// The least a question allocated of a few tries: the runtime may allocate on this thread now and then while it
        /// compiles the code again, which only adds. Allocations that grow with the rooms show in every try.
        /// </summary>
        private static (long Bytes, int Matched) Measure(List<RoomSummary> rooms, RoomQuery query, long now)
        {
            long least = long.MaxValue;
            int matched = 0;
            for (int i = 0; i < 5; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                (IReadOnlyList<RoomRow> rows, matched) = RoomOrder.Select(rooms, query, s_silo, now);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(10, rows.Count);
                least = Math.Min(least, after - before);
            }

            return (least, matched);
        }

        /// <summary>Rooms whose ids are all as long, so that the rows of the best ten cost the same in both lists.</summary>
        private static List<RoomSummary> Make(int count)
        {
            List<RoomSummary> rooms = new(count);
            for (int i = 0; i < count; i++)
            {
                RoomSummary summary = Summary($"room-{i:D6}", activeSince: 1_000 + i);
                summary.Incarnation = "incarnation";
                summary.Members = i % 7;
                for (int c = 0; c < i % 3; c++)
                {
                    summary.CountCommand(rejected: false, at: 2_000 + i);
                }

                if (i % 100 == 0)
                {
                    summary.CountProblem(ProblemKind.Command, "move", 3_000 + i);
                }

                rooms.Add(summary);
            }

            return rooms;
        }
    }
}
