namespace DeliverySample.Server;

/// <summary>The sample's settings, from the section <c>Delivery</c>.</summary>
public sealed class DeliveryOptions
{
    /// <summary>
    /// How many times faster than a real one this city runs: a bicycle rides and a kitchen cooks that much faster, so
    /// that an order takes two or three minutes to watch and not half an hour. A real city runs at 1.
    /// </summary>
    public double Pace { get; set; } = 6;

    /// <summary>How long a shop has to accept an order before the room cancels it, in seconds.</summary>
    public double ShopSeconds { get; set; } = 60;

    /// <summary>
    /// How long after the promised time the food may be late before the room cancels the order, in seconds. A shop that
    /// accepted and is gone would otherwise keep the courier at its door for ever.
    /// </summary>
    public double LateSeconds { get; set; } = 300;

    /// <summary>How long a courier has to take a job before it goes to another one, in seconds.</summary>
    public double OfferSeconds { get; set; } = 30;

    /// <summary>How long the room waits before it asks again when no courier is free, in seconds.</summary>
    public double RetrySeconds { get; set; } = 3;

    /// <summary>
    /// How long an order may go without a courier before the room cancels it, in seconds. Also how long it waits for one
    /// who has the food and whose phone is gone.
    /// </summary>
    public double NoCourierSeconds { get; set; } = 300;

    /// <summary>How long a courier waits at the door before the room cancels the order, in seconds.</summary>
    public double DoorSeconds { get; set; } = 300;

    /// <summary>How long a finished order stays open to be looked at, in minutes.</summary>
    public double KeepMinutes { get; set; } = 60;

    /// <summary>How long a member may have no connection before they are removed from an order, in seconds.</summary>
    public double GraceSeconds { get; set; } = 30;

    /// <summary>Runs the simulated couriers, shops and customers. Off by default outside Development.</summary>
    public bool? Simulate { get; set; }

    /// <summary>How many simulated couriers are on duty.</summary>
    public int Couriers { get; set; } = 9;

    /// <summary>How many simulated customers keep the city busy.</summary>
    public int Customers { get; set; } = 7;
}
