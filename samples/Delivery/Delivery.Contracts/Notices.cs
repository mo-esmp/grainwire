namespace DeliverySample.Contracts;

/// <summary>The notices that reach a person on their own channel, whatever room they have open.</summary>
public static class Notices
{
    /// <summary>For a shop: a customer placed an order. The data is an <see cref="OrderNotice"/>. Kept.</summary>
    public const string OrderPlaced = "order-placed";

    /// <summary>For a courier: a job they can take or pass. The data is a <see cref="JobOffer"/>. Not kept.</summary>
    public const string JobOffered = "job-offered";
}

/// <summary>The data of order-placed.</summary>
/// <param name="Order">The order's id: join the room "order" with it.</param>
public sealed record OrderNotice(string Order);

/// <summary>The data of job-offered.</summary>
/// <param name="Order">The order's id: join the room "order" with it, then take or pass.</param>
/// <param name="ShopName">Where to pick up.</param>
/// <param name="ShopAt">Where the shop is.</param>
/// <param name="Door">Where it goes.</param>
/// <param name="Until">When the job goes to another courier.</param>
public sealed record JobOffer(string Order, string ShopName, GeoPoint ShopAt, GeoPoint Door, DateTimeOffset Until);

/// <summary>A shop and its menu, from <c>GET /api/shops</c>.</summary>
/// <param name="Id">The shop's id. Its till and its screen connect as <c>shop-{id}</c>.</param>
/// <param name="Name">The shop's name.</param>
/// <param name="Street">The street it is in.</param>
/// <param name="At">Where it is.</param>
/// <param name="Minutes">How long its food takes, in minutes.</param>
/// <param name="Menu">What it sells.</param>
public sealed record Shop(string Id, string Name, string Street, GeoPoint At, int Minutes, IReadOnlyList<Dish> Menu)
{
    /// <summary>The player id the shop connects with.</summary>
    public string Player => "shop-" + Id;
}

/// <summary>A dish on a menu.</summary>
/// <param name="Id">The dish's id on this menu.</param>
/// <param name="Name">Its name.</param>
/// <param name="Cents">Its price in euro cents.</param>
public sealed record Dish(string Id, string Name, int Cents);

/// <summary>A way through the streets, from <c>GET /api/route</c>.</summary>
/// <param name="Line">The way.</param>
/// <param name="Metres">Its length.</param>
/// <param name="Seconds">How long a bicycle takes for it at the sample's pace.</param>
/// <param name="Bridges">The bridges on it, in order.</param>
public sealed record StreetRoute(IReadOnlyList<GeoPoint> Line, double Metres, double Seconds, IReadOnlyList<Bridge> Bridges);

/// <summary>A bridge on a way.</summary>
/// <param name="Name">The name of the bridge or of the street over it, or null.</param>
/// <param name="At">Where it is.</param>
/// <param name="Metres">How far along the way it is.</param>
public sealed record Bridge(string? Name, GeoPoint At, double Metres);
