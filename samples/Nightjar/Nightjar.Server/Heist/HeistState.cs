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

    /// <summary>The symbols on the vault's lock, from left to right.</summary>
    [Id(3)] public string[] Lock { get; set; } = [];

    /// <summary>The hacker's note: every symbol with its digit.</summary>
    [Id(4)] public Dictionary<string, int> Note { get; set; } = [];

    /// <summary>Whether the agent has stood at the lock, and so knows its symbols.</summary>
    [Id(5)] public bool LockSeen { get; set; }

    /// <summary>What the agent does.</summary>
    [Id(6)] public Motion Agent { get; set; } = Motion.Stand(Floor.Entrance, 0, Math.PI, Math.PI);

    /// <summary>What the guard does.</summary>
    [Id(7)] public Motion Guard { get; set; } = Motion.Stand(GuardRound.Post, 0, Math.PI, Math.PI);

    /// <summary>When the guard does the next thing. <see cref="long.MaxValue"/> while the guard cannot go on.</summary>
    [Id(8)] public long GuardUntil { get; set; }

    /// <summary>Whether the guard is in the gallery, where the agent sees it.</summary>
    [Id(9)] public bool GuardInside { get; set; }

    /// <summary>Whether the guard stands before the locked door.</summary>
    [Id(10)] public bool GuardStuck { get; set; }

    /// <summary>Whether the guard is in the doorway, so that the door cannot be locked.</summary>
    [Id(11)] public bool GuardInDoorway { get; set; }

    /// <summary>What the guard does after this. No player is told.</summary>
    [Id(12)] public List<GuardStep> GuardPlan { get; set; } = [];

    /// <summary>The last thing the guard said on the radio.</summary>
    [Id(13)] public string Radio { get; set; } = "";

    /// <summary>Whether the camera plays a loop.</summary>
    [Id(14)] public bool Loop { get; set; }

    /// <summary>When the loop ends or, after it has ended, when another can start. Null when one can start.</summary>
    [Id(15)] public long? LoopUntil { get; set; }

    /// <summary>Whether the door to the corridor is locked.</summary>
    [Id(16)] public bool Door { get; set; }

    /// <summary>Whether the gallery's lights are on.</summary>
    [Id(17)] public bool Lights { get; set; } = true;

    /// <summary>Where the camera's turn began.</summary>
    [Id(18)] public double CameraPhase { get; set; }

    /// <summary>How suspicious the guards are, and where that is heading.</summary>
    [Id(19)] public Meter Suspicion { get; set; } = Meter.Calm(HeistGame.Rest, 0);

    /// <summary>How many times the alarm has gone off.</summary>
    [Id(20)] public int Tries { get; set; }

    /// <summary>What set off the alarm that is going.</summary>
    [Id(21)] public string AlarmCause { get; set; } = "";

    /// <summary>When the alarm went off.</summary>
    [Id(22)] public long AlarmAt { get; set; }

    /// <summary>When the vault was opened.</summary>
    [Id(23)] public long? OpenedAt { get; set; }
}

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
