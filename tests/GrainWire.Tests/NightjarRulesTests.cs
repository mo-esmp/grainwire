using System.Text.Json;
using NightjarSample.Contracts;
using NightjarSample.Server.Heist;

namespace GrainWire.Tests;

/// <summary>
/// The rules of the heist sample, on the heist's own clock: what is foreseen, who sees the agent, what each switch does,
/// and that no player is ever told what only the other can know. No server is involved.
/// </summary>
public class NightjarRulesTests
{
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    private static readonly string[] s_rooms = [Rooms.Cloakroom, Rooms.Hall, Rooms.Gallery];

    /// <summary>A heist that has begun, with a clock the test moves.</summary>
    private sealed class Table
    {
        public Table(ulong seed)
        {
            Do(game => game.Begin(0, seed));
        }

        public HeistState State { get; } = new();

        public long Clock { get; private set; }

        /// <summary>Everything the two were told, with the moment.</summary>
        public List<(long At, Notice Notice)> Told { get; } = [];

        public int[] Code => [.. State.Lock.Select(symbol => State.Note[symbol])];

        public T Do<T>(Func<HeistGame, T> act)
        {
            HeistGame game = new(State);
            game.Advance(Clock);
            T result = act(game);
            Told.AddRange(game.Notices.Select(notice => (Clock, notice)));
            return result;
        }

        public void Do(Action<HeistGame> act) => Do(game =>
        {
            act(game);
            return true;
        });

        /// <summary>Lets time pass as the room does: from one moment that matters to the next.</summary>
        public void Wait(long time)
        {
            long until = Clock + time;
            while (new HeistGame(State).NextMoment() is { } next && next <= until)
            {
                Assert.True(next >= Clock, "The next moment is in the past.");
                Clock = next;
                Do(static _ => { });
            }

            Clock = until;
            Do(static _ => { });
        }

        /// <summary>Waits until something holds, for four minutes of play at most.</summary>
        public void WaitUntil(Func<HeistState, bool> condition, string what)
        {
            long limit = Clock + 240_000;
            while (!condition(State))
            {
                Assert.True(Clock < limit, "Never happened: " + what);
                Wait(100);
            }
        }

        /// <summary>Takes both guards out of the game: they stay where no agent comes, for the whole test.</summary>
        public Table WithoutGuards()
        {
            foreach (GuardState guard in State.Guards)
            {
                guard.Room = Rooms.Back;
                guard.Until = 10_000_000;
            }

            return this;
        }

        /// <summary>Puts the agent into a room as if the two had got that far.</summary>
        public Table In(string room)
        {
            string[] steps = [Steps.Card, Steps.Door, Steps.Fake, Steps.Vault];
            State.Done = [.. steps[..(room switch { Rooms.Cloakroom => 0, Rooms.Hall => 1, Rooms.Gallery => 2, _ => 4 })]];
            State.Room = room;
            (Place place, double facing) = room == Rooms.Vault ? Floor.SpotOf(Things.Lark) : Floor.EntranceOf(room);
            State.Agent = Motion.Stand(place, Clock, facing, facing);
            State.Thing = room == Rooms.Vault ? Things.Lark : null;
            return this;
        }

        /// <summary>Walks up to a thing and waits until the agent is there.</summary>
        public void GoTo(string thing)
        {
            Assert.Null(Do(game => game.Go(0, 0, thing)));
            WaitUntil(state => state.Agent.End is null, "the agent is at " + thing);
            Assert.Equal(thing, State.Thing);
        }

        public string RightCoat => Things.Coat + Array.IndexOf(State.Tickets, State.Book.Single(line => line.Name == State.Owner).Ticket);

        public List<T> Of<T>(string? side = null) => [.. Told.Where(told => told.Notice.Side == side).Select(told => told.Notice.Data).OfType<T>()];
    }

    private static double Level(Table table) => table.State.Suspicion.When(table.Clock);

    // ---------------------------------------------------------------- looking ahead

    [Fact]
    public void What_the_room_foresees_with_one_timer_is_what_happens_when_time_is_followed_in_small_steps()
    {
        for (ulong seed = 1; seed <= 60; seed++)
        {
            string room = s_rooms[seed % 3];
            Table timer = new Table(seed).In(room);
            Table steps = new Table(seed).In(room);
            Random random = new((int)seed);
            for (int i = 0; i < 12; i++)
            {
                int time = random.Next(200, 6_000);
                timer.Wait(time);
                for (int left = time; left > 0;)
                {
                    int step = Math.Min(left, random.Next(1, 90));
                    steps.Wait(step);
                    left -= step;
                }

                (double x, double z) = (random.NextDouble() * 26 - 12, random.NextDouble() * 18 - 6);
                string name = random.Next(4) switch { 0 => Switches.Loop, 1 => Switches.Door, 2 => Switches.Lights, _ => Switches.Hall };
                bool on = random.Next(2) == 0;
                foreach (Table table in new[] { timer, steps })
                {
                    table.Do(game => game.Go(x, z));
                    table.Do(game => game.Flip(name, on));
                }
            }

            // The moments they were told at differ by the size of a step; what they were told, and in which order, does not.
            Assert.Equal(
                timer.Told.Select(told => (told.Notice.Side, JsonSerializer.Serialize(told.Notice.Data, s_web))),
                steps.Told.Select(told => (told.Notice.Side, JsonSerializer.Serialize(told.Notice.Data, s_web))));
        }
    }

    [Fact]
    public void Between_two_moments_that_matter_there_is_nothing_to_do()
    {
        Table table = new(7);
        int moments = 0;
        while (table.Clock < 300_000)
        {
            long next = Assert.NotNull(new HeistGame(table.State).NextMoment());
            Assert.True(next >= table.Clock);
            table.Wait(Math.Max(1, next - table.Clock));
            moments++;
        }

        // Five minutes with an agent who stands still: the guards' steps, and no tick.
        Assert.InRange(moments, 40, 200);
    }

    // ---------------------------------------------------------------- secrets

    [Fact]
    public void No_player_is_told_what_only_the_other_can_know_however_the_heist_goes()
    {
        int guardsSeen = 0;
        int guardsGone = 0;
        int handsTold = 0;
        int platesRead = 0;
        for (ulong seed = 1; seed <= 300; seed++)
        {
            Random random = new((int)seed);
            bool escape = seed % 5 == 4;
            Table table = new Table(seed).In(escape ? Rooms.Vault : s_rooms[seed % 5 % 3]);
            if (escape)
            {
                Assert.True(table.Do(game => game.Use()).Right);
            }

            string[] things = [.. Floor.AllThings];
            for (int i = 0; i < 40; i++)
            {
                int before = table.Told.Count;
                table.Wait(random.Next(100, 4_000));
                switch (random.Next(7))
                {
                    case 0: table.Do(game => game.Go(random.NextDouble() * 26 - 12, random.NextDouble() * 18 - 6)); break;
                    case 1 or 2: table.Do(game => game.Go(0, 0, things[random.Next(things.Length)])); break;
                    case 3: table.Do(game => game.Flip(random.Next(2) == 0 ? Switches.Door : Switches.Hall, random.Next(2) == 0)); break;
                    case 4: table.Do(game => game.Use()); break;
                    case 5 when escape: table.Do(game => game.Go(0, 0, Things.Shutter + Math.Min(3, table.State.ShuttersOpen))); break;
                    case 5: table.Do(game => game.Unlock([random.Next(10), random.Next(10), random.Next(10)])); break;
                    default: table.Do(game => game.Breaker(random.Next(8))); break;
                }

                foreach ((_, Notice notice) in table.Told.Skip(before))
                {
                    if (notice.Side != Sides.Hacker)
                    {
                        CheckAgentMayKnow(table.State, notice.Data);
                        guardsSeen += notice.Data is GuardEvent { Walk: not null } ? 1 : 0;
                        guardsGone += notice.Data is GuardEvent { Walk: null } ? 1 : 0;
                        handsTold += notice.Data is HandsView ? 1 : 0;
                        platesRead += notice.Data is HandsView { Plate: not null } ? 1 : 0;
                    }

                    if (notice.Side != Sides.Agent)
                    {
                        CheckHackerMayKnow(notice.Data);
                    }
                }

                HeistGame game = new(table.State);
                HeistView agent = game.View(Sides.Agent, table.Clock, false);
                CheckAgentMayKnow(table.State, agent);
                Assert.Equal(table.State.Guards.Where(guard => guard.Room == table.State.Room).Select(guard => guard.Post), agent.Guards.Select(guard => guard.Post));
                CheckHackerMayKnow(game.View(Sides.Hacker, table.Clock, false));
                HeistView nobody = game.View(null, table.Clock, false);
                Assert.Null(nobody.Desk);
                Assert.Null(nobody.Hands);
            }
        }

        // The games did go through the cases the checks are about.
        Assert.True(
            guardsSeen > 500 && guardsGone > 100 && handsTold > 500 && platesRead > 50,
            $"{guardsSeen} seen, {guardsGone} gone, {handsTold} hands, {platesRead} plates");
    }

    private static void CheckAgentMayKnow(HeistState state, object data)
    {
        Assert.False(data is DeskView or Suspicion or RadioEvent, $"The agent was told {data}");
        foreach (GuardEvent guard in (data as HeistView)?.Guards ?? (data is GuardEvent one ? [one] : []))
        {
            // Nothing from the corridor or the back rooms, but for the doorway: the wall is at -8.
            Assert.All(guard.Walk?.Path ?? [], spot => Assert.True(spot.X >= -8.9, $"The agent was told of a guard at {spot}"));
        }

        if (((data as HeistView)?.Hands ?? data as HandsView) is { } hands)
        {
            // What they have not found yet is not there, not even as "not yet".
            Assert.Equal(state.MemoRead, hands.Memo is not null);
            Assert.Equal(state.Done.Contains(Steps.Fake), hands.Symbols is not null);
        }

        Assert.Null((data as HeistView)?.Desk);
    }

    private static void CheckHackerMayKnow(object data)
    {
        Assert.False(data is HandsView, "The hacker was told what the agent sees");
        Assert.Null((data as HeistView)?.Hands);
    }

    [Fact]
    public void How_long_the_guard_will_stand_is_told_to_nobody()
    {
        Table table = new(3);
        table.Wait(120_000);

        // A walk ends where its path does. For one who stands there is no end to read: only where, since when, and how.
        List<Walk> standing = [.. table.Of<GuardEvent>(Sides.Hacker).Select(guard => guard.Walk).OfType<Walk>().Where(walk => walk.Path.Count == 1)];
        Assert.NotEmpty(standing);
        Assert.All(standing, walk => Assert.Equal(0, walk.Pace));
        Assert.Equal(
            ["at", "facing", "from", "pace", "path", "sway"],
            JsonSerializer.SerializeToElement(standing[0], s_web).EnumerateObject().Select(property => property.Name).Order());
    }

    [Fact]
    public void Codes_coats_paintings_and_the_guards_timing_are_different_in_every_heist()
    {
        List<Table> tables = [.. Enumerable.Range(1, 200).Select(seed => new Table((ulong)seed))];
        Assert.True(tables.Select(table => string.Join(",", table.State.Lock)).Distinct().Count() > 60);
        Assert.True(tables.Select(table => string.Join(",", table.Code)).Distinct().Count() > 150);
        Assert.True(tables.Select(table => table.State.Guards[0].Until).Distinct().Count() > 150);
        Assert.Equal(10, tables.Select(table => table.State.Owner).Distinct().Count());
        Assert.Equal(8, tables.Select(table => table.RightCoat).Distinct().Count());
        Assert.Equal(4, tables.Select(table => table.State.Fake).Distinct().Count());
        Assert.All(tables, table =>
        {
            HeistState state = table.State;
            Assert.Equal(3, state.Lock.Distinct().Count());
            Assert.Equal(6, state.Note.Values.Distinct().Count());
            Assert.Equal(10, state.Book.Select(line => line.Ticket).Distinct().Count());
            Assert.Equal(8, state.Tickets.Intersect(state.Book.Select(line => line.Ticket)).Count());

            // One painting differs from the catalogue, in one detail.
            int[] different = [.. state.Catalogue.Zip(state.Pictures, (right, hung) => right.Details.Zip(hung.Details).Count(pair => pair.First != pair.Second))];
            Assert.Equal(1, different.Sum());
            Assert.Equal(1, different[state.Fake]);
        });
    }

    [Fact]
    public void The_breakers_have_every_shutters_symbols_once_and_some_the_other_way_round()
    {
        for (ulong seed = 1; seed <= 200; seed++)
        {
            Table table = new Table(seed).In(Rooms.Vault);
            table.Do(game => game.Use());
            string[] breakers = [.. table.State.Breakers.Select(pair => string.Join(" ", pair))];
            Assert.Equal(8, breakers.Distinct().Count());
            Assert.Equal(4, table.State.Plates.Select(pair => string.Join(" ", pair)).Intersect(breakers).Count());
            Assert.True(table.State.Plates.Count(pair => breakers.Contains($"{pair[1]} {pair[0]}")) >= 2);
        }
    }

    // ---------------------------------------------------------------- who sees the agent

    [Fact]
    public void Standing_in_the_cameras_sweep_sets_off_the_alarm_and_a_loop_hides_the_agent()
    {
        Table seen = new Table(11).WithoutGuards().In(Rooms.Gallery);
        seen.Do(game => game.Go(-2, -1));
        seen.Wait(16_000);
        Assert.Contains(seen.Of<AlarmView>(), alarm => alarm.Cause == Causes.Camera);
        Assert.Contains(seen.Of<Suspicion>(Sides.Hacker), suspicion => suspicion is { Cause: Causes.Camera, Rate: > 0 });

        Table hidden = new Table(11).WithoutGuards().In(Rooms.Gallery);
        hidden.Do(game => game.Flip(Switches.Loop, true));
        hidden.Do(game => game.Go(-2, -1));
        hidden.Wait(HeistGame.LoopTime - 100);
        Assert.Empty(hidden.Of<AlarmView>());
        Assert.Equal(HeistGame.Rest, Level(hidden), 3);
    }

    [Fact]
    public void Suspicion_settles_when_the_agent_is_out_of_sight_again()
    {
        Table table = new Table(11).WithoutGuards().In(Rooms.Gallery);
        table.Do(game => game.Go(-2, -1));
        table.WaitUntil(state => state.Suspicion.Cause == Causes.Camera, "the camera sees the agent");
        table.Wait(500);
        double before = Level(table);
        Assert.True(before > .3);
        table.Do(game => game.Flip(Switches.Loop, true));
        Assert.Equal(Causes.Calm, table.State.Suspicion.Cause);
        table.Wait(5_000);
        Assert.InRange(Level(table), before - .31, before - .29);
        Assert.Empty(table.Of<AlarmView>());
    }

    [Fact]
    public void Where_the_agent_starts_in_the_cloakroom_and_the_gallery_nobody_ever_sees_them()
    {
        foreach (string room in new[] { Rooms.Cloakroom, Rooms.Gallery })
        {
            for (ulong seed = 1; seed <= 40; seed++)
            {
                Table table = new Table(seed).In(room);
                table.Wait(180_000);
                Assert.Empty(table.Of<AlarmView>());
                Assert.All(table.Of<Suspicion>(Sides.Hacker), suspicion => Assert.Equal(Causes.Calm, suspicion.Cause));
                Assert.NotEmpty(table.Of<GuardEvent>(Sides.Agent));
            }
        }
    }

    [Theory]
    [InlineData(Rooms.Cloakroom, 11, 4.4)]
    [InlineData(Rooms.Hall, 1, 8.75)]
    [InlineData(Rooms.Gallery, -6.3, 1.5)]
    public void Whoever_stays_in_the_open_is_found_in_every_room(string room, double x, double z)
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            Table table = new Table(seed).In(room);
            table.State.Loop = new Spell(true, 10_000_000);
            table.State.Agent = Motion.Stand(new Place(x, z), table.Clock, 0, 0);
            table.WaitUntil(state => state.Stage == Stages.Alarm, "a guard finds the agent");
            Assert.Equal(Causes.Guard, table.State.AlarmCause);
        }
    }

    [Theory]
    [InlineData(Rooms.Gallery, Switches.Lights, 3.4, -3.7, 3.4, 2.3)]
    [InlineData(Rooms.Hall, Switches.Hall, -7, 8.75, -1, 8.75)]
    public void In_the_dark_a_guard_sees_less_far(string room, string name, double guardX, double guardZ, double x, double z)
    {
        // The guard looks down the room at an agent six metres away, in the open.
        foreach (bool dark in new[] { false, true })
        {
            Table table = new Table(9).WithoutGuards().In(room);
            table.State.Loop = new Spell(true, 10_000_000);
            table.Do(game => game.Flip(name, !dark));
            Place guard = new(guardX, guardZ);
            Place agent = new(x, z);
            table.State.Guards[0].Room = room;
            table.State.Guards[0].Motion = Motion.Stand(guard, table.Clock, guard.Toward(agent), guard.Toward(agent));
            table.State.Agent = Motion.Stand(agent, table.Clock, 0, 0);
            table.Wait(5_000);
            Assert.Equal(!dark, table.Of<AlarmView>().Count > 0);
        }
    }

    [Fact]
    public void Statues_pillars_coats_and_walls_hide_the_agent()
    {
        Assert.False(Floor.IsInSight(new Place(.4, -3), new Place(.4, 3)));
        Assert.True(Floor.IsInSight(new Place(3, -3), new Place(3, 3)));
        Assert.True(Floor.IsInSight(new Place(-3, 3), new Place(-.5, 5.4)));    // over the bench
        Assert.False(Floor.IsInSight(new Place(-6.8, 8.75), new Place(1.9, 6.9)));    // behind a pillar
        Assert.False(Floor.IsInSight(new Place(11, 5.3), new Place(10.45, 2.65)));    // between the racks
        Assert.False(Floor.IsInSight(new Place(6, 7), new Place(10, 7)));    // the wall to the lobby
    }

    // ---------------------------------------------------------------- the desk

    [Fact]
    public void A_locked_door_holds_the_guard_who_grows_suspicious_until_it_opens()
    {
        Table table = new Table(21).In(Rooms.Gallery);
        GuardState guard = table.State.Guards[0];
        Assert.Null(table.Do(game => game.Flip(Switches.Door, true)));
        table.WaitUntil(_ => guard.Stuck, "the guard stands before the door");
        Assert.Equal(Rooms.Corridor, guard.Room);
        Assert.Empty(table.Of<GuardEvent>(Sides.Agent));
        double before = Level(table);
        table.Wait(4_000);
        Assert.InRange(Level(table), before + .31, before + .33);

        table.Do(game => game.Flip(Switches.Door, false));
        Assert.Equal(Rooms.Gallery, guard.Room);
        Assert.Single(table.Of<GuardEvent>(Sides.Agent));
        Assert.Equal(Causes.Calm, table.State.Suspicion.Cause);

        // It is in the doorway now, and the door cannot be locked on it.
        Assert.Equal("doorway", table.Do(game => game.Flip(Switches.Door, true))?.Code);
        Assert.False(table.State.Door);
        table.Wait(2_000);
        Assert.Null(table.Do(game => game.Flip(Switches.Door, true)));
    }

    [Fact]
    public void A_door_that_stays_locked_sets_off_the_alarm()
    {
        Table table = new(21);
        table.Do(game => game.Flip(Switches.Door, true));
        table.WaitUntil(state => state.Stage == Stages.Alarm, "the guard has had enough");
        Assert.Equal(Causes.Door, table.State.AlarmCause);
        Assert.False(table.State.Door);
    }

    [Theory]
    [InlineData(Switches.Loop, true, HeistGame.LoopTime, HeistGame.TapeTime, "taping")]
    [InlineData(Switches.Lights, false, HeistGame.DarkTime, HeistGame.WatchedTime, "watched")]
    [InlineData(Switches.Hall, false, HeistGame.DarkTime, HeistGame.WatchedTime, "watched")]
    public void A_loop_and_the_dark_last_twenty_seconds_and_need_a_rest(string name, bool on, int lasts, int rests, string code)
    {
        Table table = new Table(4).WithoutGuards();
        table.Do(game => game.Flip(name, on));
        table.Wait(lasts - 1);
        Assert.Equal([on], table.Of<SwitchedEvent>().Select(switched => switched.On));
        table.Wait(1);
        Assert.Equal([on, !on], table.Of<SwitchedEvent>().Select(switched => switched.On));

        Assert.Equal(code, table.Do(game => game.Flip(name, on))?.Code);
        table.Wait(rests);
        Assert.Null(table.Do(game => game.Flip(name, on)));
        Assert.Equal(3, table.Of<SwitchedEvent>().Count);
    }

    // ---------------------------------------------------------------- the five puzzles

    [Fact]
    public void The_key_card_is_in_the_coat_of_the_name_on_the_memo_and_opens_the_gallery()
    {
        Table table = new Table(8).WithoutGuards();
        table.GoTo(Things.Memo);
        Assert.Equal(table.State.Owner, table.Of<HandsView>(Sides.Agent)[^1].Memo);
        Assert.Equal("nothing-here", table.Do(game => game.Use()).Refusal?.Code);

        // Without the card the door stays shut, and there is no way around it.
        table.GoTo(Things.Door);
        Assert.Empty(table.State.Done);
        table.Do(game => game.Go(0, 3));
        table.Wait(5_000);
        Assert.Equal(Rooms.Hall, table.State.Room);

        string wrong = Enumerable.Range(0, 8).Select(i => Things.Coat + i).First(coat => coat != table.RightCoat);
        table.GoTo(wrong);
        Assert.Equal((false, null), table.Do(game => game.Use()));
        Assert.Equal(HeistGame.Rest + .2, Level(table), 3);
        table.GoTo(table.RightCoat);
        Assert.Equal((true, null), table.Do(game => game.Use()));
        Assert.Equal("done", table.Do(game => game.Use()).Refusal?.Code);
        table.GoTo(Things.Door);
        Assert.Equal([Steps.Card, Steps.Door], table.Of<DoneEvent>().Select(done => done.Step));
        table.Do(game => game.Go(0, 0, Things.Door));
        table.Wait(3_000);
        Assert.Equal(Rooms.Gallery, table.State.Room);
    }

    [Fact]
    public void Behind_the_fake_painting_are_the_symbols_and_a_real_one_makes_the_guards_listen()
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            Table table = new Table(seed).WithoutGuards().In(Rooms.Gallery);
            table.State.Loop = new Spell(true, 10_000_000);
            table.GoTo(Things.Picture + (table.State.Fake + 1) % 4);
            Assert.Equal((false, null), table.Do(game => game.Use()));
            Assert.Equal(HeistGame.Rest + .3, Level(table), 3);
            Assert.All(table.Of<HandsView>(Sides.Agent), hands => Assert.Null(hands.Symbols));
            table.GoTo(Things.Picture + table.State.Fake);
            Assert.Equal((true, null), table.Do(game => game.Use()));
            Assert.Equal(table.State.Lock, table.Of<HandsView>(Sides.Agent)[^1].Symbols);
            Assert.Equal(Steps.Fake, Assert.Single(table.Of<DoneEvent>()).Step);
        }
    }

    [Fact]
    public void The_vault_opens_with_the_hackers_digits_and_only_from_its_lock()
    {
        Table table = new Table(8).WithoutGuards().In(Rooms.Gallery);
        table.State.Loop = new Spell(true, 10_000_000);
        Assert.Equal("not-at-vault", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);
        table.Do(game => game.Go(-6.5, 3.2));    // next to the lock means the lock
        Assert.Equal("not-at-vault", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);    // on the way
        table.Wait(8_000);
        Assert.Equal(Things.Lock, table.Of<HandsView>(Sides.Agent)[^1].At);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock([1, 2])).Refusal?.Code);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock(null)).Refusal?.Code);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock([1, 2, 10])).Refusal?.Code);

        table.Do(game => game.Go(-10, 3));
        table.Wait(3_000);
        Assert.Equal(Rooms.Gallery, table.State.Room);    // the door is shut
        table.GoTo(Things.Lock);
        Assert.True(table.Do(game => game.Unlock(table.Code)).Open);
        table.Do(game => game.Go(0, 0, Things.Lock));
        table.Wait(4_000);
        Assert.Equal((Rooms.Vault, Things.Lark), (table.State.Room, table.State.Thing));
        Assert.Equal((true, null), table.Do(game => game.Use()));
        Assert.Equal(Stages.Escape, table.State.Stage);
    }

    [Fact]
    public void Guessing_at_the_lock_sets_off_the_alarm()
    {
        Table table = new Table(8).WithoutGuards().In(Rooms.Gallery);
        table.State.Loop = new Spell(true, 10_000_000);
        table.GoTo(Things.Lock);
        int[] wrong = [.. table.Code.Select(digit => (digit + 1) % 10)];
        for (int guess = 0; guess < 4; guess++)
        {
            Assert.Equal((false, null), table.Do(game => game.Unlock(wrong)));
        }

        Assert.Equal((Stages.Alarm, Causes.Lock), (table.State.Stage, table.State.AlarmCause));
        Assert.Equal("alarm", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);
    }

    // ---------------------------------------------------------------- the way out

    [Fact]
    public void Each_shutter_opens_with_its_own_breaker_in_turn_and_the_street_is_behind_the_last()
    {
        Table table = new Table(6).In(Rooms.Vault);
        Assert.Equal("playing", table.Do(game => game.Breaker(0)).Refusal?.Code);
        table.Do(game => game.Use());
        Assert.Equal("escape", table.Do(game => game.Flip(Switches.Hall, false))?.Code);
        for (int i = 0; i < HeistGame.Shutters; i++)
        {
            table.GoTo(Things.Shutter + i);
            string[] plate = table.State.Plates[i];
            Assert.Equal(plate, table.Of<HandsView>(Sides.Agent)[^1].Plate);
            int right = Array.FindIndex(table.State.Breakers, pair => pair.SequenceEqual(plate));
            if (i == 1)
            {
                Assert.Equal((false, null), table.Do(game => game.Breaker((right + 1) % 8)));
                Assert.Equal("jammed", table.Do(game => game.Breaker(right)).Refusal?.Code);
                table.Wait(HeistGame.JamTime);
            }

            Assert.Equal((true, null), table.Do(game => game.Breaker(right)));
        }

        Assert.Equal(Stages.Won, table.State.Stage);
        Assert.True(Assert.Single(table.Of<OverEvent>()).Won);
        Assert.Equal([0, 1, 1, 2, 3, 4], (int[])[0, .. table.Of<EscapeView>().Select(escape => escape.Open)]);
        Assert.Null(new HeistGame(table.State).NextMoment());
        Assert.Equal("over", table.Do(game => game.Go(0, 3))?.Code);
    }

    [Fact]
    public void After_ninety_seconds_the_police_are_there_and_the_way_out_can_be_tried_again()
    {
        Table table = new Table(6).In(Rooms.Vault);
        table.Do(game => game.Use());
        table.Do(game => game.Go(11, 11));    // a shut shutter lets nobody through
        table.Wait(HeistGame.EscapeTime - 1);
        Assert.Equal((Stages.Escape, Rooms.Vault), (table.State.Stage, table.State.Room));
        table.Wait(1);
        Assert.Equal(Stages.Lost, table.State.Stage);
        Assert.False(Assert.Single(table.Of<OverEvent>()).Won);
        string[][] before = table.State.Plates;

        table.Do(game => game.Retry(table.Clock));
        Assert.Equal((Stages.Escape, 0, 1), (table.State.Stage, table.State.ShuttersOpen, table.State.Tries));
        Assert.NotEqual(before.SelectMany(plate => plate), table.State.Plates.SelectMany(plate => plate));
        table.Wait(HeistGame.EscapeTime);
        Assert.Equal((Stages.Lost, 2), (table.State.Stage, table.State.Tries));
    }

    [Fact]
    public void When_the_shutters_come_down_the_guards_run_out_of_the_agents_way()
    {
        for (ulong seed = 1; seed <= 60; seed++)
        {
            Table table = new(seed);
            table.Wait((long)seed * 2_100);
            table.State.Stage = Stages.Playing;
            table.In(Rooms.Vault);
            table.Do(game => game.Use());
            table.Wait(12_000);
            Assert.All(table.State.Guards, guard => Assert.True(guard.Room is Rooms.Back or Rooms.Corridor, $"Seed {seed}: post {guard.Post} is in the {guard.Room}"));
        }
    }

    // ---------------------------------------------------------------- the alarm

    [Theory]
    [InlineData(Rooms.Cloakroom, 11, 4.4)]
    [InlineData(Rooms.Hall, 1, 8.75)]
    [InlineData(Rooms.Gallery, -2, -1)]
    public void After_an_alarm_the_two_start_again_in_the_same_room_with_the_same_codes(string room, double x, double z)
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            Table table = new Table(seed).In(room);
            int[] code = table.Code;
            string[] done = [.. table.State.Done];
            table.State.Agent = Motion.Stand(new Place(x, z), table.Clock, 0, 0);
            table.WaitUntil(state => state.Stage == Stages.Alarm, "the agent is seen");
            Assert.Equal("alarm", table.Do(game => game.Go(0, 3))?.Code);
            GuardState? chaser = table.State.AlarmCause == Causes.Guard ? table.State.Guards.Single(guard => guard.Room == room) : null;
            table.Wait(table.State.AlarmAt + HeistGame.AlarmTime - 1 - table.Clock);
            Assert.Equal(Stages.Alarm, table.State.Stage);

            // The guard who saw them runs to the agent, and gets there.
            if (chaser is not null)
            {
                Assert.InRange(chaser.Motion.When(table.Clock).Place.To(new Place(x, z)), .5, 1.6);
            }

            table.Wait(1);
            Assert.Equal((Stages.Playing, 1), (table.State.Stage, table.State.Tries));
            Assert.Equal((room, Floor.EntranceOf(room).Place), (table.State.Room, table.State.Agent.When(table.Clock).Place));
            Assert.Equal(done, table.State.Done);
            Assert.Equal(code, table.Code);
            Assert.Equal(HeistGame.Rest, Level(table), 3);
            Assert.Equal(2, table.Of<HeistView>(Sides.Agent).Count);
            Assert.Equal(2, table.Of<HeistView>(Sides.Hacker).Count);
        }
    }

    // ---------------------------------------------------------------- walking

    [Fact]
    public void A_walk_never_leads_through_a_wall_or_what_stands_in_a_room()
    {
        Random random = new(1);
        Place from = Floor.EntranceOf(Rooms.Cloakroom).Place;
        HashSet<string> rooms = [];
        for (int i = 0; i < 3_000; i++)
        {
            Place[] route = Floor.Route(from, new Place(random.NextDouble() * 28 - 13, random.NextDouble() * 20 - 7), Gates.Street);
            Assert.Equal(from, route[0]);
            for (int leg = 1; leg < route.Length; leg++)
            {
                double length = route[leg - 1].To(route[leg]);
                for (double done = 0; done <= length; done += .05)
                {
                    double x = route[leg - 1].X + (route[leg].X - route[leg - 1].X) * done / length;
                    double z = route[leg - 1].Z + (route[leg].Z - route[leg - 1].Z) * done / length;
                    rooms.Add(Rooms.Of(new Place(x, z)));
                    Assert.False(Math.Abs(x - .4) < 1.5 && Math.Abs(z) < 1.35, $"Through the statue's ropes at {x}, {z}");
                    Assert.False(Math.Abs(x + 4.3) < 1 && Math.Abs(z - .7) < .65, $"Through a showcase at {x}, {z}");
                    Assert.False(Math.Abs(x - 10.85) < 1.7 && Math.Abs(z - 2) < .35, $"Through the coats at {x}, {z}");
                    Assert.False(Math.Abs(x - 1.9) < .45 && Math.Abs(z - 7.5) < .45, $"Through a pillar at {x}, {z}");
                    Assert.False(Math.Abs(z - 6) < .1 && !(Math.Abs(x) < 1 || Math.Abs(x - 11) < .7), $"Through a wall at {x}, {z}");
                    Assert.False(Math.Abs(x + 8) < .1 && Math.Abs(z - 3.4) > .7, $"Through the west wall at {x}, {z}");
                    Assert.False(Math.Abs(x - 8) < .1 && Math.Abs(z - 9) > 1, $"Through the east wall at {x}, {z}");
                }
            }

            from = route[^1];
        }

        Assert.Equal(4, rooms.Count);
    }

    [Fact]
    public void Everything_there_is_to_use_can_be_walked_up_to()
    {
        Place start = Floor.EntranceOf(Rooms.Cloakroom).Place;
        Assert.Equal([], Floor.AllThings.Where(thing => Floor.Route(start, Floor.SpotOf(thing).Place, Gates.None)[^1] != Floor.SpotOf(thing).Place));
    }

    [Fact]
    public void Someone_on_a_walk_turns_and_moves_without_a_jump()
    {
        Motion walk = new([new Place(0, 0), new Place(0, 2), new Place(2, 2)], 2, 1_000, Math.PI / 2, 0, .3);
        Assert.Equal(3_000, walk.End);
        Assert.Equal((new Place(0, 0), Math.PI / 2), walk.When(0));
        Assert.Equal(new Place(0, 1), walk.When(1_500).Place);
        Assert.Equal(new Place(1, 2), walk.When(2_500).Place);
        Assert.Equal(new Place(2, 2), walk.When(9_000).Place);
        (Place place, double look) = walk.When(1_000);
        for (long time = 1_010; time < 3_500; time += 10)
        {
            (Place nextPlace, double nextLook) = walk.When(time);
            Assert.True(place.To(nextPlace) < .021);
            Assert.True(Math.Abs(nextLook - look) < .06);
            (place, look) = (nextPlace, nextLook);
        }
    }

    // ---------------------------------------------------------------- a whole heist

    [Fact]
    public void A_pair_that_talks_can_win_every_heist_without_an_alarm()
    {
        List<long> times = [];
        List<string> lost = [];
        for (ulong seed = 1; seed <= 150; seed++)
        {
            Table table = new(seed);
            try
            {
                times.Add(PlayWell(table));
            }
            catch (Exception)
            {
                HeistState state = table.State;
                lost.Add($"seed {seed}: {state.AlarmCause} in the {state.Room} at {state.Agent.When(state.At).Place} with {string.Join(",", state.Done)}, guards {string.Join(" and ", state.Guards.Select(guard => guard.Room))}");
            }
        }

        Assert.True(lost.Count == 0, $"{lost.Count} heists were lost:\n{string.Join("\n", lost.Take(20))}");

        // Without a single mistake it takes some minutes.
        Assert.InRange(times.Average() / 60_000, 2.5, 8);
    }

    /// <summary>Plays a whole heist the way two who talk to each other would, and returns how long it took.</summary>
    private static long PlayWell(Table table)
    {
        HeistState state = table.State;
        GuardState gallery = state.Guards[0];
        GuardState hall = state.Guards[1];
        void Talk() => table.Wait(6_000);
        void WaitForLoop()
        {
            table.WaitUntil(_ => gallery.Room is Rooms.Back or Rooms.Hall && !(state.Loop.Until > table.Clock), "the guard is gone and a loop is taped");
            Assert.Null(table.Do(game => game.Flip(Switches.Loop, true)));
        }

        // The cloakroom: the hacker says when the guard has looked in, and whose number it is.
        table.WaitUntil(_ => state.Radio.EndsWith("Back through the hall.", StringComparison.Ordinal), "the cloakroom was checked");
        table.GoTo(Things.Memo);
        Talk();
        table.GoTo(table.RightCoat);
        Assert.True(table.Do(game => game.Use()).Right);

        // The hall: behind the desk in the lobby until the guard is in the cloakroom, then across in the dark.
        table.Do(game => game.Go(13.3, 9.3));
        table.WaitUntil(_ => hall.Room == Rooms.Cloakroom && gallery.Room != Rooms.Hall, "the way through the hall is free");
        Assert.Null(table.Do(game => game.Flip(Switches.Hall, false)));
        table.GoTo(Things.Door);
        table.Do(game => game.Go(0, 0, Things.Door));

        // The gallery: from behind the statue to one painting and back in every loop, while the guard is on the way round.
        for (int i = 0; !state.Done.Contains(Steps.Fake); i++)
        {
            WaitForLoop();
            table.GoTo(Things.Picture + i);
            Talk();
            Assert.Equal(i == state.Fake, i == state.Fake && table.Do(game => game.Use()).Right);
            table.Do(game => game.Go(Floor.EntranceOf(Rooms.Gallery).Place.X, Floor.EntranceOf(Rooms.Gallery).Place.Z));
            table.WaitUntil(_ => state.Agent.End is null, "the agent is behind the statue again");
        }

        WaitForLoop();
        table.GoTo(Things.Lock);
        Talk();
        Assert.True(table.Do(game => game.Unlock(table.Code)).Open);
        table.Do(game => game.Go(0, 0, Things.Lark));
        table.Wait(3_000);
        Assert.True(table.Do(game => game.Use()).Right);

        // Out: read the shutter, find the breaker.
        for (int i = 0; i < HeistGame.Shutters; i++)
        {
            table.GoTo(Things.Shutter + i);
            Talk();
            Assert.True(table.Do(game => game.Breaker(Array.FindIndex(state.Breakers, pair => pair.SequenceEqual(state.Plates[i])))).Right);
        }

        Assert.Equal((Stages.Won, 0), (state.Stage, state.Tries));
        return state.OverAt!.Value;
    }
}
