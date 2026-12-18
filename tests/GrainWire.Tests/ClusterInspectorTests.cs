using System.Net;
using GrainWire.Internal;

namespace GrainWire.Tests;

/// <summary>
/// Asking every silo and merging the answers, with fake silos and a clock the tests move: no cluster, and no outcome
/// that depends on how long anything takes.
/// </summary>
public sealed class ClusterInspectorTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(3);
    private static readonly DateTimeOffset s_start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly RoomQuery s_all = new(null, null, false, RoomSort.Members, 100);

    [Fact]
    public async Task Answers_are_merged_in_the_order_asked_for_and_cut_to_the_limit()
    {
        FakeSilos cluster = new();
        FakeInspector a = cluster.Add(1);
        FakeInspector b = cluster.Add(2);
        a.Rows = [Row("chess", "a1", a.Silo, members: 9, commands: 1), Row("chess", "a2", a.Silo, members: 4, commands: 7)];
        a.Matched = 40;
        b.Rows = [Row("chess", "b1", b.Silo, members: 6, commands: 3), Row("chat", "b2", b.Silo, members: 2, commands: 9)];
        b.Matched = 2;
        a.Problems = [Problem("a-new", s_start.AddSeconds(5)), Problem("a-old", s_start.AddSeconds(1))];
        a.ProblemsMatched = 12;
        b.Problems = [Problem("b-mid", s_start.AddSeconds(3))];
        b.ProblemsMatched = 1;
        ClusterInspector inspector = new(cluster);

        ClusterRooms byMembers = await inspector.RoomsAsync(s_all with { Limit = 3 }, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["a1", "b1", "a2"], byMembers.Rooms.Select(row => row.Id));
        Assert.Equal(42, byMembers.Matched);
        Assert.False(byMembers.Missing.Any);

        ClusterRooms byCommands = await inspector.RoomsAsync(s_all with { Sort = RoomSort.Commands, Limit = 0 }, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["b2"], byCommands.Rooms.Select(row => row.Id));
        // Each silo clamps the limit itself; the merge cuts to the same.
        Assert.Equal(0, a.LastQuery?.Limit);

        ClusterProblems problems = await inspector.ProblemsAsync(null, 2, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["a-new", "b-mid"], problems.Problems.Select(problem => problem.Message));
        Assert.Equal(13, problems.Matched);

        ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal([a.Silo, b.Silo], overview.Silos.Select(silo => silo.Silo));
        Assert.False(overview.Missing.Any);
    }

    [Fact]
    public async Task A_room_two_silos_list_is_shown_once_by_the_later_activation()
    {
        FakeSilos cluster = new();
        FakeInspector a = cluster.Add(1);
        FakeInspector b = cluster.Add(2);
        a.Rows = [Row("chess", "moved", a.Silo, members: 2, activeSince: s_start.AddSeconds(10)), Row("chess", "other", a.Silo, members: 1)];
        a.Matched = 2;
        b.Rows = [Row("chess", "moved", b.Silo, members: 3, activeSince: s_start)];
        b.Matched = 1;

        ClusterRooms rooms = await new ClusterInspector(cluster).RoomsAsync(s_all, CancellationToken.None).WaitAsync(s_wait);

        Assert.Equal([("moved", a.Silo), ("other", a.Silo)], rooms.Rooms.Select(row => (row.Id, row.Silo)));
        Assert.Equal(2, rooms.Matched);
    }

    [Fact]
    public async Task A_silo_that_hangs_costs_the_limit_once_and_is_named()
    {
        ManualClock clock = new();
        FakeSilos cluster = new();
        FakeInspector hangs = cluster.Add(1);
        FakeInspector late = cluster.Add(2);
        FakeInspector named = cluster.Add(3, known: false);
        hangs.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        late.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        named.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        late.Peers = [Peer(late.Silo), Peer(hangs.Silo), Peer(named.Silo)];
        late.Rows = [Row("chess", "late", late.Silo, members: 1)];
        named.Rows = [Row("chess", "named", named.Silo, members: 2)];
        try
        {
            ClusterInspector inspector = new(cluster) { Limit = s_limit, Time = clock };
            Task<ClusterRooms> asking = inspector.RoomsAsync(s_all, CancellationToken.None);
            await Task.WhenAll(hangs.Asked.Task, late.Asked.Task).WaitAsync(s_wait);

            // Half the limit on, one answer names a silo the host did not know: it is asked then, not after the limit.
            clock.Advance(s_limit / 2);
            late.Gate.SetResult();
            await named.Asked.Task.WaitAsync(s_wait);

            // The limit of the first ends; that of the one asked later has half to go, and it answers within it.
            clock.Advance(s_limit / 2);
            named.Gate.SetResult();
            ClusterRooms rooms = await asking.WaitAsync(s_wait);

            Assert.Equal(["named", "late"], rooms.Rooms.Select(row => row.Id));
            Assert.Equal([hangs.Silo], rooms.Missing.NoAnswer);
            Assert.Empty(rooms.Missing.OlderVersion);
            Assert.True(rooms.Missing.Any);
            Assert.Equal(1, hangs.Calls);
        }
        finally
        {
            cluster.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_silo_that_throws_is_named_and_the_others_answers_are_there()
    {
        FakeSilos cluster = new();
        FakeInspector fails = cluster.Add(1);
        FakeInspector answers = cluster.Add(2);
        fails.Throws = true;
        answers.Peers = [Peer(fails.Silo), Peer(answers.Silo)];
        answers.Rows = [Row("chess", "there", answers.Silo, members: 1)];
        answers.Matched = 1;
        answers.Problems = [Problem("there", s_start)];
        answers.ProblemsMatched = 1;
        answers.Details = new RoomDetails { Room = answers.Rows[0] };
        ClusterInspector inspector = new(cluster);

        ClusterRooms rooms = await inspector.RoomsAsync(s_all, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["there"], rooms.Rooms.Select(row => row.Id));
        Assert.Equal([fails.Silo], rooms.Missing.NoAnswer);

        ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal([answers.Silo], overview.Silos.Select(silo => silo.Silo));
        Assert.Equal([fails.Silo], overview.Missing.NoAnswer);

        ClusterProblems problems = await inspector.ProblemsAsync(null, 10, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["there"], problems.Problems.Select(problem => problem.Message));
        Assert.Equal([fails.Silo], problems.Missing.NoAnswer);

        ClusterRoom room = await inspector.RoomAsync("chess", "there", CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(answers.Silo, room.Silo);

        // Another room nobody that answered has: it may be on the silo that failed.
        ClusterRoom absent = await inspector.RoomAsync("chess", "absent", CancellationToken.None).WaitAsync(s_wait);
        Assert.Null(absent.Details);
        Assert.Null(absent.Silo);
        Assert.Equal([fails.Silo], absent.Missing.NoAnswer);
    }

    [Fact]
    public async Task A_silo_another_one_names_is_asked_too()
    {
        FakeSilos cluster = new();
        FakeInspector known = cluster.Add(1);
        FakeInspector named = cluster.Add(2, known: false);
        known.Peers = [Peer(known.Silo), Peer(named.Silo)];
        known.Rows = [Row("chess", "known", known.Silo, members: 1)];
        known.Matched = 1;
        named.Peers = [Peer(known.Silo), Peer(named.Silo)];
        named.Rows = [Row("chess", "named", named.Silo, members: 2)];
        named.Matched = 1;

        ClusterRooms rooms = await new ClusterInspector(cluster).RoomsAsync(s_all, CancellationToken.None).WaitAsync(s_wait);

        Assert.Equal(["named", "known"], rooms.Rooms.Select(row => row.Id));
        Assert.Equal(2, rooms.Matched);
        Assert.False(rooms.Missing.Any);
        Assert.Equal((1, 1), (known.Calls, named.Calls));
    }

    [Fact]
    public async Task A_silo_nobody_who_answered_knows_is_not_missing()
    {
        FakeSilos cluster = new();
        FakeInspector gone = cluster.Add(1);
        FakeInspector answers = cluster.Add(2);
        FakeInspector oldGone = cluster.Add(3, inspector: false);
        gone.Throws = true;
        answers.Peers = [Peer(answers.Silo)];
        answers.Rows = [Row("chess", "there", answers.Silo, members: 1)];

        ClusterRooms rooms = await new ClusterInspector(cluster).RoomsAsync(s_all, CancellationToken.None).WaitAsync(s_wait);

        Assert.Equal(["there"], rooms.Rooms.Select(row => row.Id));
        Assert.False(rooms.Missing.Any);
        Assert.Equal((1, 0), (gone.Calls, oldGone.Calls));
    }

    [Fact]
    public async Task When_nobody_answers_every_silo_is_missing()
    {
        FakeSilos cluster = new();
        FakeInspector a = cluster.Add(1);
        FakeInspector b = cluster.Add(2);
        FakeInspector old = cluster.Add(3, inspector: false);
        a.Throws = true;
        b.Throws = true;
        ClusterInspector inspector = new(cluster);

        ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.Empty(overview.Silos);
        Assert.Equal([a.Silo, b.Silo], overview.Missing.NoAnswer);
        Assert.Equal([old.Silo], overview.Missing.OlderVersion);

        ClusterRoom room = await inspector.RoomAsync("chess", "anywhere", CancellationToken.None).WaitAsync(s_wait);
        Assert.Null(room.Details);
        Assert.Equal([a.Silo, b.Silo], room.Missing.NoAnswer);

        // No silo at all is no silo missing.
        ClusterOverview empty = await new ClusterInspector(new FakeSilos()).OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.Empty(empty.Silos);
        Assert.False(empty.Missing.Any);
    }

    [Fact]
    public async Task A_silo_without_rooms_is_not_asked_and_one_without_the_inspector_is_an_older_version()
    {
        FakeSilos cluster = new();
        FakeInspector current = cluster.Add(1);
        FakeInspector noRooms = cluster.Add(2, rooms: false);
        FakeInspector older = cluster.Add(3, inspector: false);
        FakeInspector namedOlder = cluster.Add(4, known: false);
        FakeInspector namedNoRooms = cluster.Add(5, known: false);
        current.Peers =
        [
            Peer(current.Silo), Peer(noRooms.Silo, rooms: false), Peer(older.Silo, inspector: false),
            Peer(namedOlder.Silo, inspector: false), Peer(namedNoRooms.Silo, rooms: false, inspector: false),
        ];
        current.Rows = [Row("chess", "current", current.Silo, members: 1)];

        ClusterOverview overview = await new ClusterInspector(cluster).OverviewAsync(CancellationToken.None).WaitAsync(s_wait);

        Assert.Equal([current.Silo], overview.Silos.Select(silo => silo.Silo));
        Assert.Empty(overview.Missing.NoAnswer);
        Assert.Equal([older.Silo, namedOlder.Silo], overview.Missing.OlderVersion);
        Assert.Equal((1, 0, 0, 0, 0), (current.Calls, noRooms.Calls, older.Calls, namedOlder.Calls, namedNoRooms.Calls));
    }

    /// <summary>
    /// A silo another one knows to be active, before its manifest has reached that one or the host, may have rooms: it is
    /// missing until an answer says what it has. One that answer says has no rooms is not.
    /// </summary>
    [Fact]
    public async Task A_silo_whose_manifest_nobody_has_yet_is_missing_until_an_answer_says_what_it_has()
    {
        FakeSilos cluster = new();
        FakeInspector known = cluster.Add(1);
        FakeInspector joined = cluster.Add(2, known: false);
        known.Peers = [Peer(known.Silo), Unknown(joined.Silo)];
        joined.Peers = [Peer(known.Silo), Peer(joined.Silo)];
        joined.Details = new RoomDetails { Room = Row("chess", "there", joined.Silo, members: 1), Outcome = LookOutcome.Ok };
        joined.Rows = [joined.Details.Room];
        joined.Matched = 1;
        Assert.True(ClusterSilos.Describe(joined.Silo, null).Unknown);
        ClusterInspector inspector = new(cluster);

        // Not found, and not "not active" either: it may be on the silo nobody could tell about.
        ClusterRoom room = await inspector.RoomAsync("chess", "there", CancellationToken.None).WaitAsync(s_wait);
        Assert.Null(room.Details);
        Assert.Equal([joined.Silo], room.Missing.NoAnswer);
        Assert.Empty(room.Missing.OlderVersion);
        ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal([known.Silo], overview.Silos.Select(silo => silo.Silo));
        Assert.Equal([joined.Silo], overview.Missing.NoAnswer);
        Assert.Equal(0, joined.Calls);

        // A room found elsewhere settles the question: the silos not heard from are not named.
        known.Details = new RoomDetails { Room = Row("chess", "here", known.Silo, members: 1), Outcome = LookOutcome.Ok };
        ClusterRoom here = await inspector.RoomAsync("chess", "here", CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(known.Silo, here.Silo);
        Assert.False(here.Missing.Any);

        // Once one answer says what it has, it is asked.
        FakeInspector informed = cluster.Add(3);
        informed.Peers = [Peer(known.Silo), Peer(joined.Silo), Peer(informed.Silo)];
        ClusterRoom found = await inspector.RoomAsync("chess", "there", CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(joined.Silo, found.Silo);
        ClusterRooms rooms = await inspector.RoomsAsync(s_all, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal(["there"], rooms.Rooms.Select(row => row.Id));
        Assert.False(rooms.Missing.Any);

        // A silo that an answer says has no rooms is not asked, and not missing.
        informed.Peers = [Peer(known.Silo), Peer(joined.Silo, rooms: false, inspector: false), Peer(informed.Silo)];
        int calls = joined.Calls;
        ClusterOverview withoutRooms = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
        Assert.False(withoutRooms.Missing.Any);
        Assert.Equal(calls, joined.Calls);
    }

    [Fact]
    public async Task The_first_silo_that_has_the_room_is_the_answer_without_waiting_for_the_others()
    {
        ManualClock clock = new();
        FakeSilos cluster = new();
        FakeInspector hangs = cluster.Add(1);
        FakeInspector hasIt = cluster.Add(2);
        FakeInspector notThere = cluster.Add(3);
        hangs.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        hasIt.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RoomRow row = Row("chess", "game", hasIt.Silo, members: 2);
        hasIt.Details = new RoomDetails { Room = row, Outcome = LookOutcome.NoAnswer };
        hasIt.Peers = [Peer(hangs.Silo), Peer(hasIt.Silo), Peer(notThere.Silo)];
        try
        {
            ClusterInspector inspector = new(cluster) { Limit = s_limit, Time = clock };
            Task<ClusterRoom> asking = inspector.RoomAsync("chess", "game", CancellationToken.None);
            await Task.WhenAll(hangs.Asked.Task, hasIt.Asked.Task, notThere.Asked.Task).WaitAsync(s_wait);
            Assert.False(asking.IsCompleted);

            // The clock never moves: the silo that hangs is not waited for.
            hasIt.Gate.SetResult();
            ClusterRoom room = await asking.WaitAsync(s_wait);

            Assert.Same(row, room.Details?.Room);
            Assert.Equal(hasIt.Silo, room.Silo);
            Assert.False(room.Missing.Any);
            Assert.Equal(("chess", "game"), hasIt.LastRoom);
        }
        finally
        {
            cluster.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_silo_first_named_by_the_answer_that_has_the_room_is_not_asked()
    {
        FakeSilos cluster = new();
        FakeInspector hasIt = cluster.Add(1);
        FakeInspector named = cluster.Add(2, known: false);
        SiloAddress older = Address(3);
        RoomRow row = Row("chess", "game", hasIt.Silo, members: 2);
        hasIt.Details = new RoomDetails { Room = row, Outcome = LookOutcome.Ok };
        hasIt.Peers = [Peer(hasIt.Silo), Peer(named.Silo), Peer(older, inspector: false)];

        ClusterRoom room = await new ClusterInspector(cluster).RoomAsync("chess", "game", CancellationToken.None).WaitAsync(s_wait);

        Assert.Same(row, room.Details?.Room);
        Assert.Equal((1, 0), (hasIt.Calls, named.Calls));

        // What is missing is as before: a silo with rooms and no inspector, named by an answer, is an older version.
        Assert.Empty(room.Missing.NoAnswer);
        Assert.Equal([older], room.Missing.OlderVersion);
    }

    [Fact]
    public async Task A_cancelled_question_ends_at_once_and_the_silo_that_hangs_is_asked_once()
    {
        ManualClock clock = new();
        FakeSilos cluster = new();
        FakeInspector hangs = cluster.Add(1);
        hangs.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using CancellationTokenSource cancel = new();
            Task<ClusterOverview> asking = new ClusterInspector(cluster) { Time = clock }.OverviewAsync(cancel.Token);
            await hangs.Asked.Task.WaitAsync(s_wait);

            await cancel.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(s_wait));
            Assert.Equal(1, hangs.Calls);
        }
        finally
        {
            cluster.ReleaseAll();
        }
    }

    [Fact]
    public void The_limit_is_more_than_nothing()
    {
        FakeSilos cluster = new();
        Assert.Equal(TimeSpan.FromSeconds(3), new ClusterInspector(cluster).Limit);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClusterInspector(cluster) { Limit = TimeSpan.Zero });
    }

    private static SiloAddress Address(int number) => SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11_000 + number), number);

    private static PeerSilo Peer(SiloAddress silo, bool rooms = true, bool inspector = true) => new(silo, rooms, inspector);

    private static PeerSilo Unknown(SiloAddress silo) => new(silo, HasRooms: false, HasInspector: false, Unknown: true);

    private static RoomRow Row(string type, string id, SiloAddress silo, int members, long commands = 0, DateTimeOffset? activeSince = null) =>
        new() { Type = type, Id = id, Silo = silo, Members = members, Commands = commands, ActiveSince = activeSince ?? s_start };

    private static RoomProblem Problem(string message, DateTimeOffset at) =>
        RoomProblem.Create(at, ProblemKind.Command, "chess", "room", null, "move", null, new InvalidOperationException(message));

    /// <summary>The silos a host knows by its manifest, each with a fake inspector; the inspector of any other throws.</summary>
    private sealed class FakeSilos : IClusterSilos
    {
        private readonly List<PeerSilo> _known = [];
        private readonly Dictionary<SiloAddress, FakeInspector> _inspectors = [];

        /// <summary>Adds a silo with an inspector that answers at once, with itself as its only peer.</summary>
        /// <param name="number">Makes the silo's address.</param>
        /// <param name="known">Whether the host's manifest lists it.</param>
        /// <param name="rooms">Whether the host's manifest says it has rooms.</param>
        /// <param name="inspector">Whether the host's manifest says it has the inspector.</param>
        public FakeInspector Add(int number, bool known = true, bool rooms = true, bool inspector = true)
        {
            SiloAddress silo = Address(number);
            FakeInspector fake = new(silo) { Peers = [new PeerSilo(silo, true, true)] };
            _inspectors.Add(silo, fake);
            if (known)
            {
                _known.Add(new PeerSilo(silo, rooms, inspector));
            }

            return fake;
        }

        public IReadOnlyList<PeerSilo> Known() => [.. _known];

        public ISiloInspectorGrain InspectorOf(SiloAddress silo) =>
            _inspectors.TryGetValue(silo, out FakeInspector? fake) ? fake : new FakeInspector(silo) { Throws = true };

        /// <summary>Lets every call that waits end, so that no test leaves one behind.</summary>
        public void ReleaseAll()
        {
            foreach (FakeInspector fake in _inspectors.Values)
            {
                fake.Gate?.TrySetResult();
            }
        }
    }

    /// <summary>
    /// A silo's inspector that answers with what the test set, after <see cref="Gate"/> when there is one, or throws as a
    /// silo that is gone does.
    /// </summary>
    private sealed class FakeInspector(SiloAddress silo) : ISiloInspectorGrain
    {
        private int _calls;

        public SiloAddress Silo { get; } = silo;
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Gate { get; set; }
        public bool Throws { get; set; }
        public IReadOnlyList<PeerSilo> Peers { get; set; } = [];
        public IReadOnlyList<RoomRow> Rows { get; set; } = [];
        public int Matched { get; set; }
        public IReadOnlyList<RoomProblem> Problems { get; set; } = [];
        public int ProblemsMatched { get; set; }
        public RoomDetails? Details { get; set; }
        public RoomQuery? LastQuery { get; private set; }
        public (string Type, string Id)? LastRoom { get; private set; }
        public int Calls => Volatile.Read(ref _calls);

        public Task<SiloOverview> Overview() =>
            AnswerAsync(() => new SiloOverview { Silo = Silo, At = s_start, Peers = Peers, Types = [new TypeCount("chess", Rows.Count, 0)] });

        public Task<SiloRooms> Rooms(RoomQuery query)
        {
            LastQuery = query;
            return AnswerAsync(() => new SiloRooms { Silo = Silo, At = s_start, Peers = Peers, Rooms = Rows, Matched = Matched });
        }

        Task<SiloProblems> ISiloInspectorGrain.Problems(string? type, int limit) =>
            AnswerAsync(() => new SiloProblems { Silo = Silo, At = s_start, Peers = Peers, Problems = Problems, Matched = ProblemsMatched });

        public Task<SiloRoom> Room(string type, string id)
        {
            LastRoom = (type, id);
            return AnswerAsync(() => new SiloRoom
            {
                Silo = Silo, At = s_start, Peers = Peers, Details = Details?.Room.Id == id ? Details : null
            });
        }

        private async Task<T> AnswerAsync<T>(Func<T> answer)
        {
            Interlocked.Increment(ref _calls);
            Asked.TrySetResult();
            if (Gate is { } gate)
            {
                await gate.Task;
            }

            if (Throws)
            {
                throw new OrleansException($"Silo {Silo} is not an active silo of the cluster.");
            }

            return answer();
        }
    }

    /// <summary>A clock that moves only when a test moves it, and fires the timers then due.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        public override DateTimeOffset GetUtcNow() => s_start.AddTicks(Interlocked.Read(ref _ticks));

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ManualTimer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Moves the clock on, then fires every timer due by then, outside the lock.</summary>
        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due = [];
            lock (_lock)
            {
                _ticks += by.Ticks;
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.DueAt <= _ticks)
                    {
                        due.Add(timer);
                    }
                }

                foreach (ManualTimer timer in due)
                {
                    _timers.Remove(timer);
                }
            }

            foreach (ManualTimer timer in due)
            {
                timer.Fire();
            }
        }

        private void Schedule(ManualTimer timer, TimeSpan dueTime)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    timer.DueAt = _ticks + dueTime.Ticks;
                    _timers.Add(timer);
                }
            }
        }

        // One-time timers are all a limit needs; a period is not kept.
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Schedule(this, dueTime);
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() => clock.Schedule(this, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
