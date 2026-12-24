namespace NightjarSample.Server.Heist;

/// <summary>One thing the guard does.</summary>
/// <param name="Path">Where the guard walks, from the end of the step before. Empty to stand still.</param>
/// <param name="Pace">Metres a second.</param>
/// <param name="Wait">How long the guard stands, in milliseconds.</param>
/// <param name="Facing">Where the guard looks while standing.</param>
/// <param name="Inside">Whether it happens in the gallery.</param>
/// <param name="Doorway">Whether it leads through the door to the corridor, which may be locked.</param>
/// <param name="Say">What the guard says on the radio when it begins.</param>
[GenerateSerializer]
[Immutable]
public sealed record GuardStep(
    [property: Id(0)] Place[] Path,
    [property: Id(1)] double Pace,
    [property: Id(2)] int Wait,
    [property: Id(3)] double Facing,
    [property: Id(4)] bool Inside,
    [property: Id(5)] bool Doorway,
    [property: Id(6)] string? Say);

/// <summary>
/// The guard's round: from the corridor through the gallery and back. The hacker's map shows the way, but how long the
/// guard stops, and whether it goes to the east end, is different every time.
/// </summary>
public static class GuardRound
{
    /// <summary>Where the guard waits between two rounds, at the far end of the corridor.</summary>
    public static readonly Place Post = new(-9.6, .7);

    private const double WalkPace = 1.25;
    private const double RunPace = 2.7;

    private static readonly Place s_corner = new(-9.6, -3.6);
    private static readonly Place s_doorOutside = new(-8.6, -3.6);
    private static readonly Place s_doorInside = new(-7.4, -3.6);
    private static readonly Place s_west = new(-3.3, -3.7);
    private static readonly Place s_middle = new(3.4, -3.75);
    private static readonly Place s_east = new(6.4, -3.3);
    private static readonly Place s_beforeVault = new(-6.3, -1.7);

    /// <summary>A round, which starts and ends at <see cref="Post"/>.</summary>
    /// <param name="wait">How long the guard stays at the post first, in milliseconds.</param>
    /// <param name="random">Gives a number from 0 up to 1.</param>
    public static List<GuardStep> Plan(int wait, Func<double> random)
    {
        List<GuardStep> plan =
        [
            Stand(wait, Math.PI, inside: false),
            Walk([s_corner, s_doorOutside], inside: false, say: "Post two, starting my round. Gallery first."),
            Doorway(s_doorInside),
            Walk([s_west]),
            Stand(Vary(2600), .75),
            Walk([s_middle], say: "Gallery is quiet."),
            Stand(Vary(2200), -.5),
        ];
        if (random() < .6)
        {
            plan.Add(Walk([s_east], say: "Checking the east end."));
            plan.Add(Stand(Vary(1800), -1));
        }

        plan.Add(Walk([s_beforeVault], say: "Heading for the vault door."));
        plan.Add(Stand(Vary(2000), 0));
        plan.Add(Walk([s_doorInside], say: "Vault is shut. Coming out."));
        plan.Add(Doorway(s_doorOutside));
        plan.Add(Walk([s_corner, Post], inside: false, say: "Back in the corridor."));
        return plan;

        int Vary(int time) => (int)(time * (.75 + random() * .75));
    }

    /// <summary>The way to the agent when the alarm goes off, from wherever the guard is.</summary>
    public static List<GuardStep> Chase(Place guard, bool inside, Place agent)
    {
        List<GuardStep> plan = [];
        Place from = guard;
        if (!inside)
        {
            plan.Add(Walk(guard.Z > s_corner.Z + .1 ? [s_corner, s_doorOutside] : [s_doorOutside], inside: false, pace: RunPace));
        }

        if (guard.X < s_doorInside.X)
        {
            plan.Add(Doorway(s_doorInside, RunPace));
            from = s_doorInside;
        }

        Place[] route = StopShort(Floor.Route(from, agent), agent);
        if (route.Length > 1)
        {
            plan.Add(Walk(route[1..], pace: RunPace));
            from = route[^1];
        }

        // Longer than any alarm: the guard stays until the two start again.
        plan.Add(Stand(60_000, from.Toward(agent)));
        return plan;
    }

    /// <summary>Ends a way an arm's length from the agent.</summary>
    private static Place[] StopShort(Place[] route, Place agent)
    {
        const double Arm = 1;
        for (int i = 1; i < route.Length; i++)
        {
            if (route[i].To(agent) >= Arm || !Floor.IsInSight(route[i], agent))
            {
                continue;
            }

            double leg = route[i - 1].To(route[i]);
            double keep = Math.Clamp((leg - Arm + route[i].To(agent)) / leg, 0, 1);
            Place stop = new(
                route[i - 1].X + (route[i].X - route[i - 1].X) * keep,
                route[i - 1].Z + (route[i].Z - route[i - 1].Z) * keep);
            return keep < .02 ? route[..i] : [.. route[..i], stop];
        }

        return route;
    }

    private static GuardStep Walk(Place[] path, bool inside = true, double pace = WalkPace, string? say = null) =>
        new(path, pace, 0, 0, inside, Doorway: false, say);

    private static GuardStep Stand(int wait, double facing, bool inside = true) => new([], 0, wait, facing, inside, Doorway: false, null);

    private static GuardStep Doorway(Place to, double pace = WalkPace) => new([to], pace, 0, 0, Inside: true, Doorway: true, null);
}
