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

        /// <summary>Takes the guard out of the game: it stays where it is, out of the gallery, for the whole test.</summary>
        public Table WithoutGuard()
        {
            State.GuardUntil = 10_000_000;
            return this;
        }

        public List<T> Of<T>(string? side = null) => [.. Told.Where(told => told.Notice.Side == side).Select(told => told.Notice.Data).OfType<T>()];
    }

    private static double Level(Table table) => table.State.Suspicion.When(table.Clock);

    // ---------------------------------------------------------------- looking ahead

    [Fact]
    public void What_the_room_foresees_with_one_timer_is_what_happens_when_time_is_followed_in_small_steps()
    {
        for (ulong seed = 1; seed <= 60; seed++)
        {
            Table timer = new(seed);
            Table steps = new(seed);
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

                (double x, double z) = (random.NextDouble() * 16 - 8, random.NextDouble() * 12 - 6);
                string name = random.Next(3) switch { 0 => Switches.Loop, 1 => Switches.Door, _ => Switches.Lights };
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
        while (table.Clock < 300_000 && table.State.Stage != Stages.Open)
        {
            long next = Assert.NotNull(new HeistGame(table.State).NextMoment());
            Assert.True(next >= table.Clock);
            table.Wait(Math.Max(1, next - table.Clock));
            moments++;
        }

        // Five minutes with an agent who stands still: the guard's steps, and no tick.
        Assert.InRange(moments, 20, 150);
    }

    // ---------------------------------------------------------------- secrets

    [Fact]
    public void No_player_is_told_what_only_the_other_can_know_however_the_heist_goes()
    {
        int guardsSeen = 0;
        int guardsGone = 0;
        int locksRead = 0;
        for (ulong seed = 1; seed <= 300; seed++)
        {
            Table table = new(seed);
            Random random = new((int)seed);
            for (int i = 0; i < 40; i++)
            {
                int before = table.Told.Count;
                table.Wait(random.Next(100, 4_000));
                switch (random.Next(5))
                {
                    case 0: table.Do(game => game.Go(random.NextDouble() * 16 - 8, random.NextDouble() * 12 - 6)); break;
                    case 1: table.Do(game => game.Go(-7.5, 3.4)); break;
                    case 2: table.Do(game => game.Flip(Switches.Door, random.Next(2) == 0)); break;
                    case 3: table.Do(game => game.Flip(Switches.Loop, random.Next(2) == 0)); break;
                    default: table.Do(game => game.Unlock([random.Next(10), random.Next(10), random.Next(10)])); break;
                }

                foreach ((_, Notice notice) in table.Told.Skip(before))
                {
                    if (notice.Side != Sides.Hacker)
                    {
                        CheckAgentMayKnow(notice.Data);
                        guardsSeen += notice.Data is GuardEvent { Walk: not null } ? 1 : 0;
                        guardsGone += notice.Data is GuardEvent { Walk: null } ? 1 : 0;
                        locksRead += notice.Data is LockEvent ? 1 : 0;
                    }

                    if (notice.Side != Sides.Agent)
                    {
                        CheckHackerMayKnow(notice.Data);
                    }
                }

                HeistGame game = new(table.State);
                HeistView agent = game.View(Sides.Agent, table.Clock, false);
                CheckAgentMayKnow(agent);
                Assert.Equal(table.State.GuardInside, agent.Guard is not null);
                CheckHackerMayKnow(game.View(Sides.Hacker, table.Clock, false));
                HeistView nobody = game.View(null, table.Clock, false);
                Assert.Null(nobody.Desk);
                Assert.Null(nobody.Lock);
            }
        }

        // The games did go through the cases the checks are about.
        Assert.True(guardsSeen > 500 && guardsGone > 30 && locksRead > 100, $"{guardsSeen} seen, {guardsGone} gone, {locksRead} read");
    }

    private static void CheckAgentMayKnow(object data)
    {
        Assert.False(data is DeskView or Suspicion or RadioEvent, $"The agent was told {data}");
        Walk? guard = (data as GuardEvent)?.Walk ?? (data as HeistView)?.Guard;
        if (guard is not null)
        {
            // From the doorway on: the wall is at -8, and the guard stands at -8.6 when the door opens.
            Assert.All(guard.Path, spot => Assert.True(spot.X >= -8.6, $"The agent was told of a guard at {spot}"));
        }

        Assert.Null((data as HeistView)?.Desk);
    }

    private static void CheckHackerMayKnow(object data)
    {
        Assert.False(data is LockEvent, "The hacker was told the lock's symbols");
        Assert.Null((data as HeistView)?.Lock);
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
    public void Codes_symbols_and_the_guards_timing_are_different_in_every_heist()
    {
        List<Table> tables = [.. Enumerable.Range(1, 200).Select(seed => new Table((ulong)seed))];
        Assert.True(tables.Select(table => string.Join(",", table.State.Lock)).Distinct().Count() > 60);
        Assert.True(tables.Select(table => string.Join(",", table.Code)).Distinct().Count() > 150);
        Assert.True(tables.Select(table => table.State.GuardUntil).Distinct().Count() > 150);
        Assert.All(tables, table =>
        {
            Assert.Equal(3, table.State.Lock.Distinct().Count());
            Assert.Equal(6, table.State.Note.Values.Distinct().Count());
        });
    }

    // ---------------------------------------------------------------- who sees the agent

    [Fact]
    public void Standing_in_the_cameras_sweep_sets_off_the_alarm_and_a_loop_hides_the_agent()
    {
        Table seen = new Table(11).WithoutGuard();
        seen.Do(game => game.Go(-2, -1));
        seen.Wait(16_000);
        Assert.Contains(seen.Of<AlarmView>(), alarm => alarm.Cause == Causes.Camera);
        Assert.Contains(seen.Of<Suspicion>(Sides.Hacker), suspicion => suspicion is { Cause: Causes.Camera, Rate: > 0 });

        Table hidden = new Table(11).WithoutGuard();
        hidden.Do(game => game.Flip(Switches.Loop, true));
        hidden.Do(game => game.Go(-2, -1));
        hidden.Wait(HeistGame.LoopTime - 100);
        Assert.Empty(hidden.Of<AlarmView>());
        Assert.Equal(HeistGame.Rest, Level(hidden), 3);
    }

    [Fact]
    public void Suspicion_settles_when_the_agent_is_out_of_sight_again()
    {
        Table table = new Table(11).WithoutGuard();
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
    public void The_entrance_and_the_vault_are_out_of_the_cameras_sight_and_the_guard_checks_the_vault()
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            Table entrance = new(seed);
            entrance.Wait(120_000);
            Assert.Empty(entrance.Of<AlarmView>());
            Assert.All(entrance.Of<Suspicion>(Sides.Hacker), suspicion => Assert.Equal(Causes.Calm, suspicion.Cause));
        }

        Table vault = new Table(5).WithoutGuard();
        vault.Do(game => game.Flip(Switches.Loop, true));
        vault.Do(game => game.Go(-7.5, 3.4));
        vault.Wait(120_000);
        Assert.Empty(vault.Of<AlarmView>());

        Table caught = new(5);
        caught.Do(game => game.Flip(Switches.Loop, true));
        caught.Do(game => game.Go(-7.5, 3.4));
        caught.WaitUntil(state => state.Stage == Stages.Alarm, "the guard finds the agent at the vault");
        Assert.Equal(Causes.Guard, caught.State.AlarmCause);
    }

    [Fact]
    public void In_the_dark_the_guard_sees_less_far()
    {
        // The guard looks down the room at an agent six metres away, in the open.
        foreach (bool lights in new[] { true, false })
        {
            Table table = new(9);
            table.Do(game => game.Flip(Switches.Loop, true));
            table.State.Lights = lights;
            table.State.GuardInside = true;
            table.State.Guard = Motion.Stand(new Place(3.4, -3.7), table.Clock, 0, 0);
            table.State.Agent = Motion.Stand(new Place(3.4, 2.3), table.Clock, 0, 0);
            table.State.GuardUntil = 1_000_000;
            table.Wait(5_000);
            Assert.Equal(lights, table.Of<AlarmView>().Count > 0);
        }
    }

    [Fact]
    public void A_statue_between_the_guard_and_the_agent_hides_the_agent()
    {
        Assert.False(Floor.IsInSight(new Place(.4, -3), new Place(.4, 3)));
        Assert.True(Floor.IsInSight(new Place(3, -3), new Place(3, 3)));
        Assert.True(Floor.IsInSight(new Place(-3, 3), new Place(-.5, 5.4)));    // over the bench
    }

    // ---------------------------------------------------------------- the desk

    [Fact]
    public void A_locked_door_holds_the_guard_who_grows_suspicious_until_it_opens()
    {
        Table table = new(21);
        Assert.Null(table.Do(game => game.Flip(Switches.Door, true)));
        table.WaitUntil(state => state.GuardStuck, "the guard stands before the door");
        Assert.False(table.State.GuardInside);
        Assert.Empty(table.Of<GuardEvent>(Sides.Agent));
        table.Wait(4_000);
        Assert.InRange(Level(table), .39, .41);

        table.Do(game => game.Flip(Switches.Door, false));
        Assert.True(table.State.GuardInside);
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

    [Fact]
    public void A_loop_lasts_twenty_seconds_and_the_next_one_has_to_be_taped_first()
    {
        Table table = new Table(4).WithoutGuard();
        table.Do(game => game.Flip(Switches.Loop, true));
        table.Wait(HeistGame.LoopTime - 1);
        Assert.True(table.State.Loop);
        table.Wait(1);
        Assert.False(table.State.Loop);
        Assert.Equal([true, false], table.Of<SwitchedEvent>().Select(switched => switched.On));

        Assert.Equal("taping", table.Do(game => game.Flip(Switches.Loop, true))?.Code);
        table.Wait(HeistGame.TapeTime);
        Assert.Null(table.Do(game => game.Flip(Switches.Loop, true)));
        Assert.True(table.State.Loop);
    }

    // ---------------------------------------------------------------- the vault

    [Fact]
    public void The_lock_is_read_at_the_vault_and_opens_with_the_hackers_digits()
    {
        Table table = new Table(8).WithoutGuard();
        Assert.Equal("not-at-vault", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);
        Assert.Null(new HeistGame(table.State).View(Sides.Agent, 0, false).Lock);

        table.Do(game => game.Flip(Switches.Loop, true));
        table.Do(game => game.Go(-7.9, 3));    // the door itself: the agent stops in front of the lock
        Assert.Equal("not-at-vault", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);    // on the way
        table.Wait(8_000);
        Assert.Equal(table.State.Lock, Assert.Single(table.Of<LockEvent>(Sides.Agent)).Symbols);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock([1, 2])).Refusal?.Code);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock(null)).Refusal?.Code);
        Assert.Equal("bad-digits", table.Do(game => game.Unlock([1, 2, 10])).Refusal?.Code);

        Assert.True(table.Do(game => game.Unlock(table.Code)).Open);
        Assert.Equal(Stages.Open, table.State.Stage);
        Assert.Single(table.Of<OpenedEvent>());
        Assert.Null(new HeistGame(table.State).NextMoment());
        Assert.Equal("open", table.Do(game => game.Go(0, 3))?.Code);
    }

    [Fact]
    public void Guessing_at_the_lock_sets_off_the_alarm()
    {
        Table table = new Table(8).WithoutGuard();
        table.Do(game => game.Flip(Switches.Loop, true));
        table.Do(game => game.Go(-7.5, 3.4));
        table.Wait(8_000);
        int[] wrong = [.. table.Code.Select(digit => (digit + 1) % 10)];
        for (int guess = 0; guess < 4; guess++)
        {
            Assert.Equal((false, null), table.Do(game => game.Unlock(wrong)));
        }

        Assert.Equal((Stages.Alarm, Causes.Lock), (table.State.Stage, table.State.AlarmCause));
        Assert.Equal("alarm", table.Do(game => game.Unlock(table.Code)).Refusal?.Code);
    }

    // ---------------------------------------------------------------- the alarm

    [Fact]
    public void After_an_alarm_the_two_start_again_from_the_entrance_with_the_same_codes()
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            Table table = new(seed);
            int[] code = table.Code;
            table.Wait((long)seed * 900);
            table.Do(game => game.Go(-2, -1));
            table.WaitUntil(state => state.Stage == Stages.Alarm, "the agent is seen");
            Assert.Equal("alarm", table.Do(game => game.Go(0, 3))?.Code);

            // The guard runs to the agent, and gets there from the far end of the corridor too.
            table.Wait(table.State.AlarmAt + HeistGame.AlarmTime - 1 - table.Clock);
            Assert.Equal(Stages.Alarm, table.State.Stage);
            Place agent = table.State.Agent.When(table.Clock).Place;
            Assert.InRange(table.State.Guard.When(table.Clock).Place.To(agent), .5, 1.6);

            table.Wait(1);
            Assert.Equal((Stages.Playing, 1), (table.State.Stage, table.State.Tries));
            Assert.Equal(Floor.Entrance, table.State.Agent.When(table.Clock).Place);
            Assert.Equal(code, table.Code);
            Assert.Equal(HeistGame.Rest, Level(table), 3);
            Assert.Equal(2, table.Of<HeistView>(Sides.Agent).Count);
            Assert.Equal(2, table.Of<HeistView>(Sides.Hacker).Count);
        }
    }

    // ---------------------------------------------------------------- walking

    [Fact]
    public void A_walk_never_leads_through_what_stands_in_the_gallery()
    {
        Random random = new(1);
        Place from = Floor.Entrance;
        for (int i = 0; i < 2_000; i++)
        {
            Place[] route = Floor.Route(from, new Place(random.NextDouble() * 18 - 9, random.NextDouble() * 14 - 7));
            Assert.Equal(from, route[0]);
            for (int leg = 1; leg < route.Length; leg++)
            {
                double length = route[leg - 1].To(route[leg]);
                for (double done = 0; done <= length; done += .05)
                {
                    double x = route[leg - 1].X + (route[leg].X - route[leg - 1].X) * done / length;
                    double z = route[leg - 1].Z + (route[leg].Z - route[leg - 1].Z) * done / length;
                    Assert.True(Math.Abs(x) < 7.7 && Math.Abs(z) < 5.7, $"Outside at {x}, {z}");
                    Assert.False(Math.Abs(x - .4) < 1.5 && Math.Abs(z) < 1.35, $"Through the statue's ropes at {x}, {z}");
                    Assert.False(Math.Abs(x + 4.3) < 1 && Math.Abs(z - .7) < .65, $"Through a showcase at {x}, {z}");
                }
            }

            from = route[^1];
        }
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
    public void A_pair_that_talks_can_open_the_vault_in_every_heist_without_an_alarm()
    {
        for (ulong seed = 1; seed <= 200; seed++)
        {
            Table table = new(seed);

            // The hacker hears that the guard is out of the gallery, loops the camera and says go.
            table.WaitUntil(state => state.Radio == "Back in the corridor.", "the guard has been through");
            table.Wait(1_000);
            table.Do(game => game.Flip(Switches.Loop, true));
            table.Wait(1_500);
            table.Do(game => game.Go(-7.5, 3.4));
            table.WaitUntil(state => state.LockSeen, "the agent is at the lock");

            // Three symbols read out, three digits read back, and turned in.
            table.Wait(9_000);
            Assert.True(table.Do(game => game.Unlock(table.Code)).Open, $"Seed {seed}: {table.State.Stage}, {table.State.AlarmCause}");
            Assert.Equal(0, table.State.Tries);
        }
    }
}
