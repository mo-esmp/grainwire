using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>What a player is told: an event of <see cref="INightjarRoom"/>, for one side or, with no side, for both.</summary>
/// <param name="Side">One of <see cref="Sides"/>, or null for both.</param>
/// <param name="Data">The event's data. Every event has a type of its own.</param>
public sealed record Notice(string? Side, object Data);

/// <summary>Why a command is refused.</summary>
public sealed record Refusal(string Reason, string Code);

/// <summary>
/// The rules of a heist, on its own clock and without a loop. <see cref="Advance"/> lets everything happen that is due,
/// a command changes what comes after it, and <see cref="NextMoment"/> says when something will happen next if nobody
/// does anything: the room sets one timer for it. What the players are to be told gathers in <see cref="Notices"/>.
/// </summary>
/// <remarks>
/// People and the camera move as plans (<see cref="Motion"/>), so the rules can look ahead: they compare the agent's way
/// with what the guard and the camera see, moment by moment, until something changes.
/// </remarks>
public sealed class HeistGame(HeistState state)
{
    /// <summary>How suspicious the guards are of a quiet night.</summary>
    public const double Rest = .08;

    /// <summary>How fast suspicion settles, a second.</summary>
    public const double CalmRate = .06;

    /// <summary>How long the camera's loop lasts, in milliseconds.</summary>
    public const int LoopTime = 20_000;

    /// <summary>How long it takes to tape another loop.</summary>
    public const int TapeTime = 10_000;

    /// <summary>How long the lights stay off before the guards turn them on again.</summary>
    public const int DarkTime = 20_000;

    /// <summary>How long they keep an eye on the lights after that.</summary>
    public const int WatchedTime = 10_000;

    /// <summary>How long an alarm goes on before the two start again.</summary>
    public const int AlarmTime = 8_000;

    /// <summary>How long the police need to get there once the Lark is taken.</summary>
    public const int EscapeTime = 90_000;

    /// <summary>How long the breakers are jammed after a wrong one.</summary>
    public const int JamTime = 8_000;

    /// <summary>How many shutters there are on the way out.</summary>
    public const int Shutters = 4;

    private const double GuardRate = 1.1;
    private const double CameraRate = .6;
    private const double DoorRate = .08;
    private const double NoiseOfWrongTry = .25;
    private const double NoiseOfWrongPicture = .3;
    private const double NoiseOfWrongCoat = .2;
    private const double SneakPace = 1.7;
    private const double EscapePace = 2.9;

    // How close to where a thing is used a click has to be to mean the thing.
    private const double ReachOfThing = .4;

    // How finely the rules look ahead for a moment when someone is seen or hidden again, and how far at most.
    private const int LookStep = 50;
    private const int LookAhead = 60_000;

    private const double GuardAngle = .42;
    private const double GuardReach = 8;
    private const double GuardReachDark = 4.5;

    private const double CameraHeight = 4.05;
    private const double CameraAim = 7.4;
    private const double CameraAngle = .2;
    private const double CameraMiddle = Math.PI / 4 + .08;
    private const double CameraSwing = .56;
    private const double CameraRateOfTurn = .42;
    private const double AgentHeight = .6;

    private static readonly string[] s_symbols = ["moon", "key", "bird", "eye", "wave", "star"];

    // They sound alike, so that they have to be said with care.
    private static readonly string[] s_names =
        ["Mr. Crane", "Ms. Crain", "Dr. Hale", "Mr. Hall", "Mr. Marlow", "Ms. Marlowe", "Ms. Peake", "Mr. Pike", "Dr. Renn", "Mrs. Wren"];
    private static readonly int[] s_tickets = [16, 27, 38, 49, 56, 13, 24, 57, 68, 79];
    private static readonly string[] s_paintings = ["harbour", "lady", "hills", "fruit"];
    private static readonly SightView s_sight = new(GuardAngle, GuardReach, GuardReachDark, CameraAngle);

    /// <summary>What the players have to be told, in order.</summary>
    public List<Notice> Notices { get; } = [];

    /// <summary>The thing the agent stands at, or null while they walk or stand elsewhere.</summary>
    private string? At => state.Agent.End is null ? state.Thing : null;

    private Gates Shut => state.Stage == Stages.Escape
        ? (Gates)(((1 << Shutters) - 1) & ~((1 << state.ShuttersOpen) - 1))
        : Gates.Street | (IsDone(Steps.Door) ? 0 : Gates.Gallery) | (IsDone(Steps.Vault) ? 0 : Gates.Vault);

    /// <summary>Begins a heist with new codes: both players see the museum from here on.</summary>
    /// <param name="now">The heist's clock.</param>
    /// <param name="seed">What everything that differs between two heists is made from.</param>
    public void Begin(long now, ulong seed)
    {
        state.Random = seed;
        MakeCoats();
        MakePaintings();
        MakeCode();
        state.Done = [];
        state.MemoRead = false;
        state.Tries = 0;
        state.OverAt = null;
        state.Breakers = [];
        state.CameraPhase = Random() * Math.Tau;
        StartIn(Rooms.Cloakroom, now);
    }

    /// <summary>Lets everything happen that is due up to a moment.</summary>
    public void Advance(long now)
    {
        while (state.Stage is Stages.Playing or Stages.Alarm or Stages.Escape)
        {
            long next = NextInPlan();
            long until = Math.Min(next, now);
            if (LookForChange(state.At, until) is { } change)
            {
                state.At = change.At;
                if (change.Room is not null)
                {
                    EnterRoom(change.Room);
                }
                else if (change.Cause is null)
                {
                    SoundAlarm(change.At, state.Suspicion.Cause);
                }
                else
                {
                    SetSuspicion(state.Suspicion.When(change.At), change.Cause, change.At);
                }

                continue;
            }

            state.At = Math.Max(state.At, until);
            if (next > now)
            {
                return;
            }

            Happen(next);
            LookAgain();
        }
    }

    /// <summary>
    /// When something happens next if nobody does anything: a guard or the agent gets somewhere, a loop ends, someone is
    /// seen or hidden again, or suspicion is full. Null when nothing will.
    /// </summary>
    public long? NextMoment()
    {
        if (state.Stage is not (Stages.Playing or Stages.Alarm or Stages.Escape))
        {
            return null;
        }

        long next = Math.Min(NextInPlan(), state.At + LookAhead);
        return LookForChange(state.At, next)?.At ?? next;
    }

    /// <summary>Sends the agent to a place or, with a name of <see cref="Things"/>, up to a thing.</summary>
    public Refusal? Go(double x, double z, string? thing = null)
    {
        if (RefuseUnless(Stages.Playing, Stages.Escape) is { } refusal)
        {
            return refusal;
        }

        Place to = new(Math.Clamp(x, -12, 14), Math.Clamp(z, -6, 12));
        if (thing is null)
        {
            thing = Floor.AllThings.FirstOrDefault(name => IsOfUse(name) && Floor.SpotOf(name).Place.To(to) < ReachOfThing);
        }
        else if (!Floor.Has(thing))
        {
            return new Refusal("There is no such thing here.", "no-such-thing");
        }
        else if (thing == Things.Door && IsDone(Steps.Door))
        {
            // Open doors are for walking through.
            (to, thing) = (Floor.EntranceOf(Rooms.Gallery).Place, null);
        }
        else if (thing == Things.Lock && IsDone(Steps.Vault))
        {
            thing = Things.Lark;
        }

        if (thing is not null)
        {
            to = Floor.SpotOf(thing).Place;
        }

        (Place place, double look) = state.Agent.When(state.At);
        Place[] path = Floor.Route(place, to, Shut);
        bool wasAtThing = At is not null;
        state.Thing = thing is not null && path[^1].To(to) < .1 ? thing : null;
        if (path.Length < 2)
        {
            Arrive(path[0], look);
        }
        else
        {
            state.Agent = new Motion(path, state.Stage == Stages.Escape ? EscapePace : SneakPace, state.At, look, look, 0);
            Tell(null, state.Agent.ToWalk());
            if (wasAtThing)
            {
                TellHands();
            }
        }

        LookAgain();
        return null;
    }

    /// <summary>Uses the thing the agent stands at.</summary>
    public (bool Right, Refusal? Refusal) Use()
    {
        if (RefuseUnless(Stages.Playing) is { } refusal)
        {
            return (false, refusal);
        }

        switch (At)
        {
            case { } coat when coat.StartsWith(Things.Coat, StringComparison.Ordinal):
                if (IsDone(Steps.Card))
                {
                    return (false, new Refusal("You have the key card already.", "done"));
                }

                if (state.Tickets[Number(coat)] == state.Book.Single(line => line.Name == state.Owner).Ticket)
                {
                    Finish(Steps.Card);
                    return (true, null);
                }

                MakeNoise(NoiseOfWrongCoat, Causes.Coat, "Did you hear the hangers in the cloakroom?");
                return (false, null);
            case { } picture when picture.StartsWith(Things.Picture, StringComparison.Ordinal):
                if (IsDone(Steps.Fake))
                {
                    return (false, new Refusal("You have found the fake already.", "done"));
                }

                if (Number(picture) == state.Fake)
                {
                    Finish(Steps.Fake);
                    TellHands();
                    return (true, null);
                }

                MakeNoise(NoiseOfWrongPicture, Causes.Picture, "Somebody touched a painting!");
                return (false, null);
            case Things.Lark:
                state.Done.Add(Steps.Lark);
                BeginEscape(state.At);
                return (true, null);
            default:
                return (false, new Refusal("There is nothing to use here.", "nothing-here"));
        }
    }

    /// <summary>Tries digits on the vault's lock.</summary>
    public (bool Open, Refusal? Refusal) Unlock(IReadOnlyList<int>? digits)
    {
        if (RefuseUnless(Stages.Playing) is { } refusal)
        {
            return (false, refusal);
        }

        if (digits is not { Count: 3 } || digits.Any(digit => digit is < 0 or > 9))
        {
            return (false, new Refusal("The lock takes three digits.", "bad-digits"));
        }

        if (At != Things.Lock)
        {
            return (false, new Refusal("You are not at the vault.", "not-at-vault"));
        }

        if (IsDone(Steps.Vault))
        {
            return (true, null);
        }

        if (state.Lock.Select(symbol => state.Note[symbol]).SequenceEqual(digits))
        {
            Finish(Steps.Vault);
            return (true, null);
        }

        // A guess costs: without this, an agent could try number after number and never ask the hacker.
        MakeNoise(NoiseOfWrongTry, Causes.Lock, "What was that noise at the vault?");
        return (false, null);
    }

    /// <summary>Throws a switch on the desk. Throwing it the way it is does nothing.</summary>
    public Refusal? Flip(string? name, bool on)
    {
        if (RefuseUnless(Stages.Playing) is { } refusal)
        {
            return refusal;
        }

        switch (name)
        {
            case Switches.Loop when on != state.Loop.On:
                if (on && state.Loop.Until > state.At)
                {
                    return new Refusal("The next loop is still being taped.", "taping");
                }

                Cast(name, on);
                break;
            case Switches.Lights or Switches.Hall when on == SpellOf(name).On:
                if (!on && SpellOf(name).Until > state.At)
                {
                    return new Refusal("The guards still have an eye on the lights.", "watched");
                }

                Cast(name, !on);
                break;
            case Switches.Door when on != state.Door:
                if (on && state.Guards.Any(guard => guard.InDoorway))
                {
                    return new Refusal("The guard is in the doorway.", "doorway");
                }

                state.Door = on;
                Tell(null, new SwitchedEvent(name, on, null, state.At));
                if (!on && state.Guards.FirstOrDefault(guard => guard.Stuck) is { } stuck)
                {
                    GoOn(stuck);
                }

                break;
            case Switches.Loop or Switches.Door or Switches.Lights or Switches.Hall:
                return null;
            default:
                return new Refusal("There is no such switch.", "no-such-switch");
        }

        LookAgain();
        return null;
    }

    /// <summary>Puts in a breaker, which opens the next shutter or jams them all.</summary>
    public (bool Right, Refusal? Refusal) Breaker(int number)
    {
        if (RefuseUnless(Stages.Escape) is { } refusal)
        {
            return (false, refusal);
        }

        if (number < 0 || number >= state.Breakers.Length)
        {
            return (false, new Refusal("There is no such breaker.", "no-such-breaker"));
        }

        if (state.JamUntil > state.At)
        {
            return (false, new Refusal("The breakers are jammed.", "jammed"));
        }

        if (state.ShuttersOpen == Shutters)
        {
            return (false, new Refusal("All shutters are open.", "done"));
        }

        bool right = state.Breakers[number].SequenceEqual(state.Plates[state.ShuttersOpen]);
        if (right)
        {
            state.ShuttersOpen++;
        }
        else
        {
            state.JamUntil = state.At + JamTime;
        }

        Tell(null, Escape());
        if (right && At is not null)
        {
            TellHands();
            LeaveIfOpen();
        }

        return (right, null);
    }

    /// <summary>Starts the way out again after it was lost, with other symbols.</summary>
    public void Retry(long now)
    {
        state.OverAt = null;
        BeginEscape(now);
    }

    /// <summary>
    /// The heist as one side can know it. This and <see cref="Tell"/> are the only ways anything leaves the game.
    /// </summary>
    /// <param name="side">One of <see cref="Sides"/>, or null for someone who is told no secret of either.</param>
    /// <param name="clock">The heist's clock now.</param>
    /// <param name="paused">Whether it stands still.</param>
    public HeistView View(string? side, long clock, bool paused) => new(
        state.Stage,
        clock,
        paused,
        state.Agent.ToWalk(),
        [.. state.Guards.Where(guard => side == Sides.Hacker || guard.Room == state.Room).Select(guard => new GuardEvent(guard.Post, guard.Motion.ToWalk()))],
        new CameraView(CameraMiddle, CameraSwing, CameraRateOfTurn, state.CameraPhase),
        s_sight,
        new SwitchView(state.Loop.On, state.Loop.Until),
        new SwitchView(state.Door, null),
        new SwitchView(!state.Dark.On, state.Dark.Until),
        new SwitchView(!state.HallDark.On, state.HallDark.Until),
        [.. state.Done],
        state.Tries,
        state.Stage == Stages.Alarm ? Alarm() : null,
        IsDone(Steps.Lark) ? Escape() : null,
        state.OverAt,
        side == Sides.Agent ? Hands() : null,
        side == Sides.Hacker ? Desk() : null);

    private HandsView Hands() => new(
        state.Tickets,
        [.. state.Pictures.Select(picture => picture.ToView())],
        state.MemoRead ? state.Owner : null,
        IsDone(Steps.Fake) ? state.Lock : null,
        At,
        state.Stage == Stages.Escape && state.ShuttersOpen < Shutters && At == Things.Shutter + state.ShuttersOpen
            ? state.Plates[state.ShuttersOpen]
            : null);

    private DeskView Desk() => new(
        [.. state.Book.Select(line => new BookLine(line.Name, line.Ticket))],
        [.. state.Catalogue.Select(picture => picture.ToView())],
        [.. s_symbols.Where(state.Note.ContainsKey).Select(symbol => new NoteLine(symbol, state.Note[symbol]))],
        state.Breakers.Length == 0 ? null : state.Breakers,
        state.Suspicion.ToSuspicion(),
        state.Radio);

    private EscapeView Escape() => new(state.EscapeAt, state.EscapeAt + EscapeTime, state.ShuttersOpen, state.JamUntil);

    private AlarmView Alarm() => new(state.AlarmCause, state.AlarmAt, state.AlarmAt + AlarmTime);

    private Refusal? RefuseUnless(string stage, string? other = null) => state.Stage == stage || state.Stage == other
        ? null
        : state.Stage switch
        {
            Stages.Playing => new Refusal("The shutters are not down.", "playing"),
            Stages.Alarm => new Refusal("The alarm is on.", "alarm"),
            Stages.Escape => new Refusal("There is no time for that now.", "escape"),
            Stages.Won or Stages.Lost => new Refusal("The heist is over.", "over"),
            Stages.Briefing => new Refusal("The heist begins when both of you are ready.", "briefing"),
            _ => new Refusal("Your partner is not here yet.", "waiting"),
        };

    private bool IsDone(string step) => state.Done.Contains(step);

    /// <summary>Whether a thing can be used now, so that a click next to it means the thing.</summary>
    private bool IsOfUse(string thing) => thing switch
    {
        Things.Door => !IsDone(Steps.Door),
        Things.Lock => !IsDone(Steps.Vault),
        Things.Lark => !IsDone(Steps.Lark),
        Things.Memo => true,
        _ when thing.StartsWith(Things.Shutter, StringComparison.Ordinal) => state.Stage == Stages.Escape && Number(thing) >= state.ShuttersOpen,
        _ when thing.StartsWith(Things.Coat, StringComparison.Ordinal) => !IsDone(Steps.Card),
        _ => !IsDone(Steps.Fake),
    };

    /// <summary>The number at the end of a thing's name.</summary>
    private static int Number(string thing) => thing[^1] - '0';

    // ---------------------------------------------------------------- what differs from heist to heist

    private void MakeCoats()
    {
        string[] names = [.. s_names];
        Shuffle(names);

        // Five pairs of numbers with the same two digits: 16 and 61.
        int[] some = [.. s_tickets];
        Shuffle(some);
        int[] tickets = [.. some[..5], .. some[..5].Select(number => number % 10 * 10 + number / 10)];
        Shuffle(tickets);
        state.Tickets = tickets[..8];
        state.Owner = names[(int)(Random() * 8)];
        state.Book = [.. names.Zip(tickets).OrderBy(line => line.First.Split(' ')[1], StringComparer.Ordinal)];
    }

    private void MakePaintings()
    {
        state.Catalogue = [.. s_paintings.Select(name => new Picture(name, [Some(3), Some(3), Some(3)]))];
        state.Fake = Some(4);
        int detail = Some(3);
        int change = 1 + Some(2);
        state.Pictures = [.. state.Catalogue.Select((picture, i) => i != state.Fake
            ? picture
            : picture with { Details = [.. picture.Details.Select((value, k) => k == detail ? (value + change) % 3 : value)] })];

        int Some(int count) => (int)(Random() * count);
    }

    private void MakeCode()
    {
        int[] digits = [.. Enumerable.Range(0, 10)];
        Shuffle(digits);
        string[] symbols = [.. s_symbols];
        Shuffle(symbols);
        state.Note = symbols.Zip(digits).ToDictionary(line => line.First, line => line.Second);
        Shuffle(symbols);
        state.Lock = symbols[..3];
    }

    /// <summary>
    /// Four shutters and eight breakers. Two of the others have the symbols of a right one the other way round, so the
    /// order has to be said as well.
    /// </summary>
    private void MakeBreakers()
    {
        string[][] pairs = [.. s_symbols.SelectMany(first => s_symbols.Where(second => second != first).Select(second => new[] { first, second }))];
        Shuffle(pairs);
        List<string[]> plates = [];
        foreach (string[] pair in pairs)
        {
            if (plates.Count < Shutters && !plates.Any(plate => plate.Contains(pair[0]) && plate.Contains(pair[1])))
            {
                plates.Add(pair);
            }
        }

        List<string[]> breakers = [.. plates, .. plates.Take(2).Select(plate => new[] { plate[1], plate[0] })];
        breakers.AddRange(pairs.Where(pair => !breakers.Any(other => other.SequenceEqual(pair))).Take(2).ToArray());
        state.Breakers = [.. breakers];
        Shuffle(state.Breakers);
        state.Plates = [.. plates];
        Shuffle(state.Plates);
    }

    // ---------------------------------------------------------------- what happens by itself

    /// <summary>When the next thing happens that is planned already.</summary>
    private long NextInPlan()
    {
        long next = state.Agent.End ?? long.MaxValue;
        foreach (GuardState guard in state.Guards)
        {
            next = Math.Min(next, guard.Until);
        }

        switch (state.Stage)
        {
            case Stages.Alarm:
                return Math.Min(next, state.AlarmAt + AlarmTime);
            case Stages.Escape:
                return Math.Min(next, state.EscapeAt + EscapeTime);
            default:
                foreach (Spell spell in (ReadOnlySpan<Spell>)[state.Loop, state.Dark, state.HallDark])
                {
                    next = spell.On ? Math.Min(next, spell.Until ?? long.MaxValue) : next;
                }

                return next;
        }
    }

    /// <summary>One thing that is due: whichever is first in this list, and the next one on the next round.</summary>
    private void Happen(long now)
    {
        if (state.Stage == Stages.Alarm && state.AlarmAt + AlarmTime <= now)
        {
            StartIn(state.Room == Rooms.Vault ? Rooms.Gallery : state.Room, now);
        }
        else if (state.Agent.End <= now)
        {
            (Place place, double look) = state.Agent.When(now);
            Arrive(place, look);
        }
        else if (state.Stage == Stages.Escape && state.EscapeAt + EscapeTime <= now)
        {
            End(won: false);
        }
        else if (state.Loop.On && state.Loop.Until <= now)
        {
            Cast(Switches.Loop, false);
        }
        else if (state.Dark.On && state.Dark.Until <= now)
        {
            Cast(Switches.Lights, false);
        }
        else if (state.HallDark.On && state.HallDark.Until <= now)
        {
            Cast(Switches.Hall, false);
        }
        else
        {
            GoOn(state.Guards.First(guard => guard.Until <= now));
        }
    }

    /// <summary>Starts in a room: at the beginning, and after an alarm there.</summary>
    private void StartIn(string room, long now)
    {
        state.Stage = Stages.Playing;
        Reset(room, Floor.EntranceOf(room), now);
        state.Radio = "Post 2: All quiet out here.";

        // Time for the two to look around before a guard comes in.
        state.Guards = [.. new[] { 2, 3 }.Select(post =>
        {
            (Place place, string where) = GuardRound.PostOf(post);
            GuardState guard = new() { Post = post, Room = where, Plan = GuardRound.Plan(post, 4_000 + (int)(Random() * 5_000), Random) };
            TakeStep(guard, guard.Plan[0], place, Math.PI);
            return guard;
        })];
        TellAll();
    }

    /// <summary>The Lark is gone: every light goes on, every shutter comes down, and the guards are shut out.</summary>
    private void BeginEscape(long now)
    {
        state.Stage = Stages.Escape;
        state.EscapeAt = now;
        state.ShuttersOpen = 0;
        state.JamUntil = null;
        MakeBreakers();
        Reset(Rooms.Vault, Floor.SpotOf(Things.Lark), now);
        state.Radio = "All posts: The Lark is gone! Shutters down, the police are on their way!";
        foreach (GuardState guard in state.Guards)
        {
            (Place place, double look) = guard.Motion.When(now);
            guard.Plan = GuardRound.RunOut(place, guard.Room);
            TakeStep(guard, guard.Plan[0], place, look);
        }

        TellAll();
    }

    private void Reset(string room, (Place Place, double Facing) at, long now)
    {
        state.At = now;
        state.Room = room;
        state.Thing = null;
        state.Agent = Motion.Stand(at.Place, now, at.Facing, at.Facing);
        state.Loop = state.Dark = state.HallDark = default;
        state.Door = false;
        state.Suspicion = Meter.Calm(Rest, now);
    }

    private void TellAll()
    {
        Tell(Sides.Agent, View(Sides.Agent, state.At, paused: false));
        Tell(Sides.Hacker, View(Sides.Hacker, state.At, paused: false));
    }

    /// <summary>The agent has got where they were going.</summary>
    private void Arrive(Place place, double look)
    {
        double facing = state.Thing is null ? look : Floor.SpotOf(state.Thing).Facing;
        state.Agent = Motion.Stand(place, state.At, look, facing);
        if (state.Thing is null)
        {
            // Every browser sees for itself that a walk is over.
            return;
        }

        Tell(null, state.Agent.ToWalk());
        if (state.Thing == Things.Memo)
        {
            state.MemoRead = true;
        }

        TellHands();
        if (state.Thing == Things.Door && IsDone(Steps.Card) && !IsDone(Steps.Door))
        {
            Finish(Steps.Door);
        }

        LeaveIfOpen();
    }

    /// <summary>Out into the street, when the last shutter is up.</summary>
    private void LeaveIfOpen()
    {
        if (state.Stage == Stages.Escape && state.ShuttersOpen == Shutters && At == Things.Shutter + (Shutters - 1))
        {
            End(won: true);
        }
    }

    private void End(bool won)
    {
        state.Stage = won ? Stages.Won : Stages.Lost;
        state.OverAt = state.At;
        state.Tries += won ? 0 : 1;
        Tell(null, new OverEvent(won, state.At));
    }

    /// <summary>The agent is in another room, and sees who else is there.</summary>
    private void EnterRoom(string room)
    {
        string left = state.Room;
        state.Room = room;
        foreach (GuardState guard in state.Guards)
        {
            if (guard.Room == room || guard.Room == left)
            {
                Tell(Sides.Agent, new GuardEvent(guard.Post, guard.Room == room ? guard.Motion.ToWalk() : null));
            }
        }

        LookAgain();
    }

    /// <summary>A guard does the next thing in the plan, or stands before the door when it is locked.</summary>
    private void GoOn(GuardState guard)
    {
        (Place place, double look) = guard.Motion.When(state.At);
        if (guard.Plan.Count == 0)
        {
            guard.Plan = GuardRound.Plan(guard.Post, 7_000 + (int)(Random() * 7_000), Random);
        }

        GuardStep step = guard.Plan[0];
        string before = guard.Room;
        if (step.Doorway && state.Door)
        {
            guard.Stuck = true;
            guard.Until = long.MaxValue;
            guard.Motion = Motion.Stand(place, state.At, look, place.Toward(step.Path[0]), .15);
            TellOf(guard, before);
            Say(guard.Post, "The gallery door is not opening. Is that you?");
            return;
        }

        TakeStep(guard, step, place, look);
        TellOf(guard, before);
        if (step.Say is not null)
        {
            Say(guard.Post, step.Say);
        }
    }

    private void TakeStep(GuardState guard, GuardStep step, Place place, double look)
    {
        guard.Plan.RemoveAt(0);
        guard.Stuck = false;
        guard.Room = step.Room;
        guard.InDoorway = step.Doorway;
        guard.Motion = step.Path.Length == 0
            ? Motion.Stand(place, state.At, look, step.Facing, .38)
            : new Motion([place, .. step.Path], step.Pace, state.At, look, 0, .3);
        guard.Until = guard.Motion.End ?? state.At + step.Wait;
    }

    /// <summary>
    /// Tells the hacker what a guard does, and the agent only what they can see: a guard in the same room, or that the guard
    /// has left it. Never how long the guard will stand: a <see cref="Walk"/> does not say.
    /// </summary>
    private void TellOf(GuardState guard, string before)
    {
        GuardEvent now = new(guard.Post, guard.Motion.ToWalk());
        Tell(Sides.Hacker, now);
        if (guard.Room == state.Room)
        {
            Tell(Sides.Agent, now);
        }
        else if (before == state.Room)
        {
            Tell(Sides.Agent, new GuardEvent(guard.Post, null));
        }
    }

    private Spell SpellOf(string name) => name switch
    {
        Switches.Loop => state.Loop,
        Switches.Lights => state.Dark,
        _ => state.HallDark,
    };

    /// <summary>Begins or ends the loop or the dark in a room.</summary>
    private void Cast(string name, bool on)
    {
        (int lasts, int rests) = name == Switches.Loop ? (LoopTime, TapeTime) : (DarkTime, WatchedTime);
        Spell spell = new(on, state.At + (on ? lasts : rests));
        switch (name)
        {
            case Switches.Loop: state.Loop = spell; break;
            case Switches.Lights: state.Dark = spell; break;
            default: state.HallDark = spell; break;
        }

        Tell(null, new SwitchedEvent(name, name == Switches.Loop ? on : !on, spell.Until, state.At));
    }

    private void Finish(string step)
    {
        state.Done.Add(step);
        Tell(null, new DoneEvent(step, state.At));
    }

    private void MakeNoise(double amount, string cause, string said)
    {
        double suspicion = state.Suspicion.When(state.At) + amount;
        if (suspicion >= 1)
        {
            SoundAlarm(state.At, cause);
            return;
        }

        SetSuspicion(suspicion, state.Suspicion.Cause, state.At);
        Say(state.Room == Rooms.Cloakroom ? 3 : 2, said);
    }

    private void TellHands() => Tell(Sides.Agent, Hands());

    private void Say(int post, string text)
    {
        state.Radio = $"Post {post}: {text}";
        Tell(Sides.Hacker, new RadioEvent(state.Radio, state.At));
    }

    private void SoundAlarm(long now, string cause)
    {
        state.Stage = Stages.Alarm;
        state.AlarmAt = now;
        state.AlarmCause = cause;
        state.Tries++;
        state.Suspicion = new Meter(1, 1, 0, now, cause);
        state.Loop = state.Dark = state.HallDark = default;
        state.Door = false;
        (Place agent, double look) = state.Agent.When(now);
        state.Agent = Motion.Stand(agent, now, look, look);
        state.Thing = null;
        Tell(null, Alarm());
        Tell(null, state.Agent.ToWalk());
        TellHands();
        Tell(Sides.Hacker, state.Suspicion.ToSuspicion());
        Say(state.Room is Rooms.Cloakroom or Rooms.Hall ? 3 : 2, cause == Causes.Camera ? "Movement on camera one! Lock it down!" : "Intruder! Lock it down!");
        foreach (GuardState guard in state.Guards)
        {
            guard.Plan = GuardRound.Chase(guard.Motion.When(now).Place, guard.Room, agent, state.Room, Shut);
            GoOn(guard);
        }
    }

    // ---------------------------------------------------------------- who sees the agent

    /// <summary>
    /// The first moment after <paramref name="from"/>, and not after <paramref name="until"/>, at which the agent comes into
    /// another room, suspicion changes its cause, or it is full (neither a room nor a cause). Null when there is none.
    /// </summary>
    private (long At, string? Room, string? Cause)? LookForChange(long from, long until)
    {
        bool walks = state.Agent.End is not null;
        bool guarded = state.Stage == Stages.Playing;
        if (!guarded && !walks)
        {
            return null;
        }

        // The steps are the same ones whenever the look begins, so what was foreseen is what happens.
        for (long time = (from / LookStep + 1) * LookStep; ; time += LookStep)
        {
            if (guarded && state.Suspicion.Full is { } full && full <= Math.Min(time, until))
            {
                return (Math.Max(full, from), null, null);
            }

            if (time > until)
            {
                return null;
            }

            Place agent = state.Agent.When(time).Place;
            if (walks && Rooms.Of(agent) is { } room && room != state.Room)
            {
                return (time, room, null);
            }

            if (guarded && CauseAt(time, agent) is { } cause && cause != state.Suspicion.Cause)
            {
                return (time, null, cause);
            }
        }
    }

    /// <summary>Looks whether the agent is seen right after something changed.</summary>
    private void LookAgain()
    {
        if (state.Stage == Stages.Playing
            && CauseAt(state.At, state.Agent.When(state.At).Place) is { } cause
            && cause != state.Suspicion.Cause)
        {
            SetSuspicion(state.Suspicion.When(state.At), cause, state.At);
        }
    }

    private void SetSuspicion(double value, string cause, long at)
    {
        state.Suspicion = cause switch
        {
            Causes.Guard => new Meter(value, 1, GuardRate, at, cause),
            Causes.Camera => new Meter(value, 1, CameraRate, at, cause),
            Causes.Door => new Meter(value, 1, DoorRate, at, cause),
            _ => Meter.Calm(value, at),
        };
        Tell(Sides.Hacker, state.Suspicion.ToSuspicion());
    }

    /// <summary>What makes the guards suspicious at a moment: the worst of what does.</summary>
    private string CauseAt(long time, Place agent)
    {
        bool stuck = false;
        foreach (GuardState guard in state.Guards)
        {
            if (guard.Room == state.Room && IsSeenBy(guard, agent, time))
            {
                return Causes.Guard;
            }

            stuck |= guard.Stuck;
        }

        if (state.Room == Rooms.Gallery && !state.Loop.On && IsSeenByCamera(agent, time))
        {
            return Causes.Camera;
        }

        return stuck ? Causes.Door : Causes.Calm;
    }

    private bool IsSeenBy(GuardState guard, Place agent, long time)
    {
        (Place place, double look) = guard.Motion.When(time);
        bool dark = state.Room == Rooms.Gallery ? state.Dark.On : state.Room == Rooms.Hall && state.HallDark.On;
        return place.To(agent) < (dark ? GuardReachDark : GuardReach)
            && Math.Abs(Motion.Between(look, place.Toward(agent))) < GuardAngle
            && Floor.IsInSight(place, agent);
    }

    /// <summary>Whether the agent is in the camera's beam: a cone from the corner down to a spot on the floor.</summary>
    private bool IsSeenByCamera(Place agent, long time)
    {
        double turn = CameraMiddle + CameraSwing * Math.Sin(CameraRateOfTurn * time / 1000 + state.CameraPhase);
        (double sin, double cos) = Math.SinCos(turn);
        double x = agent.X - Floor.Camera.X;
        double z = agent.Z - Floor.Camera.Z;
        const double Drop = AgentHeight - CameraHeight;
        double along = (x * sin + z * cos) * CameraAim + Drop * -CameraHeight;
        double lengths = Math.Sqrt((x * x + z * z + Drop * Drop) * (CameraAim * CameraAim + CameraHeight * CameraHeight));
        return along > Math.Cos(CameraAngle) * lengths && Floor.IsInSight(Floor.Camera, agent);
    }

    // ---------------------------------------------------------------- small things

    private void Tell(string? side, object data) => Notices.Add(new Notice(side, data));

    /// <summary>A number from 0 up to 1 (SplitMix64).</summary>
    private double Random()
    {
        state.Random += 0x9E3779B97F4A7C15;
        ulong mixed = (state.Random ^ (state.Random >> 30)) * 0xBF58476D1CE4E5B9;
        mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EB;
        return ((mixed ^ (mixed >> 31)) >> 11) * (1.0 / (1UL << 53));
    }

    private void Shuffle<T>(T[] items)
    {
        for (int i = items.Length - 1; i > 0; i--)
        {
            int other = (int)(Random() * (i + 1));
            (items[i], items[other]) = (items[other], items[i]);
        }
    }
}
