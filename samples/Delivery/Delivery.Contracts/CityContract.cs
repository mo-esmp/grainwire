using GrainWire;

namespace DeliverySample.Contracts;

/// <summary>
/// The city: every courier on duty and every order that is on its way. Couriers send it their position, orders ask it
/// for the nearest free courier, and the city screen watches it. It has no storage provider: a courier's phone tells it
/// the position again a second later.
/// </summary>
[RoomContract("city", View = typeof(CityView))]
public interface ICityRoom
{
    /// <summary>Where a courier on duty is, about once a second. Nobody waits for an answer.</summary>
    [RoomCommand("position")]
    void Position(DutyPosition request);

    /// <summary>
    /// What moved, at most once a second for the whole city, however many couriers there are. Only the screens get it:
    /// a courier does not learn where the others are.
    /// </summary>
    [RoomEvent("moved")]
    void Moved(CityView data);
}

/// <summary>What someone who joins the city is. Sent as the join data.</summary>
/// <param name="Role">"courier" for a courier who starts work. Anything else watches.</param>
public sealed record JoinCity(string? Role);

/// <summary>The body of position.</summary>
/// <param name="At">Where the courier is.</param>
public sealed record DutyPosition(GeoPoint At);

/// <summary>The city as its screens see it.</summary>
/// <param name="Couriers">The couriers on duty.</param>
/// <param name="Orders">The orders that are not finished.</param>
/// <param name="Delivered">How many orders were delivered since the city opened.</param>
public sealed record CityView(IReadOnlyList<CityCourier> Couriers, IReadOnlyList<CityOrder> Orders, int Delivered);

/// <summary>A courier on duty.</summary>
/// <param name="Name">The courier's name.</param>
/// <param name="At">Where they are.</param>
/// <param name="Order">The order they ride for, or null while they are free.</param>
/// <param name="Online">False while their phone has no connection.</param>
public sealed record CityCourier(string Name, GeoPoint At, string? Order, bool Online);

/// <summary>An order as the city knows it. An order tells the city about itself after each step.</summary>
/// <param name="Id">The order's id.</param>
/// <param name="Status">Where it stands: one of <see cref="OrderStatus"/>.</param>
/// <param name="Shop">The shop's id.</param>
/// <param name="ShopAt">Where the shop is.</param>
/// <param name="Door">Where it goes.</param>
/// <param name="Courier">The courier who has it, or null.</param>
public sealed record CityOrder(
    string Id, string Status, string Shop, GeoPoint ShopAt,
    GeoPoint Door, string? Courier);

/// <summary>The roles in the city.</summary>
public static class CityRoles
{
    public const string Courier = "courier";
    public const string Screen = "screen";
}
