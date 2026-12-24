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

    /// <summary>How long an alarm goes on before the two start again.</summary>
    public const int AlarmTime = 8_000;

    private const double GuardRate = 1.1;
    private const double CameraRate = .6;
    private const double DoorRate = .08;
    private const double NoiseOfWrongTry = .25;
    private const double AgentPace = 1.7;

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
    private static readonly SightView s_sight = new(GuardAngle, GuardReach, GuardReachDark, CameraAngle);

    /// <summary>What the players have to be told, in order.</summary>
    public List<Notice> Notices { get; } = [];

    /// <summary>
    /// Whether the agent stands at the vault's lock. It follows from where they are, so it needs no field of its own.
    /// </summary>
    private bool IsAtVault => state.Agent.End is null && state.Agent.Path[0].To(Floor.Vault) < .5;

    /// <summary>Begins a heist with new codes: both players see the gallery from here on.</summary>
    /// <param name="now">The heist's clock.</param>
    /// <param name="seed">What everything that differs between two heists is made from.</param>
    public void Begin(long now, ulong seed)
    {
        state.Random = seed;
        int[] digits = [.. Enumerable.Range(0, 10)];
        Shuffle(digits);
        string[] symbols = [.. s_symbols];
        Shuffle(symbols);
        state.Note = symbols.Select((symbol, i) => (symbol, digit: digits[i])).ToDictionary(line => line.symbol, line => line.digit);
        Shuffle(symbols);
        state.Lock = symbols[..3];
        state.LockSeen = false;
        state.Tries = 0;
        state.OpenedAt = null;
        state.CameraPhase = Random() * Math.Tau;
        StartFromEntrance(now);
    }

    /// <summary>Lets everything happen that is due up to a moment.</summary>
    public void Advance(long now)
    {
        while (state.Stage is Stages.Playing or Stages.Alarm)
        {
            long next = NextInPlan();
            long until = Math.Min(next, now);
            if (LookForChange(state.At, until) is { } change)
            {
                state.At = change.At;
                if (change.Cause is null)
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
    /// When something happens next if nobody does anything: the guard or the agent gets somewhere, a loop ends, someone
    /// is seen or hidden again, or suspicion is full. Null when nothing will.
    /// </summary>
    public long? NextMoment()
    {
        if (state.Stage is not (Stages.Playing or Stages.Alarm))
        {
            return null;
        }

        long next = Math.Min(NextInPlan(), state.At + LookAhead);
        return LookForChange(state.At, next)?.At ?? next;
    }

    /// <summary>Sends the agent to a place.</summary>
    public Refusal? Go(double x, double z)
    {
        if (RefuseUnlessPlaying() is { } refusal)
        {
            return refusal;
        }

        (Place place, double look) = state.Agent.When(state.At);
        Place[] path = Floor.Route(place, new Place(Math.Clamp(x, -9, 9), Math.Clamp(z, -7, 7)));
        state.Agent = path.Length < 2
            ? Motion.Stand(path[0], state.At, look, look)
            : new Motion(path, AgentPace, state.At, look, look, 0);
        Tell(null, state.Agent.ToWalk());
        ReadLock();
        LookAgain();
        return null;
    }

    /// <summary>Tries digits on the vault's lock.</summary>
    public (bool Open, Refusal? Refusal) Unlock(IReadOnlyList<int>? digits)
    {
        if (RefuseUnlessPlaying() is { } refusal)
        {
            return (false, refusal);
        }

        if (digits is not { Count: 3 } || digits.Any(digit => digit is < 0 or > 9))
        {
            return (false, new Refusal("The lock takes three digits.", "bad-digits"));
        }

        if (!IsAtVault)
        {
            return (false, new Refusal("You are not at the vault.", "not-at-vault"));
        }

        if (state.Lock.Select(symbol => state.Note[symbol]).SequenceEqual(digits))
        {
            state.Stage = Stages.Open;
            state.OpenedAt = state.At;
            Tell(null, new OpenedEvent(state.At));
            return (true, null);
        }

        // A guess costs: without this, an agent could try number after number and never ask the hacker.
        double suspicion = state.Suspicion.When(state.At) + NoiseOfWrongTry;
        if (suspicion >= 1)
        {
            SoundAlarm(state.At, Causes.Lock);
            return (false, null);
        }

        SetSuspicion(suspicion, state.Suspicion.Cause, state.At);
        Say("What was that noise?");
        return (false, null);
    }

    /// <summary>Throws a switch on the desk. Throwing it the way it is does nothing.</summary>
    public Refusal? Flip(string? name, bool on)
    {
        if (RefuseUnlessPlaying() is { } refusal)
        {
            return refusal;
        }

        switch (name)
        {
            case Switches.Loop when on != state.Loop:
                if (on && state.LoopUntil > state.At)
                {
                    return new Refusal("The next loop is still being taped.", "taping");
                }

                SetLoop(on);
                break;
            case Switches.Door when on != state.Door:
                if (on && state.GuardInDoorway)
                {
                    return new Refusal("The guard is in the doorway.", "doorway");
                }

                state.Door = on;
                Tell(null, new SwitchedEvent(Switches.Door, on, null, state.At));
                if (!on && state.GuardStuck)
                {
                    GuardGoesOn();
                }

                break;
            case Switches.Lights when on != state.Lights:
                state.Lights = on;
                Tell(null, new SwitchedEvent(Switches.Lights, on, null, state.At));
                break;
            case Switches.Loop or Switches.Door or Switches.Lights:
                return null;
            default:
                return new Refusal("There is no such switch.", "no-such-switch");
        }

        LookAgain();
        return null;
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
        side == Sides.Hacker || state.GuardInside ? state.Guard.ToWalk() : null,
        new CameraView(CameraMiddle, CameraSwing, CameraRateOfTurn, state.CameraPhase),
        s_sight,
        new SwitchView(state.Loop, state.LoopUntil),
        new SwitchView(state.Door, null),
        new SwitchView(state.Lights, null),
        state.Tries,
        state.Stage == Stages.Alarm ? Alarm() : null,
        state.OpenedAt,
        side == Sides.Agent && state.LockSeen ? state.Lock : null,
        side == Sides.Hacker
            ? new DeskView([.. s_symbols.Where(state.Note.ContainsKey).Select(symbol => new NoteLine(symbol, state.Note[symbol]))], state.Suspicion.ToSuspicion(), state.Radio)
            : null);

    private AlarmView Alarm() => new(state.AlarmCause, state.AlarmAt, state.AlarmAt + AlarmTime);

    private Refusal? RefuseUnlessPlaying() => state.Stage switch
    {
        Stages.Playing => null,
        Stages.Alarm => new Refusal("The alarm is on.", "alarm"),
        Stages.Open => new Refusal("The vault is open.", "open"),
        Stages.Briefing => new Refusal("The heist begins when both of you are ready.", "briefing"),
        _ => new Refusal("Your partner is not here yet.", "waiting"),
    };

    // ---------------------------------------------------------------- what happens by itself

    /// <summary>When the next thing happens that is planned already.</summary>
    private long NextInPlan()
    {
        long next = Math.Min(state.GuardUntil, state.Agent.End ?? long.MaxValue);
        if (state.Stage == Stages.Alarm)
        {
            return Math.Min(next, state.AlarmAt + AlarmTime);
        }

        return state.Loop ? Math.Min(next, state.LoopUntil ?? long.MaxValue) : next;
    }

    /// <summary>One thing that is due: whichever is first in this list, and the next one on the next round.</summary>
    private void Happen(long now)
    {
        if (state.Stage == Stages.Alarm && state.AlarmAt + AlarmTime <= now)
        {
            StartFromEntrance(now);
        }
        else if (state.Loop && state.LoopUntil <= now)
        {
            SetLoop(false);
        }
        else if (state.Agent.End <= now)
        {
            // Every browser sees for itself that a walk is over.
            (Place place, double look) = state.Agent.When(now);
            state.Agent = Motion.Stand(place, now, look, look);
            ReadLock();
        }
        else
        {
            GuardGoesOn();
        }
    }

    private void StartFromEntrance(long now)
    {
        state.Stage = Stages.Playing;
        state.At = now;
        state.Agent = Motion.Stand(Floor.Entrance, now, Math.PI, Math.PI);
        state.Loop = state.Door = false;
        state.LoopUntil = null;
        state.Lights = true;
        state.Suspicion = Meter.Calm(Rest, now);
        state.Radio = "Post two, all quiet out here.";
        state.GuardStuck = state.GuardInDoorway = state.GuardInside = false;

        // Time for the two to look around before the guard comes in.
        state.GuardPlan = GuardRound.Plan(4_000 + (int)(Random() * 5_000), Random);
        TakeStep(state.GuardPlan[0], GuardRound.Post, Math.PI);
        Tell(Sides.Agent, View(Sides.Agent, now, paused: false));
        Tell(Sides.Hacker, View(Sides.Hacker, now, paused: false));
    }

    /// <summary>The guard does the next thing in the plan, or stands before the door when it is locked.</summary>
    private void GuardGoesOn()
    {
        (Place place, double look) = state.Guard.When(state.At);
        if (state.GuardPlan.Count == 0)
        {
            state.GuardPlan = GuardRound.Plan(11_000 + (int)(Random() * 8_000), Random);
        }

        GuardStep step = state.GuardPlan[0];
        if (step.Doorway && state.Door)
        {
            state.GuardStuck = true;
            state.GuardUntil = long.MaxValue;
            state.Guard = Motion.Stand(place, state.At, look, place.Toward(step.Path[0]), .15);
            TellGuard(wasInside: state.GuardInside);
            Say("The gallery door is not opening. Is that you?");
            return;
        }

        bool wasInside = state.GuardInside;
        TakeStep(step, place, look);
        TellGuard(wasInside);
        if (step.Say is not null)
        {
            Say(step.Say);
        }
    }

    private void TakeStep(GuardStep step, Place place, double look)
    {
        state.GuardPlan.RemoveAt(0);
        state.GuardStuck = false;
        state.GuardInside = step.Inside;
        state.GuardInDoorway = step.Doorway;
        state.Guard = step.Path.Length == 0
            ? Motion.Stand(place, state.At, look, step.Facing, .38)
            : new Motion([place, .. step.Path], step.Pace, state.At, look, 0, .3);
        state.GuardUntil = state.Guard.End ?? state.At + step.Wait;
    }

    /// <summary>
    /// Tells the hacker what the guard does, and the agent only what they can see: a guard in the gallery, or that the
    /// guard has left it. Never how long the guard will stand: a <see cref="Walk"/> does not say.
    /// </summary>
    private void TellGuard(bool wasInside)
    {
        GuardEvent guard = new(state.Guard.ToWalk());
        Tell(Sides.Hacker, guard);
        if (state.GuardInside)
        {
            Tell(Sides.Agent, guard);
        }
        else if (wasInside)
        {
            Tell(Sides.Agent, new GuardEvent(null));
        }
    }

    private void SetLoop(bool on)
    {
        state.Loop = on;
        state.LoopUntil = state.At + (on ? LoopTime : TapeTime);
        Tell(null, new SwitchedEvent(Switches.Loop, on, state.LoopUntil, state.At));
    }

    private void ReadLock()
    {
        if (IsAtVault && !state.LockSeen)
        {
            state.LockSeen = true;
            Tell(Sides.Agent, new LockEvent(state.Lock));
        }
    }

    private void Say(string text)
    {
        state.Radio = text;
        Tell(Sides.Hacker, new RadioEvent(text, state.At));
    }

    private void SoundAlarm(long now, string cause)
    {
        state.Stage = Stages.Alarm;
        state.AlarmAt = now;
        state.AlarmCause = cause;
        state.Tries++;
        state.Suspicion = new Meter(1, 1, 0, now, cause);
        state.Loop = state.Door = false;
        state.LoopUntil = null;
        (Place agent, double look) = state.Agent.When(now);
        state.Agent = Motion.Stand(agent, now, look, look);
        Tell(null, Alarm());
        Tell(null, state.Agent.ToWalk());
        Tell(Sides.Hacker, state.Suspicion.ToSuspicion());
        Say(cause == Causes.Camera ? "Movement on camera one! Lock it down!" : "Intruder in the gallery! Lock it down!");

        state.GuardPlan = GuardRound.Chase(state.Guard.When(now).Place, state.GuardInside, agent);
        GuardGoesOn();
    }

    // ---------------------------------------------------------------- who sees the agent

    /// <summary>
    /// The first moment after <paramref name="from"/>, and not after <paramref name="until"/>, at which suspicion is
    /// full (no cause) or changes its cause. Null when there is none.
    /// </summary>
    private (long At, string? Cause)? LookForChange(long from, long until)
    {
        if (state.Stage != Stages.Playing)
        {
            return null;
        }

        // The steps are the same ones whenever the look begins, so what was foreseen is what happens.
        for (long time = (from / LookStep + 1) * LookStep; ; time += LookStep)
        {
            if (state.Suspicion.Full is { } full && full <= Math.Min(time, until))
            {
                return (Math.Max(full, from), null);
            }

            if (time > until)
            {
                return null;
            }

            string cause = CauseAt(time);
            if (cause != state.Suspicion.Cause)
            {
                return (time, cause);
            }
        }
    }

    /// <summary>Looks whether the agent is seen right after something changed.</summary>
    private void LookAgain()
    {
        if (state.Stage == Stages.Playing && CauseAt(state.At) is { } cause && cause != state.Suspicion.Cause)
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
    private string CauseAt(long time)
    {
        Place agent = state.Agent.When(time).Place;
        if (state.GuardInside && IsSeenByGuard(agent, time))
        {
            return Causes.Guard;
        }

        if (!state.Loop && IsSeenByCamera(agent, time))
        {
            return Causes.Camera;
        }

        return state.GuardStuck ? Causes.Door : Causes.Calm;
    }

    private bool IsSeenByGuard(Place agent, long time)
    {
        (Place guard, double look) = state.Guard.When(time);
        return guard.To(agent) < (state.Lights ? GuardReach : GuardReachDark)
            && Math.Abs(Motion.Between(look, guard.Toward(agent))) < GuardAngle
            && Floor.IsInSight(guard, agent);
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
