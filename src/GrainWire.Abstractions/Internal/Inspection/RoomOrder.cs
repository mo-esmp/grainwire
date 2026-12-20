using System.Text;

namespace GrainWire.Internal;

/// <summary>
/// Which rooms a silo lists and in what order. A summary changes while it is read, so each one is read once for its
/// rank; what a question allocates grows with the rooms it returns, not with the rooms there are.
/// </summary>
internal static class RoomOrder
{
    /// <summary>A room is stuck when one call has had its turn for more than this, in milliseconds.</summary>
    public const int StuckAfterMs = 5_000;

    /// <summary>The most rooms one silo returns for one question.</summary>
    public const int MaxLimit = 500;

    /// <summary>The most problems one silo returns for one question.</summary>
    public const int MaxProblems = 200;

    /// <summary>The most characters of any text in a row.</summary>
    public const int MaxText = 256;

    // The worst rank compares first, so that the queue of the best has the worst on top.
    private static readonly Comparer<RoomRank> s_worstFirst = Comparer<RoomRank>.Create(static (x, y) => y.CompareTo(x));

    /// <summary>Whether a room passes the filters of a question: its type, its search and its "needs attention".</summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="query">The question.</param>
    /// <param name="nowTicks">Now, as <see cref="Environment.TickCount64"/>: the clock of the room's turn.</param>
    /// <returns>True when the room is one of those asked for.</returns>
    public static bool Matches(RoomSummary summary, RoomQuery query, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(query);
        return CanMatch(query.Search) && MatchesFilters(summary, query, nowTicks);
    }

    /// <summary>A room's place in an order; the lower comes first.</summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="sort">The order.</param>
    /// <param name="nowTicks">Now, as <see cref="Environment.TickCount64"/>: the clock of the room's turn.</param>
    /// <returns>The rank, which compares the same as that of the room's row made at the same moment.</returns>
    public static RoomRank Rank(RoomSummary summary, RoomSort sort, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(summary);
        GrainId room = summary.Id;
        switch (sort)
        {
            case RoomSort.Members:
                return new RoomRank(0, summary.Members, room);
            case RoomSort.Commands:
                return new RoomRank(0, summary.Commands, room);
            case RoomSort.Newest:
                return new RoomRank(0, Created(summary.CreatedAt, summary.ActiveSince), room);
            default:
                long runningMs = summary.TryGetTurn(out _, out _, out long startedAt) ? RunningMs(startedAt, nowTicks) : 0;
                return AttentionRank(runningMs, summary.LatestProblemAt, summary.LastActivity, summary.ActiveSince, room);
        }
    }

    /// <summary>
    /// A row's place in an order: the same as that of the summary it was made of, for the merge of the answers of
    /// several silos. A row's <see cref="RoomRow.RunningMs"/> is taken when its silo answered, so two stuck rooms on
    /// different silos are compared by ages taken up to the inspector's limit apart. It allocates nothing: the row has
    /// the strings its ties are broken by.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="sort">The order.</param>
    /// <returns>The rank.</returns>
    public static RowRank Rank(RoomRow row, RoomSort sort)
    {
        ArgumentNullException.ThrowIfNull(row);
        (int group, long value) = sort switch
        {
            RoomSort.Members => (0, row.Members),
            RoomSort.Commands => (0, row.Commands),
            RoomSort.Newest => (0, Created(Ticks(row.CreatedAt), row.ActiveSince.UtcTicks)),
            _ => AttentionPlace(row.RunningMs, Ticks(row.LatestProblemAt), Ticks(row.LastActivity), row.ActiveSince.UtcTicks),
        };
        return new RowRank(group, value, row.Type, row.Id);
    }

    /// <summary>Makes the row of a room, with its strings. Each value of the summary is read once.</summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="silo">The silo the room is active on.</param>
    /// <param name="nowTicks">Now, as <see cref="Environment.TickCount64"/>: the clock of the room's turn.</param>
    /// <returns>The row.</returns>
    public static RoomRow Row(RoomSummary summary, SiloAddress silo, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(silo);
        bool running = summary.TryGetTurn(out TurnKind kind, out string? name, out long startedAt);
        long runningMs = running ? RunningMs(startedAt, nowTicks) : 0;

        // The time first: a reader that finds it set finds the kind and name of the same problem, or of a newer one.
        long problemAt = summary.LatestProblemAt;
        bool hasProblem = problemAt != 0;
        return new RoomRow
        {
            Type = Cut(summary.RoomType),
            Id = Cut(summary.RoomId),
            Silo = silo,
            Incarnation = CutOrNull(summary.Incarnation),
            CreatedAt = Time(summary.CreatedAt),
            ActiveSince = new DateTimeOffset(summary.ActiveSince, TimeSpan.Zero),
            Stored = summary.Stored,
            Creating = summary.Creating,
            Members = summary.Members,
            Online = summary.Online,
            Commands = summary.Commands,
            Rejections = summary.Rejections,
            Problems = summary.Problems,
            LastActivity = Time(summary.LastActivity),
            Running = running ? kind : null,
            RunningName = running ? CutOrNull(name) : null,
            RunningMs = runningMs,
            Stuck = runningMs > StuckAfterMs,
            LatestProblemKind = hasProblem ? summary.LatestProblemKind : null,
            LatestProblemName = hasProblem ? CutOrNull(summary.LatestProblemName) : null,
            LatestProblemAt = Time(problemAt),
        };
    }

    /// <summary>
    /// Answers a question from the summaries of a silo, in one walk: each room is filtered and counted, and ranked once;
    /// the best <see cref="RoomQuery.Limit"/> are kept by their summaries, and only those become rows. The walk makes no
    /// string, so what it allocates does not grow with the rooms there are. The filter, the rank and the row each read
    /// the room's turn, so a row can be a moment newer than its rank: one ranked as stuck may say it is not.
    /// </summary>
    /// <param name="summaries">The silo's summaries.</param>
    /// <param name="query">The question; its limit is taken as 1 to <see cref="MaxLimit"/>.</param>
    /// <param name="silo">The silo the rooms are active on.</param>
    /// <param name="nowTicks">Now, as <see cref="Environment.TickCount64"/>: the clock of the rooms' turns.</param>
    /// <returns>The rows of the best rooms, best first, and how many rooms matched.</returns>
    public static (IReadOnlyList<RoomRow> Rooms, int Matched) Select(IEnumerable<RoomSummary> summaries, RoomQuery query, SiloAddress silo, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(summaries);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(silo);
        if (!CanMatch(query.Search))
        {
            return ([], 0);
        }

        int limit = Math.Clamp(query.Limit, 1, MaxLimit);
        PriorityQueue<RoomSummary, RoomRank> best = new(limit, s_worstFirst);
        int matched = 0;
        foreach (RoomSummary summary in summaries)
        {
            if (!MatchesFilters(summary, query, nowTicks))
            {
                continue;
            }

            matched++;
            RoomRank rank = Rank(summary, query.Sort, nowTicks);
            if (best.Count < limit)
            {
                best.Enqueue(summary, rank);
            }
            else if (best.TryPeek(out _, out RoomRank worst) && rank.CompareTo(worst) < 0)
            {
                best.DequeueEnqueue(summary, rank);
            }
        }

        // The queue gives the worst first.
        RoomRow[] rows = new RoomRow[best.Count];
        for (int i = rows.Length - 1; i >= 0; i--)
        {
            rows[i] = Row(best.Dequeue(), silo, nowTicks);
        }

        return (rows, matched);
    }

    /// <summary>
    /// Merges the rooms of several silos in the order of <paramref name="query"/>, cut to its limit, which is taken as 1
    /// to <see cref="MaxLimit"/>. A room that two silos list, for a moment after a failover, is listed once, as the silo
    /// where it became active later has it, and counted once.
    /// </summary>
    /// <param name="answers">The answers of the silos that answered, each with at most <see cref="MaxLimit"/> rows.</param>
    /// <param name="query">The question each silo answered.</param>
    /// <returns>The best rooms, best first, and how many matched on those silos.</returns>
    public static (IReadOnlyList<RoomRow> Rooms, int Matched) Merge(IReadOnlyList<SiloRooms> answers, RoomQuery query)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(query);
        Dictionary<(string Type, string Id), RoomRow> rooms = [];
        int matched = 0;
        foreach (SiloRooms answer in answers)
        {
            matched += answer.Matched;
            foreach (RoomRow row in answer.Rooms)
            {
                if (rooms.TryGetValue((row.Type, row.Id), out RoomRow? other))
                {
                    matched--;
                    if (row.ActiveSince <= other.ActiveSince)
                    {
                        continue;
                    }
                }

                rooms[(row.Type, row.Id)] = row;
            }
        }

        // Ranked as each silo ranked them, by the rows' own values, not by Stuck: see RoomRow.Stuck.
        RoomRow[] merged =
        [
            .. rooms.Values
                .Select(row => (Rank: Rank(row, query.Sort), Row: row))
                .OrderBy(static ranked => ranked.Rank)
                .Take(Math.Clamp(query.Limit, 1, MaxLimit))
                .Select(static ranked => ranked.Row),
        ];
        return (merged, Math.Max(0, matched));
    }

    /// <summary>Whether the room is stuck or has had a problem.</summary>
    /// <param name="summary">The room's summary.</param>
    /// <param name="nowTicks">Now, as <see cref="Environment.TickCount64"/>.</param>
    /// <returns>True when the room needs attention.</returns>
    public static bool NeedsAttention(RoomSummary summary, long nowTicks)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.LatestProblemAt != 0
            || (summary.TryGetTurn(out _, out _, out long startedAt) && RunningMs(startedAt, nowTicks) > StuckAfterMs);
    }

    /// <summary>
    /// Whether any room id could contain <paramref name="search"/>: none is longer than a user channel's, whose id is the
    /// player id, whatever its characters. No search matches every room.
    /// </summary>
    private static bool CanMatch(string? search) => string.IsNullOrEmpty(search) || search.Length <= UserChannel.MaxPlayerLength;

    /// <summary>The filters of a question whose search <see cref="CanMatch"/>.</summary>
    private static bool MatchesFilters(RoomSummary summary, RoomQuery query, long nowTicks)
    {
        if (query.Type is not null && !string.Equals(summary.RoomType, query.Type, StringComparison.Ordinal))
        {
            return false;
        }

        // The key's bytes, and not RoomId: that makes a string of every room.
        if (!string.IsNullOrEmpty(query.Search) && !ContainsIgnoreCase(summary.Id.Key.AsSpan(), query.Search))
        {
            return false;
        }

        return !query.Attention || NeedsAttention(summary, nowTicks);
    }

    /// <summary>
    /// Whether the UTF-8 bytes of <paramref name="key"/> contain <paramref name="search"/>: ASCII letters in any case,
    /// every other character as it is. A user channel's key can hold any character; an app room's is ASCII.
    /// </summary>
    private static bool ContainsIgnoreCase(ReadOnlySpan<byte> key, string search)
    {
        // CanMatch keeps a search to MaxPlayerLength characters. Each is at most 3 bytes in UTF-8, a lone half of a pair
        // too, so the buffer fits and stays small enough for the stack.
        Span<byte> buffer = stackalloc byte[search.Length * 3];
        if (!Encoding.UTF8.TryGetBytes(search, buffer, out int length))
        {
            return false;
        }

        ReadOnlySpan<byte> wanted = buffer[..length];
        for (int i = 0; i + wanted.Length <= key.Length; i++)
        {
            if (EqualsIgnoreAsciiCase(key.Slice(i, wanted.Length), wanted))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether two runs of UTF-8 bytes of the same length are equal, with ASCII letters in any case.</summary>
    private static bool EqualsIgnoreAsciiCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        for (int i = 0; i < left.Length; i++)
        {
            if (left[i] == right[i])
            {
                continue;
            }

            // Only an ASCII letter differs from its other case in the 0x20 bit alone.
            int lower = left[i] | 0x20;
            if (lower != (right[i] | 0x20) || lower < 'a' || lower > 'z')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Stuck rooms first, longest first; then rooms with problems, the latest first; then the rest, the last active first.
    /// A room that had no activity in this activation was last active when the activation began.
    /// </summary>
    private static RoomRank AttentionRank(long runningMs, long problemAt, long lastActivity, long activeSince, GrainId room)
    {
        (int group, long value) = AttentionPlace(runningMs, problemAt, lastActivity, activeSince);
        return new RoomRank(group, value, room);
    }

    /// <summary>The group and value of a room in the attention order (<see cref="AttentionRank"/>).</summary>
    private static (int Group, long Value) AttentionPlace(long runningMs, long problemAt, long lastActivity, long activeSince)
    {
        if (runningMs > StuckAfterMs)
        {
            return (0, runningMs);
        }

        if (problemAt != 0)
        {
            return (1, problemAt);
        }

        return (2, lastActivity != 0 ? lastActivity : activeSince);
    }

    /// <summary>When a room was created; one being created is as new as its activation.</summary>
    private static long Created(long createdAt, long activeSince) => createdAt != 0 ? createdAt : activeSince;

    // A turn that began after now was read began just now.
    private static long RunningMs(long startedAt, long nowTicks) => Math.Max(0, nowTicks - startedAt);

    private static DateTimeOffset? Time(long utcTicks) => utcTicks == 0 ? null : new DateTimeOffset(utcTicks, TimeSpan.Zero);

    private static long Ticks(DateTimeOffset? time) => time?.UtcTicks ?? 0;

    /// <summary>At most <paramref name="max"/> characters of a text, never cut between the two halves of a pair.</summary>
    /// <param name="text">The text.</param>
    /// <param name="max">The most characters, at least 1.</param>
    /// <returns><paramref name="text"/> itself when it is short enough; otherwise its start.</returns>
    public static string Cut(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= max)
        {
            return text;
        }

        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }

    private static string Cut(string text) => Cut(text, MaxText);

    private static string? CutOrNull(string? text) => text is null ? null : Cut(text);
}

/// <summary>
/// A room's place in an order: by <see cref="Group"/>, the lower first; then by <see cref="Value"/>, the higher first;
/// then by the room's grain id, which is its type and id, so that equal rooms keep their places and the list does not
/// jump. It ranks a silo's summaries; <see cref="RowRank"/> ranks the rows of several silos the same way.
/// </summary>
/// <param name="Group">The group: in the attention order 0 for stuck rooms, 1 for rooms with problems, 2 for the rest; 0 in the others.</param>
/// <param name="Value">What orders the rooms of a group, the higher first.</param>
/// <param name="Room">The room's grain id.</param>
internal readonly record struct RoomRank(int Group, long Value, GrainId Room) : IComparable<RoomRank>
{
    /// <inheritdoc />
    public int CompareTo(RoomRank other)
    {
        int byGroup = Group.CompareTo(other.Group);
        if (byGroup != 0)
        {
            return byGroup;
        }

        int byValue = other.Value.CompareTo(Value);
        return byValue != 0 ? byValue : Room.CompareTo(other.Room);
    }
}

/// <summary>
/// A row's place in an order, for the merge of the rows of several silos: as the <see cref="RoomRank"/> of the summary
/// the row was made of. Ties are broken by the room type, then the id, compared by code point. That orders them as their
/// grain ids do: a grain id holds the type after the same prefix for every room, then the id, in UTF-8, whose bytes
/// sort as the code points do. A user channel's id can hold any character, and UTF-16 code units sort otherwise: a
/// character above U+E000 would come after a pair of surrogates there, and before it in the grain id. Made of the
/// row's own strings, it allocates nothing.
/// </summary>
/// <param name="Group">As in <see cref="RoomRank.Group"/>.</param>
/// <param name="Value">As in <see cref="RoomRank.Value"/>.</param>
/// <param name="Type">The room type name.</param>
/// <param name="Id">The room's id.</param>
internal readonly record struct RowRank(int Group, long Value, string Type, string Id) : IComparable<RowRank>
{
    /// <inheritdoc />
    public int CompareTo(RowRank other)
    {
        int byGroup = Group.CompareTo(other.Group);
        if (byGroup != 0)
        {
            return byGroup;
        }

        int byValue = other.Value.CompareTo(Value);
        if (byValue != 0)
        {
            return byValue;
        }

        int byType = CompareByCodePoint(Type, other.Type);
        return byType != 0 ? byType : CompareByCodePoint(Id, other.Id);
    }

    /// <summary>
    /// Compares two strings as their UTF-8 bytes compare. They first differ in one UTF-16 code unit; below the
    /// surrogates that is the order of the code points. From there, the code units above the surrogates are moved
    /// below them, so that a pair of surrogates, which stands for a code point above U+FFFF, comes after them all.
    /// </summary>
    internal static int CompareByCodePoint(string left, string right)
    {
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            char a = left[i];
            char b = right[i];
            if (a != b)
            {
                return a >= 0xD800 && b >= 0xD800 ? Fixup(a).CompareTo(Fixup(b)) : a.CompareTo(b);
            }
        }

        return left.Length.CompareTo(right.Length);

        static int Fixup(char c) => c >= 0xE000 ? c - 0x800 : c + 0x2000;
    }
}
