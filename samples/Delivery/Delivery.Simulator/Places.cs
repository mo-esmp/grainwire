using DeliverySample.Contracts;

namespace DeliverySample.Simulator;

/// <summary>Places in the part of the city the sample covers.</summary>
public static class Places
{
    /// <summary>Somewhere in the middle of the city, not at the edge of the map.</summary>
    public static GeoPoint Random() => new(
        Math.Round(52.3615 + (System.Random.Shared.NextDouble() * 0.0205), 5), Math.Round(4.8815 + (System.Random.Shared.NextDouble() * 0.0305), 5));
}
