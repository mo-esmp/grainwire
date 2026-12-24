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

/// <summary>
/// The gallery's floor: what stands on it, which ways are free, and what hides one place from another. The browser
/// draws the same things (scene.ts), so a change here has to be made there too.
/// </summary>
public static class Floor
{
    /// <summary>Where the agent comes in, out of reach of the camera and of every place the guard stops at.</summary>
    public static readonly Place Entrance = new(.9, 5.2);

    /// <summary>Where the agent stands to work at the vault's lock.</summary>
    public static readonly Place Vault = new(-6.35, 3.4);

    /// <summary>The camera, high in the north-west corner.</summary>
    public static readonly Place Camera = new(-7.45, -5.5);

    /// <summary>The middle of the vault's door, in the west wall.</summary>
    private static readonly Place s_vaultDoor = new(-7.9, 3.4);

    // How close to a thing a walk may pass: a path is searched with a little more room than it needs.
    private const double SearchRoom = .3;
    private const double WalkRoom = .24;

    private const double HalfWidth = 7.65;
    private const double HalfDepth = 5.65;

    private const double Cell = .35;
    private const int Columns = 46;
    private const int Rows = 34;

    private static readonly Block[] s_blocks =
    [
        new(.4, 0, 1.45, 1.3, Tall: false),       // the ropes around the statue
        new(.4, 0, .75, .75, Tall: true),         // the statue
        new(-4.3, .7, .95, .6, Tall: true),       // the showcase in the west
        new(5, .2, .6, .95, Tall: true),          // the showcase in the east
        new(-2.1, -5.3, .42, .42, Tall: true),    // two busts
        new(2.9, -5.3, .42, .42, Tall: true),
        new(5.9, 4.5, .85, .62, Tall: true),      // two crates
        new(6.95, 3.1, .5, .5, Tall: true),
        new(-1.5, 4.5, 1.25, .4, Tall: false),    // the bench
    ];

    private static readonly (int X, int Z, double Cost)[] s_neighbours =
    [
        (1, 0, 1), (-1, 0, 1), (0, 1, 1), (0, -1, 1),
        (1, 1, 1.41421356), (1, -1, 1.41421356), (-1, 1, 1.41421356), (-1, -1, 1.41421356),
    ];

    private static readonly bool[] s_taken = FindTaken();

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
    /// The shortest free way through the gallery, from where someone stands to a place or, when that is not free, to the
    /// nearest free one. The vault's door leads to the place in front of its lock.
    /// </summary>
    /// <returns>The corners of the way, the start first. Only the start when they are there already.</returns>
    public static Place[] Route(Place from, Place to)
    {
        if (to.To(s_vaultDoor) < 1.7)
        {
            to = Vault;
        }

        int start = CellOf(from);
        int end = CellOf(to);
        if (s_taken[end] || IsTaken(to, WalkRoom))
        {
            end = NearestFree(to);
            to = Centre(end);
        }

        if (from.To(to) < .05)
        {
            return [from];
        }

        int[] previous = Search(s_taken, start, end);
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
        return Straighten(cells);
    }

    /// <summary>
    /// The cells nobody can stand in: those with something in them, and those no way leads to, such as the corner behind
    /// the crates.
    /// </summary>
    private static bool[] FindTaken()
    {
        bool[] taken = [.. Enumerable.Range(0, Columns * Rows).Select(i => IsTaken(Centre(i), SearchRoom))];
        int entrance = CellOf(Entrance);
        int[] reached = Search(taken, entrance, end: -1);
        return [.. taken.Select((isTaken, i) => isTaken || (reached[i] < 0 && i != entrance))];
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
    private static Place[] Straighten(List<Place> way)
    {
        List<Place> corners = [way[0]];
        for (int at = 0; at < way.Count - 1;)
        {
            int next = way.Count - 1;
            while (next > at + 1 && !IsFree(way[at], way[next]))
            {
                next--;
            }

            corners.Add(way[next]);
            at = next;
        }

        return [.. corners];
    }

    private static bool IsFree(Place from, Place to)
    {
        foreach (Block block in s_blocks)
        {
            if (block.IsCrossed(from, to, WalkRoom))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTaken(Place place, double room)
    {
        if (Math.Abs(place.X) > HalfWidth || Math.Abs(place.Z) > HalfDepth)
        {
            return true;
        }

        foreach (Block block in s_blocks)
        {
            if (Math.Abs(place.X - block.X) < block.HalfWidth + room && Math.Abs(place.Z - block.Z) < block.HalfDepth + room)
            {
                return true;
            }
        }

        return false;
    }

    private static int NearestFree(Place place)
    {
        int nearest = 0;
        double distance = double.PositiveInfinity;
        for (int i = 0; i < s_taken.Length; i++)
        {
            double d = place.To(Centre(i));
            if (!s_taken[i] && d < distance)
            {
                (nearest, distance) = (i, d);
            }
        }

        return nearest;
    }

    private static int CellOf(Place place) =>
        (int)Math.Clamp((place.Z + 6) / Cell, 0, Rows - 1) * Columns + (int)Math.Clamp((place.X + 8) / Cell, 0, Columns - 1);

    private static Place Centre(int cell) => new((cell % Columns + .5) * Cell - 8, (cell / Columns + .5) * Cell - 6);

    /// <summary>Something that stands on the floor: its middle, half its size, and whether it hides a person.</summary>
    private readonly record struct Block(double X, double Z, double HalfWidth, double HalfDepth, bool Tall)
    {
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
