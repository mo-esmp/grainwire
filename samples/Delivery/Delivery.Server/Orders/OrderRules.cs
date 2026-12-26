using System.Security.Cryptography;
using DeliverySample.Contracts;
using DeliverySample.Server.Cities;

namespace DeliverySample.Server.Orders;

/// <summary>The order's checks and sums, kept apart from the room so they can be tested alone.</summary>
public static class OrderRules
{
    /// <summary>How many wrong codes a courier may type before the customer gets a new one.</summary>
    public const int MaxTries = 5;

    /// <summary>
    /// How near the courier has to be to pick up or to be at the door, in metres. A phone between tall houses can be
    /// tens of metres off.
    /// </summary>
    public const double NearMetres = 150;

    /// <summary>The longest way a phone may send, in points.</summary>
    public const int MaxRoutePoints = 1000;

    /// <summary>What delivering costs, in euro cents.</summary>
    public const int DeliveryCents = 299;

    private const int MaxNoteLength = 200;
    private const int MaxLineLength = 120;
    private const int MaxDishes = 20;
    private const double MetresPerDegree = 111_320;

    // Streets do not run straight to the door.
    private const double Detour = 1.4;
    private const double CyclingMetresPerSecond = 5;

    /// <summary>The distance between two places in metres, exact enough inside one city.</summary>
    public static double Metres(Spot from, Spot to)
    {
        double north = (to.Lat - from.Lat) * MetresPerDegree;
        double east = (to.Lng - from.Lng) * MetresPerDegree * Math.Cos((from.Lat + to.Lat) * Math.PI / 360);
        return Math.Sqrt((north * north) + (east * east));
    }

    /// <summary>
    /// How long the ride from the shop to the door will take, before a courier's phone has worked out the way.
    /// </summary>
    public static TimeSpan RideEstimate(Spot shop, Spot door, double pace) =>
        TimeSpan.FromSeconds(Metres(shop, door) * Detour / (CyclingMetresPerSecond * pace));

    /// <summary>True for a point in the part of the city the sample delivers in.</summary>
    public static bool IsInCity(GeoPoint? point) =>
        point is not null && point.Lat is >= CityMap.South and <= CityMap.North && point.Lng is >= CityMap.West and <= CityMap.East;

    /// <summary>
    /// The dishes with the names and prices of the shop's menu, or null when there are none, too many, or one the shop
    /// does not sell. The price never comes from the customer.
    /// </summary>
    public static List<OrderedDish>? Price(Shop shop, IReadOnlyList<OrderItem>? items)
    {
        if (items is null || items.Count is 0 or > MaxDishes)
        {
            return null;
        }

        List<OrderedDish> dishes = [];
        foreach (OrderItem item in items)
        {
            Dish? dish = shop.Menu.FirstOrDefault(d => d.Id == item.Dish);
            if (dish is null || item.Count is < 1 or > 9)
            {
                return null;
            }

            dishes.Add(new OrderedDish(dish.Name, item.Count, dish.Cents));
        }

        return dishes;
    }

    /// <summary>Trims a note. Returns null when it is empty, longer than 200 characters or not one line of text.</summary>
    public static string? CleanNote(string? text) => Clean(text, MaxNoteLength);

    /// <summary>Trims an address or a reason. Returns null when it is empty, longer than 120 characters or not one line of text.</summary>
    public static string? CleanLine(string? text) => Clean(text, MaxLineLength);

    /// <summary>Four digits nobody can guess from the ones before.</summary>
    public static string NewCode() => RandomNumberGenerator.GetInt32(10_000).ToString("0000");

    private static string? Clean(string? text, int max)
    {
        string? trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > max)
        {
            return null;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsHighSurrogate(c) && i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c) || char.IsControl(c))
            {
                return null;
            }
        }

        return trimmed;
    }
}
