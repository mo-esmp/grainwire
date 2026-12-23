using DeliverySample.Contracts;

namespace DeliverySample.Server.Orders;

/// <summary>The saved state of one order.</summary>
[GenerateSerializer]
public sealed class OrderState
{
    [Id(0)] public string Status { get; set; } = OrderStatus.Placed;

    /// <summary>The shop's id in <see cref="ShopCatalog"/>.</summary>
    [Id(1)] public string Shop { get; set; } = "";

    [Id(2)] public string Customer { get; set; } = "";

    [Id(3)] public string Address { get; set; } = "";

    [Id(4)] public Spot Door { get; set; }

    [Id(5)] public List<OrderedDish> Dishes { get; set; } = [];

    [Id(6)] public DateTimeOffset PlacedAt { get; set; }

    [Id(7)] public DateTimeOffset? AnswerBy { get; set; }

    [Id(8)] public DateTimeOffset? ReadyAt { get; set; }

    [Id(9)] public DateTimeOffset? ArrivesAt { get; set; }

    /// <summary>The courier who took the job.</summary>
    [Id(10)] public string? Courier { get; set; }

    /// <summary>The courier the job is offered to and who has not answered yet.</summary>
    [Id(11)] public string? OfferedTo { get; set; }

    /// <summary>The couriers who passed, did not answer or gave the job back. They are not asked again.</summary>
    [Id(12)] public List<string> Passed { get; set; } = [];

    /// <summary>When the order is cancelled unless a courier has taken it.</summary>
    [Id(13)] public DateTimeOffset? CourierBy { get; set; }

    /// <summary>The newest position of the courier. The ones before it are not kept.</summary>
    [Id(14)] public Spot? CourierAt { get; set; }

    [Id(15)] public string? RouteTo { get; set; }

    [Id(16)] public List<Spot> Route { get; set; } = [];

    /// <summary>What the customer tells the courier at the door.</summary>
    [Id(17)] public string Code { get; set; } = "";

    [Id(18)] public int WrongCodes { get; set; }

    [Id(19)] public string? Reason { get; set; }

    /// <summary>True once the order was delivered or cancelled.</summary>
    public bool IsOver => Status is OrderStatus.Delivered or OrderStatus.Cancelled;
}

/// <summary>A place on the map, as the state holds it.</summary>
[GenerateSerializer]
public readonly record struct Spot([property: Id(0)] double Lat, [property: Id(1)] double Lng)
{
    public static Spot From(GeoPoint point) => new(point.Lat, point.Lng);

    public GeoPoint ToPoint() => new(Lat, Lng);
}

/// <summary>A dish of an order, with the name and price it had when the order was placed.</summary>
[GenerateSerializer]
public sealed record OrderedDish([property: Id(0)] string Name, [property: Id(1)] int Count, [property: Id(2)] int Cents);
