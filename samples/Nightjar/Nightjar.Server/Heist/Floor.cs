using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>A place on the floor, in metres from the middle of the gallery: x to the east, z to the south.</summary>
[GenerateSerializer]
[Immutable]
public readonly record struct Place([property: Id(0)] double X, [property: Id(1)] double Z)
{
    /// <summary>How far another place is.</summary>
    public double To(Place other) => Math.Sqrt((other.X - X) * (other.X - X) + (other.Z - Z) * (other.Z - Z));

    /// <summary>The direction another place is in: 0 to the south, a quarter turn to the east.</summary>
    public double Toward(Place other) => Math.Atan2(other.X - X, other.Z - Z);
}

/// <summary>The rooms of the storey, as far as the game tells them apart.</summary>
public static class Rooms
{
    /// <summary>Where the agent comes in.</summary>
    public const string Cloakroom = "cloakroom";

    /// <summary>The main hall with the lobby.</summary>
    public const string Hall = "hall";
    public const string Gallery = "gallery";
    public const string Vault = "vault";

    /// <summary>The corridor behind the gallery. Only guards go there, and in the rooms at the back.</summary>
    public const string Corridor = "corridor";
    public const string Back = "back";

    /// <summary>The room a place is in, for the four the agent can be in.</summary>
    public static string Of(Place place) =>
        place.X < -8 ? Vault : place.Z >= 6 ? Hall : place.X > 8 ? Cloakroom : Gallery;
}

/// <summary>The doors that can be shut for the agent. As flags, so that a set of them is one value.</summary>
[Flags]
public enum Gates
{
    /// <summary>All are open.</summary>
    None = 0,

    /// <summary>The round door between the gallery and the vault.</summary>
    Vault = 1,

    /// <summary>The door between the hall and the gallery.</summary>
    Gallery = 2,

    /// <summary>The opening between the hall and the lobby.</summary>
    Lobby = 4,

    /// <summary>The museum's main door, from the lobby to the street.</summary>
    Street = 8,
}

/// <summary>
/// The storey's floor: what stands on it, which ways are free, and what hides one place from another. The browser draws
/// the same things (scene.ts and plan.ts), so a change here has to be made there too.
/// </summary>
public static class Floor
{
    /// <summary>The camera, high in the gallery's north-west corner.</summary>
    public static readonly Place Camera = new(-7.45, -5.5);

    // How close to a thing a walk may pass: a path is searched with a little more room than it needs.
    private const double SearchRoom = .3;
    private const double WalkRoom = .24;

    private const double West = -12.2;
    private const double North = -6;
    private const double Cell = .35;
    private const int Columns = 75;
    private const int Rows = 50;

    private static readonly Block[] s_blocks =
    [
        // the gallery
        new(.4, 0, 1.45, 1.3, Tall: false),       // the ropes around the statue
        new(.4, 0, .75, .75, Tall: true),         // the statue
        new(-4.3, .7, .95, .6, Tall: true),       // the showcase in the west
        new(5, .2, .6, .95, Tall: true),          // the showcase in the east
        new(-2.1, -5.3, .42, .42, Tall: true),    // two busts
        new(2.9, -5.3, .42, .42, Tall: true),
        new(5.9, 4.5, .85, .62, Tall: true),      // two crates
        new(6.95, 3.1, .5, .5, Tall: true),
        new(-1.5, 4.5, 1.25, .4, Tall: false),    // the bench

        // the cloakroom
        new(10.85, 2, 1.65, .3, Tall: true),      // two racks full of coats
        new(10.85, 3.7, 1.65, .3, Tall: true),
        new(13.1, 5, .4, .6, Tall: false),        // the counter

        // the hall: eight pillars, and the desk in the lobby
        new(-5.4, 7.5, .4, .4, Tall: true),
        new(-1.9, 7.5, .4, .4, Tall: true),
        new(1.9, 7.5, .4, .4, Tall: true),
        new(5.4, 7.5, .4, .4, Tall: true),
        new(-5.4, 10, .4, .4, Tall: true),
        new(-1.9, 10, .4, .4, Tall: true),
        new(1.9, 10, .4, .4, Tall: true),
        new(5.4, 10, .4, .4, Tall: true),
        new(12.3, 8.9, .4, 1.1, Tall: true),

        // the vault: the shelves and the pedestal
        new(-11.6, 3.85, .3, 2.15, Tall: true),
        new(-10.3, 3.6, .35, .35, Tall: false),

        // the walls, with gaps for the doors
        Wall(-8, -6, 8, -6),
        Wall(-8, -6, -8, 2.7),
        Wall(-8, 4.1, -8, 11.4),
        Wall(-12, 1.7, -8, 1.7),
        Wall(-12, 6, -1, 6),
        Wall(1, 6, 10.3, 6),
        Wall(11.7, 6, 13.8, 6),
        Wall(8, -6, 8, 8),
        Wall(8, 10, 8, 11.4),
        Wall(8, .6, 13.8, .6),
        Wall(13.8, .6, 13.8, 11.4),
        Wall(-8, 11.4, 13.8, 11.4),
    ];

    private static readonly (Gates Gate, Block Block)[] s_gates =
    [
        (Gates.Vault, Wall(-8, 2.7, -8, 4.1)),
        (Gates.Gallery, Wall(-1, 6, 1, 6)),
        (Gates.Lobby, Wall(8, 8, 8, 10)),
    ];

    private static readonly (int X, int Z, double Cost)[] s_neighbours =
    [
        (1, 0, 1), (-1, 0, 1), (0, 1, 1), (0, -1, 1),
        (1, 1, 1.41421356), (1, -1, 1.41421356), (-1, 1, 1.41421356), (-1, -1, 1.41421356),
    ];

    /// <summary>Where the agent stands to use a thing, and which way they face there. The names are in <see cref="Things"/>.</summary>
    private static readonly Dictionary<string, (Place Place, double Facing)> s_things = new()
    {
        [Things.Memo] = (new(12.1, 5), Math.PI / 2),
        [Things.Coat + 0] = (new(9.65, 2.85), Math.PI),
        [Things.Coat + 1] = (new(10.45, 2.85), Math.PI),
        [Things.Coat + 2] = (new(11.25, 2.85), Math.PI),
        [Things.Coat + 3] = (new(12.05, 2.85), Math.PI),
        [Things.Coat + 4] = (new(9.65, 4.35), Math.PI),
        [Things.Coat + 5] = (new(10.45, 4.35), Math.PI),
        [Things.Coat + 6] = (new(11.25, 4.35), Math.PI),
        [Things.Coat + 7] = (new(12.05, 4.35), Math.PI),
        [Things.Door] = (new(0, 6.65), Math.PI),
        [Things.Picture + 0] = (new(-7.25, -1.55), -Math.PI / 2),
        [Things.Picture + 1] = (new(-7.25, .75), -Math.PI / 2),
        [Things.Picture + 2] = (new(-2.1, -4.5), Math.PI),
        [Things.Picture + 3] = (new(2.9, -4.5), Math.PI),
        [Things.Lock] = (new(-6.35, 3.4), -Math.PI / 2),
        [Things.Lark] = (new(-9.5, 3.6), -Math.PI / 2),
        [Things.Shutter + 0] = (new(-8.7, 3.4), Math.PI / 2),
        [Things.Shutter + 1] = (new(0, 5.35), 0),
        [Things.Shutter + 2] = (new(7.35, 9), Math.PI / 2),
        [Things.Shutter + 3] = (new(11, 10.75), 0),
    };

    private static readonly bool[] s_taken = FindTaken();

    /// <summary>Everything the agent can walk up to.</summary>
    public static IEnumerable<string> AllThings => s_things.Keys;

    /// <summary>Whether there is a thing of this name, which a player may have made up.</summary>
    public static bool Has(string thing) => s_things.ContainsKey(thing);

    /// <summary>Where the agent stands to use a thing.</summary>
    /// <exception cref="KeyNotFoundException">There is no such thing.</exception>
    public static (Place Place, double Facing) SpotOf(string thing) => s_things[thing];

    /// <summary>Where the agent starts in a room, and which way they face: next to the door they come from.</summary>
    public static (Place Place, double Facing) EntranceOf(string room) => room switch
    {
        Rooms.Cloakroom => (new(10.9, 1.2), 0),
        Rooms.Hall => (new(12.9, 6.9), 0),
        _ => (new(.9, 5.2), Math.PI),
    };

    /// <summary>Whether nothing tall stands between two places.</summary>
    public static bool IsInSight(Place from, Place to)
    {
        foreach (Block block in s_blocks)
        {
            if (block.Tall && block.IsCrossed(from, to, 0))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The shortest free way from where someone stands to a place or, when that is not free, to the nearest one they can
    /// get to.
    /// </summary>
    /// <param name="from">Where they stand.</param>
    /// <param name="to">Where they want to go.</param>
    /// <param name="shut">The doors that are shut.</param>
    /// <returns>The corners of the way, the start first. Only the start when they are there already.</returns>
    public static Place[] Route(Place from, Place to, Gates shut)
    {
        bool[] taken = TakenWith(shut);
        int start = CellOf(from);
        int end = CellOf(to);
        int[]? previous = null;
        if (!taken[end] && !IsTaken(to, WalkRoom))
        {
            previous = Search(taken, start, end);
        }

        if (previous is null || (previous[end] < 0 && end != start))
        {
            // Not free, or behind a door that is shut: as near as they can get.
            previous = Search(taken, start, end: -1);
            end = NearestReached(previous, start, to);
            to = Centre(end);
        }

        if (from.To(to) < .05)
        {
            return [from];
        }

        List<Place> cells = [to];
        for (int i = previous[end]; i >= 0; i = previous[i])
        {
            cells.Add(Centre(i));
        }

        cells.Reverse();
        if (cells.Count == 1)
        {
            // Both in one cell: the way is the step between them.
            return [from, to];
        }

        cells[0] = from;
        return Straighten(cells, shut);
    }

    /// <summary>
    /// The cells nobody can stand in: those with something in them, and those no way leads to, such as the corner behind
    /// the crates and everything outside.
    /// </summary>
    private static bool[] FindTaken()
    {
        bool[] taken = [.. Enumerable.Range(0, Columns * Rows).Select(i => IsTaken(Centre(i), SearchRoom))];
        int entrance = CellOf(EntranceOf(Rooms.Gallery).Place);
        int[] reached = Search(taken, entrance, end: -1);
        return [.. taken.Select((isTaken, i) => isTaken || (reached[i] < 0 && i != entrance))];
    }

    /// <summary>The cells nobody can stand in while some doors are shut.</summary>
    private static bool[] TakenWith(Gates shut)
    {
        if (shut == Gates.None)
        {
            return s_taken;
        }

        bool[] taken = [.. s_taken];
        foreach ((Gates gate, Block block) in s_gates)
        {
            if (!shut.HasFlag(gate))
            {
                continue;
            }

            for (int i = 0; i < taken.Length; i++)
            {
                taken[i] |= block.IsNear(Centre(i), SearchRoom);
            }
        }

        return taken;
    }

    /// <summary>For each cell, the one before it on the way from the start, or -1. An end stops the search there.</summary>
    private static int[] Search(bool[] taken, int start, int end)
    {
        double[] cost = new double[taken.Length];
        int[] previous = new int[taken.Length];
        Array.Fill(cost, double.PositiveInfinity);
        Array.Fill(previous, -1);
        PriorityQueue<int, double> open = new();
        cost[start] = 0;
        open.Enqueue(start, 0);
        while (open.TryDequeue(out int cell, out _) && cell != end)
        {
            (int row, int column) = Math.DivRem(cell, Columns);
            foreach ((int dx, int dz, double step) in s_neighbours)
            {
                int x = column + dx;
                int z = row + dz;
                int next = z * Columns + x;
                if (x < 0 || z < 0 || x >= Columns || z >= Rows || taken[next] || cost[cell] + step >= cost[next])
                {
                    continue;
                }

                cost[next] = cost[cell] + step;
                previous[next] = cell;
                open.Enqueue(next, cost[next] + (end < 0 ? 0 : Centre(next).To(Centre(end)) / Cell));
            }
        }

        return previous;
    }

    /// <summary>Drops every corner that a straight line can leave out.</summary>
    private static Place[] Straighten(List<Place> way, Gates shut)
    {
        List<Place> corners = [way[0]];
        for (int at = 0; at < way.Count - 1;)
        {
            int next = way.Count - 1;
            while (next > at + 1 && !IsFree(way[at], way[next], shut))
            {
                next--;
            }

            corners.Add(way[next]);
            at = next;
        }

        return [.. corners];
    }

    private static bool IsFree(Place from, Place to, Gates shut)
    {
        foreach (Block block in s_blocks)
        {
            if (block.IsCrossed(from, to, WalkRoom))
            {
                return false;
            }
        }

        foreach ((Gates gate, Block block) in s_gates)
        {
            if (shut.HasFlag(gate) && block.IsCrossed(from, to, WalkRoom))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTaken(Place place, double room)
    {
        foreach (Block block in s_blocks)
        {
            if (block.IsNear(place, room))
            {
                return true;
            }
        }

        return false;
    }

    private static int NearestReached(int[] previous, int start, Place place)
    {
        int nearest = start;
        double distance = place.To(Centre(start));
        for (int i = 0; i < previous.Length; i++)
        {
            double d = place.To(Centre(i));
            if (previous[i] >= 0 && d < distance)
            {
                (nearest, distance) = (i, d);
            }
        }

        return nearest;
    }

    private static int CellOf(Place place) =>
        (int)Math.Clamp((place.Z - North) / Cell, 0, Rows - 1) * Columns + (int)Math.Clamp((place.X - West) / Cell, 0, Columns - 1);

    private static Place Centre(int cell) => new((cell % Columns + .5) * Cell + West, (cell / Columns + .5) * Cell + North);

    private static Block Wall(double x0, double z0, double x1, double z1) =>
        new((x0 + x1) / 2, (z0 + z1) / 2, (x1 - x0) / 2 + .05, (z1 - z0) / 2 + .05, Tall: true);

    /// <summary>Something that stands on the floor: its middle, half its size, and whether it hides a person.</summary>
    private readonly record struct Block(double X, double Z, double HalfWidth, double HalfDepth, bool Tall)
    {
        /// <summary>Whether a place is in it, or closer to it than <paramref name="room"/>.</summary>
        public bool IsNear(Place place, double room) => Math.Abs(place.X - X) < HalfWidth + room && Math.Abs(place.Z - Z) < HalfDepth + room;

        /// <summary>Whether a straight line passes through it, or closer to it than <paramref name="room"/>.</summary>
        public bool IsCrossed(Place from, Place to, double room)
        {
            double enter = 0;
            double leave = 1;
            return Clip(from.X - X, to.X - from.X, HalfWidth + room, ref enter, ref leave)
                && Clip(from.Z - Z, to.Z - from.Z, HalfDepth + room, ref enter, ref leave);
        }

        private static bool Clip(double start, double length, double half, ref double enter, ref double leave)
        {
            if (Math.Abs(length) < 1e-9)
            {
                return Math.Abs(start) < half;
            }

            double a = (-half - start) / length;
            double b = (half - start) / length;
            enter = Math.Max(enter, Math.Min(a, b));
            leave = Math.Min(leave, Math.Max(a, b));
            return enter < leave;
        }
    }
}
