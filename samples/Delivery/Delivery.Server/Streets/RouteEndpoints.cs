using System.Globalization;
using DeliverySample.Contracts;
using DeliverySample.Server.Orders;
using Microsoft.Extensions.Options;

namespace DeliverySample.Server.Streets;

/// <summary>What the couriers' phones and the page ask over HTTP: the shops, the way through the streets, and where a courier can come.</summary>
public static class RouteEndpoints
{
    /// <summary>
    /// Maps <c>GET /api/shops</c>, <c>GET /api/route?from=lat,lng&amp;to=lat,lng</c>, where <c>closed=lat,lng</c> names a
    /// bridge that cannot be crossed, and <c>GET /api/door?at=lat,lng</c>, the nearest place to deliver to.
    /// </summary>
    public static IEndpointRouteBuilder MapStreets(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/shops", () => ShopCatalog.All);
        app.MapGet("/api/route", Route);
        app.MapGet("/api/door", Door);
        return app;
    }

    private static IResult Route(string? from, string? to, string? closed, StreetMap map, IOptions<DeliveryOptions> options)
    {
        if (Parse(from) is not GeoPoint start || Parse(to) is not GeoPoint end || (closed is not null && Parse(closed) is null))
        {
            return NoPlace("from, to and closed are each");
        }

        StreetRoute? route = map.Find(start, end, options.Value.Pace, Parse(closed));
        return route is null
            ? Results.Problem(detail: "There is no way between these places.", statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(route);
    }

    private static IResult Door(string? at, StreetMap map) =>
        Parse(at) is GeoPoint place ? Results.Ok(map.DoorNear(place)) : NoPlace("at is");

    private static IResult NoPlace(string what) =>
        Results.Problem(detail: what + " a latitude and a longitude on the map, such as 52.37,4.9.", statusCode: StatusCodes.Status400BadRequest);

    private static GeoPoint? Parse(string? text)
    {
        string[] parts = text?.Split(',') ?? [];
        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lng)
            && OrderRules.IsInCity(new GeoPoint(lat, lng))
                ? new GeoPoint(lat, lng)
                : null;
    }
}
