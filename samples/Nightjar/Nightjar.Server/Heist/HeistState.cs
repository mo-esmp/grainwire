using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>
/// A heist, secrets included. Every time in it is on the heist's clock (see <see cref="NightjarState"/>).
/// </summary>
[GenerateSerializer]
public sealed class HeistState
{
    /// <summary>One of <see cref="Stages"/>.</summary>
    [Id(0)] public string Stage { get; set; } = Stages.Waiting;

    /// <summary>How far the heist has been played: everything due before it has happened.</summary>
    [Id(1)] public long At { get; set; }

    /// <summary>What the next random number is made from. It is part of the state, so a command that is undone draws none.</summary>
    [Id(2)] public ulong Random { get; set; }

    /// <summary>The cloakroom's book: whose coat has which number.</summary>
    [Id(3)] public (string Name, int Ticket)[] Book { get; set; } = [];

    /// <summary>The numbers on the eight coats.</summary>
    [Id(4)] public int[] Tickets { get; set; } = [];

    /// <summary>Whose coat has the key card.</summary>
    [Id(5)] public string Owner { get; set; } = "";

    /// <summary>The paintings as the catalogue has them.</summary>
    [Id(6)] public Picture[] Catalogue { get; set; } = [];

    /// <summary>The paintings as they hang: one of them is a fake.</summary>
    [Id(7)] public Picture[] Pictures { get; set; } = [];

    /// <summary>Which painting is the fake.</summary>
    [Id(8)] public int Fake { get; set; }

    /// <summary>The symbols behind the fake painting, which the vault's lock takes as digits, from left to right.</summary>
    [Id(9)] public string[] Lock { get; set; } = [];

    /// <summary>The hacker's note: every symbol with its digit.</summary>
    [Id(10)] public Dictionary<string, int> Note { get; set; } = [];

    /// <summary>What the two have done: some of <see cref="Steps"/>, in order.</summary>
    [Id(11)] public List<string> Done { get; set; } = [];

    /// <summary>Whether the agent has read the memo.</summary>
    [Id(12)] public bool MemoRead { get; set; }

    /// <summary>What the agent does.</summary>
    [Id(13)] public Motion Agent { get; set; } = Motion.Stand(Floor.EntranceOf(Rooms.Cloakroom).Place, 0, 0, 0);

    /// <summary>The room the agent is in, one of <see cref="Rooms"/>.</summary>
    [Id(14)] public string Room { get; set; } = Rooms.Cloakroom;

    /// <summary>The thing the agent walks up to, or stands at when the walk is over. Null for a mere place.</summary>
    [Id(15)] public string? Thing { get; set; }

    /// <summary>The two guards: post 2 and post 3.</summary>
    [Id(16)] public GuardState[] Guards { get; set; } = [];

    /// <summary>The last thing a guard said on the radio.</summary>
    [Id(17)] public string Radio { get; set; } = "";

    /// <summary>The camera's loop.</summary>
    [Id(18)] public Spell Loop { get; set; }

    /// <summary>The dark in the gallery.</summary>
    [Id(19)] public Spell Dark { get; set; }

    /// <summary>The dark in the hall.</summary>
    [Id(20)] public Spell HallDark { get; set; }

    /// <summary>Whether the door from the corridor to the gallery is locked.</summary>
    [Id(21)] public bool Door { get; set; }

    /// <summary>Where the camera's turn began.</summary>
    [Id(22)] public double CameraPhase { get; set; }

    /// <summary>How suspicious the guards are, and where that is heading.</summary>
    [Id(23)] public Meter Suspicion { get; set; } = Meter.Calm(HeistGame.Rest, 0);

    /// <summary>How many times the alarm has gone off, or the police came.</summary>
    [Id(24)] public int Tries { get; set; }

    /// <summary>What set off the alarm that is going.</summary>
    [Id(25)] public string AlarmCause { get; set; } = "";

    /// <summary>When the alarm went off.</summary>
    [Id(26)] public long AlarmAt { get; set; }

    /// <summary>The symbols on the four shutters, two each, in the order of the way out.</summary>
    [Id(27)] public string[][] Plates { get; set; } = [];

    /// <summary>The symbols on the eight breakers, two each.</summary>
    [Id(28)] public string[][] Breakers { get; set; } = [];

    /// <summary>How many shutters are open again.</summary>
    [Id(29)] public int ShuttersOpen { get; set; }

    /// <summary>When the Lark was taken.</summary>
    [Id(30)] public long EscapeAt { get; set; }

    /// <summary>When the breakers work again after a wrong one.</summary>
    [Id(31)] public long? JamUntil { get; set; }

    /// <summary>When the heist was won or lost.</summary>
    [Id(32)] public long? OverAt { get; set; }
}

/// <summary>A painting, as <see cref="PictureView"/> tells of it.</summary>
[GenerateSerializer]
[Immutable]
public sealed record Picture([property: Id(0)] string Name, [property: Id(1)] int[] Details)
{
    /// <summary>As a browser gets it.</summary>
    public PictureView ToView() => new(Name, Details);
}

/// <summary>A guard, and what they do. No player is told the plan.</summary>
[GenerateSerializer]
public sealed class GuardState
{
    /// <summary>Which guard: 2 or 3.</summary>
    [Id(0)] public int Post { get; set; }

    /// <summary>What the guard does.</summary>
    [Id(1)] public Motion Motion { get; set; } = Motion.Stand(default, 0, 0, 0);

    /// <summary>When the guard does the next thing. <see cref="long.MaxValue"/> while they cannot go on.</summary>
    [Id(2)] public long Until { get; set; }

    /// <summary>The room the guard is in, one of <see cref="Rooms"/>.</summary>
    [Id(3)] public string Room { get; set; } = "";

    /// <summary>Whether the guard stands before the locked door.</summary>
    [Id(4)] public bool Stuck { get; set; }

    /// <summary>Whether the guard is in that doorway, so that the door cannot be locked.</summary>
    [Id(5)] public bool InDoorway { get; set; }

    /// <summary>What the guard does after this.</summary>
    [Id(6)] public List<GuardStep> Plan { get; set; } = [];
}

/// <summary>Something that lasts for a time, and can be done again some time after it: a loop, or the dark.</summary>
/// <param name="On">Whether it goes on.</param>
/// <param name="Until">When it ends or, after it has ended, when it can be done again. Null before the first time.</param>
[GenerateSerializer]
[Immutable]
public readonly record struct Spell([property: Id(0)] bool On, [property: Id(1)] long? Until);

/// <summary>A value that moves towards another at a steady rate, as <see cref="Suspicion"/> tells the hacker.</summary>
[GenerateSerializer]
[Immutable]
public readonly record struct Meter(
    [property: Id(0)] double Value,
    [property: Id(1)] double Toward,
    [property: Id(2)] double Rate,
    [property: Id(3)] long At,
    [property: Id(4)] string Cause)
{
    /// <summary>Suspicion that settles down from a value.</summary>
    public static Meter Calm(double value, long at) => new(value, HeistGame.Rest, HeistGame.CalmRate, at, Causes.Calm);

    /// <summary>The value at a moment.</summary>
    public double When(long time)
    {
        double change = Rate * Math.Max(0, time - At) / 1000;
        return Value < Toward ? Math.Min(Toward, Value + change) : Math.Max(Toward, Value - change);
    }

    /// <summary>When it reaches 1, or null when it does not.</summary>
    public long? Full => Toward < 1 ? null : At + (long)Math.Ceiling(Math.Max(0, 1 - Value) / Rate * 1000);

    /// <summary>As the hacker gets it.</summary>
    public Suspicion ToSuspicion() => new(Math.Round(Value, 4), Toward, Rate, At, Cause);
}
