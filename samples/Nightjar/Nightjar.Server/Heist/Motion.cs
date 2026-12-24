using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>
/// What someone does from a moment on, as <see cref="Walk"/> tells the browsers: walk along a path at a steady pace, or
/// stand still. Where they are and where they look at any moment follows from it, so nothing has to be kept up to date
/// while they walk. The browser works it out in the same way (motion.ts).
/// </summary>
/// <param name="Path">The corners of the path, the first where it starts. One alone means standing there.</param>
/// <param name="Pace">Metres a second. Zero when standing.</param>
/// <param name="At">When it starts, on the heist's clock.</param>
/// <param name="From">The direction they face when it starts.</param>
/// <param name="Facing">The direction they turn to when standing.</param>
/// <param name="Sway">How far they look to each side while they do it.</param>
[GenerateSerializer]
[Immutable]
public sealed record Motion(
    [property: Id(0)] Place[] Path,
    [property: Id(1)] double Pace,
    [property: Id(2)] long At,
    [property: Id(3)] double From,
    [property: Id(4)] double Facing,
    [property: Id(5)] double Sway)
{
    /// <summary>How long a turn takes, in milliseconds.</summary>
    private const double TurnTime = 400;

    /// <summary>How fast they look from side to side, in radians a second.</summary>
    private const double SwayRate = 1.1;

    /// <summary>Standing at a place, turning from one direction to another.</summary>
    public static Motion Stand(Place place, long at, double from, double facing, double sway = 0) => new([place], 0, at, from, facing, sway);

    /// <summary>When the walk ends, or null for someone who stands.</summary>
    public long? End
    {
        get
        {
            if (Path.Length < 2)
            {
                return null;
            }

            double length = 0;
            for (int i = 1; i < Path.Length; i++)
            {
                length += Path[i - 1].To(Path[i]);
            }

            return At + (long)Math.Ceiling(length / Pace * 1000);
        }
    }

    /// <summary>Where they are, and which way they look, at a moment. Before the start and after the end they stand.</summary>
    public (Place Place, double Look) When(long time)
    {
        double elapsed = Math.Max(0, time - At);
        double sway = Sway * Math.Sin(elapsed / 1000 * SwayRate);
        double from = From;
        double left = elapsed / 1000 * Pace;
        double legStarted = 0;
        for (int i = 1; i < Path.Length; i++)
        {
            double leg = Path[i - 1].To(Path[i]);
            double direction = Path[i - 1].Toward(Path[i]);
            if (left <= leg || i == Path.Length - 1)
            {
                double done = leg < 1e-9 ? 1 : Math.Min(1, left / leg);
                Place place = new(
                    Path[i - 1].X + (Path[i].X - Path[i - 1].X) * done,
                    Path[i - 1].Z + (Path[i].Z - Path[i - 1].Z) * done);
                return (place, Turn(from, direction, elapsed - legStarted) + sway);
            }

            left -= leg;
            legStarted += leg / Pace * 1000;
            from = direction;
        }

        return (Path[0], Turn(from, Facing, elapsed) + sway);
    }

    /// <summary>As the browsers get it.</summary>
    public Walk ToWalk() => new([.. Path.Select(p => new Spot(Round(p.X), Round(p.Z)))], Pace, At, Round(From), Round(Facing), Sway);

    /// <summary>The shorter way round from one direction to another, as an angle between minus and plus half a turn.</summary>
    public static double Between(double from, double to) => Math.IEEERemainder(to - from, Math.Tau);

    private static double Turn(double from, double to, double elapsed) => from + Between(from, to) * Math.Min(1, elapsed / TurnTime);

    // A tenth of a millimetre is enough to draw with, and saves half the bytes of a walk.
    private static double Round(double value) => Math.Round(value, 4);
}
