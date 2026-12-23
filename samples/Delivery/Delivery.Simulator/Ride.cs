using DeliverySample.Contracts;

namespace DeliverySample.Simulator;

/// <summary>A bicycle on its way along a line: where it is after some seconds. It stands in for a phone's GPS.</summary>
public sealed class Ride
{
    private const double MetresPerDegree = 111_320;

    private readonly IReadOnlyList<GeoPoint> _line;
    private readonly double[] _along;
    private readonly double _metresPerSecond;

    /// <summary>Starts at the first point of the line, to be at the last one after <paramref name="seconds"/>.</summary>
    public Ride(IReadOnlyList<GeoPoint> line, double seconds)
    {
        _line = line;
        _along = new double[line.Count];
        for (int i = 1; i < line.Count; i++)
        {
            _along[i] = _along[i - 1] + Metres(line[i - 1], line[i]);
        }

        _metresPerSecond = seconds > 0 ? Length / seconds : double.MaxValue;
    }

    /// <summary>The length of the line in metres.</summary>
    public double Length => _along[^1];

    /// <summary>How far the bicycle has come, in metres.</summary>
    public double Done { get; private set; }

    /// <summary>True at the end of the line.</summary>
    public bool IsOver => Done >= Length;

    /// <summary>How long the rest of the line takes.</summary>
    public double SecondsLeft => (Length - Done) / _metresPerSecond;

    /// <summary>Where the bicycle is.</summary>
    public GeoPoint At
    {
        get
        {
            int next = 1;
            while (next < _along.Length - 1 && _along[next] < Done)
            {
                next++;
            }

            double piece = _along[next] - _along[next - 1];
            double part = piece == 0 ? 1 : Math.Clamp((Done - _along[next - 1]) / piece, 0, 1);
            GeoPoint a = _line[next - 1];
            GeoPoint b = _line[next];
            return new GeoPoint(Math.Round(a.Lat + ((b.Lat - a.Lat) * part), 6), Math.Round(a.Lng + ((b.Lng - a.Lng) * part), 6));
        }
    }

    /// <summary>Rides on for some seconds.</summary>
    public void Move(double seconds) => Done = Math.Min(Length, Done + (seconds * _metresPerSecond));

    private static double Metres(GeoPoint a, GeoPoint b)
    {
        double north = (b.Lat - a.Lat) * MetresPerDegree;
        double east = (b.Lng - a.Lng) * MetresPerDegree * Math.Cos((a.Lat + b.Lat) * Math.PI / 360);
        return Math.Sqrt((north * north) + (east * east));
    }
}
