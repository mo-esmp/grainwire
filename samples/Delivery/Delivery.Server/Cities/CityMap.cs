using GrainWire;
using GrainWire.Protocol;

namespace DeliverySample.Server.Cities;

/// <summary>The one city of the sample: its room and the part of it that the map covers.</summary>
public static class CityMap
{
    /// <summary>The southern edge of the map, in degrees.</summary>
    public const double South = 52.358;

    /// <summary>The western edge of the map, in degrees.</summary>
    public const double West = 4.878;

    /// <summary>The northern edge of the map, in degrees.</summary>
    public const double North = 52.3865;

    /// <summary>The eastern edge of the map, in degrees.</summary>
    public const double East = 4.925;

    /// <summary>The room every courier on duty is in. An app for more than one city has one room for each.</summary>
    public static RoomAddress Room { get; } = new("city", "amsterdam");
}
