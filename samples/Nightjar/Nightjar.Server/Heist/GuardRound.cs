namespace NightjarSample.Server.Heist;

/// <summary>One thing a guard does.</summary>
/// <param name="Path">Where the guard walks, from the end of the step before. Empty to stand still.</param>
/// <param name="Pace">Metres a second.</param>
/// <param name="Wait">How long the guard stands, in milliseconds.</param>
/// <param name="Facing">Where the guard looks while standing.</param>
/// <param name="Room">The room it happens in, one of <see cref="Rooms"/>: the agent sees the guard while in the same one.</param>
/// <param name="Doorway">Whether it leads through the door between the corridor and the gallery, which may be locked.</param>
/// <param name="Say">What the guard says on the radio when it begins.</param>
[GenerateSerializer]
[Immutable]
public sealed record GuardStep(
    [property: Id(0)] Place[] Path,
    [property: Id(1)] double Pace,
    [property: Id(2)] int Wait,
    [property: Id(3)] double Facing,
    [property: Id(4)] string Room,
    [property: Id(5)] bool Doorway,
    [property: Id(6)] string? Say);

/// <summary>
/// The rounds of the two guards. Post 2 has the corridor and the gallery, and looks into the hall by way of the back
/// rooms. Post 3 has the hall and the lobby, and looks into the cloakroom. The hacker's map shows the ways, but how long
/// a guard stops, and where else they look, is different every time.
/// </summary>
public static class GuardRound
{
    private const double WalkPace = 1.25;
    private const double RunPace = 2.7;

    private static readonly Place s_corner = new(-9.6, -3.6);
    private static readonly Place s_doorOutside = new(-8.6, -3.6);
    private static readonly Place s_doorInside = new(-7.4, -3.6);
    private static readonly Place s_west = new(-3.3, -3.7);
    private static readonly Place s_middle = new(3.4, -3.75);
    private static readonly Place s_east = new(6.4, -3.3);
    private static readonly Place s_beforeVault = new(-6.3, -1.7);
    private static readonly Place[] s_back = [new(-11.2, -3), new(-11.7, -.9), new(-14.6, -.9), new(-14.6, .8), new(-12.8, 1.2), new(-12.8, 4.9), new(-13.6, 6), new(-12.5, 7.2), new(-8.8, 9)];
    private static readonly Place s_hallDoor = new(-7.2, 9);
    private static readonly Place s_hallWest = new(-3.7, 8.75);
    private static readonly Place s_hallEast = new(3.7, 8.75);
    private static readonly Place s_arch = new(8, 9);
    private static readonly Place s_lobby = new(10.6, 8.6);
    private static readonly Place s_cloakOutside = new(11, 6.5);
    private static readonly Place s_cloakInside = new(11, 5.3);
    private static readonly Place s_cloakWest = new(8.75, 4.7);

    /// <summary>Where a guard waits between two rounds: at the far end of the corridor, and at the west end of the hall.</summary>
    /// <param name="post">2 or 3.</param>
    public static (Place Place, string Room) PostOf(int post) =>
        post == 2 ? (new(-9.6, .7), Rooms.Corridor) : (new(-6.8, 8.75), Rooms.Hall);

    /// <summary>A round, which starts and ends at the guard's post.</summary>
    /// <param name="post">2 or 3.</param>
    /// <param name="wait">How long the guard stays there first, in milliseconds.</param>
    /// <param name="random">Gives a number from 0 up to 1.</param>
    public static List<GuardStep> Plan(int post, int wait, Func<double> random)
    {
        return post == 2 ? Gallery() : Hall();

        int Vary(int time) => (int)(time * (.75 + random() * .75));

        List<GuardStep> Gallery()
        {
            List<GuardStep> plan =
            [
                Stand(wait, Math.PI, Rooms.Corridor),
                Walk([s_corner, s_doorOutside], Rooms.Corridor, "Starting my round. Gallery first."),
                Doorway(s_doorInside),
                Walk([s_west], Rooms.Gallery),
                Stand(Vary(2600), .75, Rooms.Gallery),
                Walk([s_middle], Rooms.Gallery, "Gallery is quiet."),
                Stand(Vary(2200), -.5, Rooms.Gallery),
            ];
            if (random() < .6)
            {
                plan.Add(Walk([s_east], Rooms.Gallery, "Checking the east end."));
                plan.Add(Stand(Vary(1800), -1, Rooms.Gallery));
            }

            plan.Add(Walk([s_beforeVault], Rooms.Gallery, "Heading for the vault door."));
            plan.Add(Stand(Vary(2000), 0, Rooms.Gallery));
            plan.Add(Walk([s_doorInside], Rooms.Gallery, "Coming out of the gallery."));
            plan.Add(Doorway(s_doorOutside, room: Rooms.Gallery));
            plan.Add(Walk([s_corner, .. s_back], Rooms.Back, "Back in the corridor. Going round to the hall."));
            plan.Add(Walk([s_hallDoor, s_hallWest], Rooms.Hall, "Coming into the hall."));
            plan.Add(Stand(Vary(2500), Math.PI / 2, Rooms.Hall));
            plan.Add(Walk([s_hallDoor], Rooms.Hall, "Nothing in the hall. On my way back."));
            plan.Add(Walk([.. s_back.Reverse(), s_corner, PostOf(2).Place], Rooms.Back));
            return plan;
        }

        List<GuardStep> Hall()
        {
            List<GuardStep> plan =
            [
                Stand(wait, 0, Rooms.Hall),
                Walk([s_hallEast], Rooms.Hall, "Walking down the hall."),
                Stand(Vary(2200), Math.PI, Rooms.Hall),
                Walk([s_arch, s_lobby], Rooms.Hall, "On to the lobby."),
                Stand(Vary(2000), Math.PI / 2, Rooms.Hall),
                Walk([s_cloakOutside], Rooms.Hall, "Looking into the cloakroom."),
                Walk([s_cloakInside], Rooms.Cloakroom),
                Stand(Vary(2600), Math.PI, Rooms.Cloakroom),
            ];
            if (random() < .5)
            {
                plan.Add(Walk([s_cloakWest], Rooms.Cloakroom, "Checking behind the coats."));
                plan.Add(Stand(Vary(2200), Math.PI, Rooms.Cloakroom));
                plan.Add(Walk([s_cloakInside], Rooms.Cloakroom));
            }

            plan.Add(Walk([s_cloakOutside], Rooms.Cloakroom, "Only coats in here."));
            plan.Add(Walk([s_lobby, s_arch, PostOf(3).Place], Rooms.Hall, "Back through the hall."));
            return plan;
        }
    }

    /// <summary>What a guard does when the alarm goes off: runs to the agent if there is a way, or waits.</summary>
    public static List<GuardStep> Chase(Place guard, string room, Place agent, string agentRoom, Gates shut)
    {
        List<GuardStep> plan = [];
        Place from = guard;
        if (agentRoom == Rooms.Gallery && room == Rooms.Corridor)
        {
            plan.Add(Walk(guard.Z > s_corner.Z + .1 ? [s_corner, s_doorOutside] : [s_doorOutside], Rooms.Corridor, pace: RunPace));
        }

        if (agentRoom == Rooms.Gallery && (room == Rooms.Corridor || (room == Rooms.Gallery && guard.X < s_doorInside.X)))
        {
            plan.Add(Doorway(s_doorInside, RunPace));
            from = s_doorInside;
        }
        else if ((agentRoom, room) is (Rooms.Cloakroom, Rooms.Hall) or (Rooms.Hall, Rooms.Cloakroom))
        {
            (Place near, Place far) = room == Rooms.Hall ? (s_cloakOutside, s_cloakInside) : (s_cloakInside, s_cloakOutside);
            plan.Add(Walk([.. Floor.Route(guard, near, shut)[1..], near], room, pace: RunPace));
            plan.Add(Walk([far], agentRoom, pace: RunPace));
            from = far;
        }
        else if (agentRoom != room)
        {
            return [Stand(60_000, 0, room)];
        }

        Place[] route = StopShort(Floor.Route(from, agent, shut), agent);
        if (route.Length > 1)
        {
            plan.Add(Walk(route[1..], agentRoom, pace: RunPace));
            from = route[^1];
        }

        // Longer than any alarm: the guard stays until the two start again.
        plan.Add(Stand(60_000, from.Toward(agent), agentRoom));
        return plan;
    }

    /// <summary>
    /// What a guard does when the shutters come down: runs out of the rooms the agent has to go through, and is shut out of
    /// them until the police are here.
    /// </summary>
    public static List<GuardStep> RunOut(Place guard, string room)
    {
        List<GuardStep> plan = [];
        switch (room)
        {
            case Rooms.Gallery:
                plan.Add(Walk([s_doorInside], room, pace: RunPace));
                plan.Add(Walk([s_doorOutside, s_corner], Rooms.Corridor, pace: RunPace));
                break;
            case Rooms.Cloakroom:
                plan.Add(Walk([s_cloakInside, s_cloakOutside], room, pace: RunPace));
                plan.Add(Walk([s_lobby, s_arch, s_hallDoor], Rooms.Hall, pace: RunPace));
                plan.Add(Walk([s_back[^1]], Rooms.Back, pace: RunPace));
                break;
            case Rooms.Hall:
                plan.Add(Walk(guard.X > s_arch.X ? [s_arch, s_hallDoor] : [s_hallDoor], room, pace: RunPace));
                plan.Add(Walk([s_back[^1]], Rooms.Back, pace: RunPace));
                break;
        }

        plan.Add(Stand(600_000, Math.PI / 2, room is Rooms.Gallery or Rooms.Corridor ? Rooms.Corridor : Rooms.Back));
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

    private static GuardStep Walk(Place[] path, string room, string? say = null, double pace = WalkPace) =>
        new(path, pace, 0, 0, room, Doorway: false, say);

    private static GuardStep Stand(int wait, double facing, string room) => new([], 0, wait, facing, room, Doorway: false, null);

    private static GuardStep Doorway(Place to, double pace = WalkPace, string room = Rooms.Gallery) =>
        new([to], pace, 0, 0, room, Doorway: true, null);
}
