using GrainWire;

namespace DeliverySample.Contracts;

/// <summary>
/// One order, from the moment the customer places it until it is handed over. Its members are the customer, the shop
/// and the courier. The room keeps every step, so a phone that was in a tunnel is told what it missed; it does not keep
/// the courier's positions, since only the newest one matters and that one is in the snapshot.
/// </summary>
[RoomContract("order", View = typeof(OrderView))]
public interface IOrderRoom
{
    /// <summary>The shop takes the order and says how long the food takes.</summary>
    [RoomCommand("accept")]
    Task Accept(AcceptRequest request);

    /// <summary>The shop has the food ready to be picked up.</summary>
    [RoomCommand("ready")]
    Task Ready();

    /// <summary>
    /// Ends the order. The customer can do it until the shop has accepted, the shop until the courier has the food.
    /// </summary>
    [RoomCommand("cancel")]
    Task Cancel(CancelRequest request);

    /// <summary>The courier takes the job that was offered to them.</summary>
    [RoomCommand("take")]
    Task Take();

    /// <summary>The courier does not want the job that was offered to them. It goes to another one.</summary>
    [RoomCommand("pass")]
    Task Pass();

    /// <summary>The way the courier's phone has worked out. Sent again when it changes, with the reason of a delay.</summary>
    [RoomCommand("route")]
    Task Route(RouteRequest request);

    /// <summary>Where the courier is, about once a second. Nobody waits for an answer.</summary>
    [RoomCommand("position")]
    void Position(PositionRequest request);

    /// <summary>The courier has the food. They have to be at the shop.</summary>
    [RoomCommand("pick-up")]
    Task PickUp();

    /// <summary>The courier is at the customer's door.</summary>
    [RoomCommand("at-door")]
    Task AtDoor();

    /// <summary>The courier types in the code the customer told them. The right one ends the order.</summary>
    [RoomCommand("hand-over")]
    Task<HandOverResult> HandOver(HandOverRequest request);

    /// <summary>A note from the customer to the courier or back. Nobody else gets it, the shop included.</summary>
    [RoomCommand("note")]
    Task Note(NoteRequest request);

    /// <summary>Something happened to the order. Kept: it reaches a phone that was away when it comes back.</summary>
    [RoomEvent("step")]
    void Step(OrderStep data);

    /// <summary>A note between the customer and the courier. Kept for the two of them alone.</summary>
    [RoomEvent("note")]
    void Noted(OrderNote data);

    /// <summary>The courier moved. Not kept: a phone that was away needs only the newest position, from the snapshot.</summary>
    [RoomEvent("position")]
    void Moved(CourierMoved data);

    /// <summary>The courier has a new way to go. Not kept: the current one is in the snapshot.</summary>
    [RoomEvent("route")]
    void Routed(CourierRoute data);

    /// <summary>The customer's code was changed after too many wrong tries. Only the customer gets it.</summary>
    [RoomEvent("code")]
    void CodeChanged(CodeChanged data);
}

/// <summary>A place on the map, in degrees.</summary>
/// <param name="Lat">The latitude.</param>
/// <param name="Lng">The longitude.</param>
public sealed record GeoPoint(double Lat, double Lng);

/// <summary>What the customer chose. The room is created with it.</summary>
/// <param name="Shop">The id of the shop.</param>
/// <param name="Items">The dishes, at least one.</param>
/// <param name="Address">The customer's address, as they would write it.</param>
/// <param name="Door">Where the address is on the map.</param>
public sealed record PlaceOrder(string Shop, IReadOnlyList<OrderItem> Items, string Address, GeoPoint Door);

/// <summary>One line of an order.</summary>
/// <param name="Dish">The id of the dish on the shop's menu.</param>
/// <param name="Count">How many, 1 to 9.</param>
public sealed record OrderItem(string Dish, int Count);

/// <summary>The body of accept.</summary>
/// <param name="Minutes">How long the food takes, 1 to 90 minutes.</param>
public sealed record AcceptRequest(int Minutes);

/// <summary>The body of cancel.</summary>
/// <param name="Reason">Why, up to 120 characters on one line. Null for none.</param>
public sealed record CancelRequest(string? Reason);

/// <summary>The body of route.</summary>
/// <param name="To">Where it leads: "shop" or "customer".</param>
/// <param name="Line">The way, from where the courier is to where it leads.</param>
/// <param name="Seconds">How long the phone expects it to take.</param>
/// <param name="Delay">Why it takes longer than the way before it, such as a closed bridge. Null when it does not.</param>
public sealed record RouteRequest(string To, IReadOnlyList<GeoPoint> Line, double Seconds, string? Delay);

/// <summary>The body of position.</summary>
/// <param name="At">Where the courier is.</param>
/// <param name="Seconds">How long the rest of the way takes, as the phone expects it.</param>
public sealed record PositionRequest(GeoPoint At, double Seconds);

/// <summary>The body of hand-over.</summary>
/// <param name="Code">The four digits the customer told the courier.</param>
public sealed record HandOverRequest(string Code);

/// <summary>The outcome of hand-over.</summary>
/// <param name="Delivered">True when the code was right.</param>
/// <param name="TriesLeft">How many tries are left before the customer gets a new code.</param>
public sealed record HandOverResult(bool Delivered, int TriesLeft);

/// <summary>The body of note.</summary>
/// <param name="Text">The note, 1 to 200 characters once trimmed.</param>
public sealed record NoteRequest(string Text);

/// <summary>What a member sees of an order.</summary>
/// <param name="Id">The order's id, the room id.</param>
/// <param name="Status">Where the order stands: one of <see cref="OrderStatus"/>.</param>
/// <param name="Shop">The shop's id.</param>
/// <param name="ShopName">The shop's name.</param>
/// <param name="ShopAt">Where the shop is.</param>
/// <param name="Customer">The customer's name.</param>
/// <param name="Address">The customer's address.</param>
/// <param name="Door">Where the address is on the map.</param>
/// <param name="Lines">What was ordered.</param>
/// <param name="TotalCents">What it costs, in euro cents.</param>
/// <param name="PlacedAt">When the order was placed.</param>
/// <param name="AnswerBy">When the order is cancelled unless the shop has accepted it, while it is placed.</param>
/// <param name="ReadyAt">When the shop expects the food to be ready, once it has accepted.</param>
/// <param name="ArrivesAt">When the food is expected at the door, once the shop has accepted.</param>
/// <param name="Courier">The courier's name, or null while nobody has the job.</param>
/// <param name="CourierAt">Where the courier is, or null.</param>
/// <param name="Route">The way the courier is on, or null.</param>
/// <param name="Code">The code to tell the courier at the door. Only the customer's own view has it.</param>
/// <param name="Reason">Why the order was cancelled, or null.</param>
/// <param name="Pace">How many times faster than a real one the sample's city runs.</param>
/// <param name="Now">The server's time, to count down from.</param>
public sealed record OrderView(
    string Id, string Status, string Shop, string ShopName, GeoPoint ShopAt, string Customer, string Address, GeoPoint Door,
    IReadOnlyList<OrderLine> Lines, int TotalCents, DateTimeOffset PlacedAt, DateTimeOffset? AnswerBy, DateTimeOffset? ReadyAt,
    DateTimeOffset? ArrivesAt, string? Courier, GeoPoint? CourierAt, CourierRoute? Route, string? Code, string? Reason,
    double Pace, DateTimeOffset Now);

/// <summary>One line of an order, with its name and price as they were when it was placed.</summary>
/// <param name="Name">The dish's name.</param>
/// <param name="Count">How many.</param>
/// <param name="Cents">The price of one, in euro cents.</param>
public sealed record OrderLine(string Name, int Count, int Cents);

/// <summary>One step of an order.</summary>
/// <param name="Kind">What happened: one of <see cref="OrderSteps"/>.</param>
/// <param name="Status">Where the order stands after it: one of <see cref="OrderStatus"/>.</param>
/// <param name="At">When it happened.</param>
/// <param name="Courier">The courier after it, or null.</param>
/// <param name="ReadyAt">When the food is expected to be ready, or null.</param>
/// <param name="ArrivesAt">When the food is expected at the door, or null.</param>
/// <param name="Text">What a delay or a cancelled order says about itself, or null.</param>
public sealed record OrderStep(
    string Kind, string Status, DateTimeOffset At, string? Courier, DateTimeOffset? ReadyAt, DateTimeOffset? ArrivesAt, string? Text);

/// <summary>A note between the customer and the courier.</summary>
/// <param name="From">Who wrote it.</param>
/// <param name="Text">The note.</param>
/// <param name="At">When the room accepted it.</param>
public sealed record OrderNote(string From, string Text, DateTimeOffset At);

/// <summary>The data of position.</summary>
/// <param name="At">Where the courier is.</param>
/// <param name="ArrivesAt">When the food is expected at the door.</param>
public sealed record CourierMoved(GeoPoint At, DateTimeOffset? ArrivesAt);

/// <summary>The way a courier is on.</summary>
/// <param name="To">Where it leads: "shop" or "customer".</param>
/// <param name="Line">The way.</param>
/// <param name="ArrivesAt">When the food is expected at the door.</param>
public sealed record CourierRoute(string To, IReadOnlyList<GeoPoint> Line, DateTimeOffset? ArrivesAt);

/// <summary>The data of code.</summary>
/// <param name="Code">The new code.</param>
public sealed record CodeChanged(string Code);

/// <summary>Where an order stands.</summary>
public static class OrderStatus
{
    public const string Placed = "placed";
    public const string Cooking = "cooking";
    public const string Ready = "ready";
    public const string OnTheWay = "on-the-way";
    public const string AtDoor = "at-door";
    public const string Delivered = "delivered";
    public const string Cancelled = "cancelled";
}

/// <summary>What can happen to an order.</summary>
public static class OrderSteps
{
    public const string Placed = "placed";
    public const string Accepted = "accepted";
    public const string CourierFound = "courier-found";
    public const string CourierLost = "courier-lost";
    public const string Ready = "ready";
    public const string PickedUp = "picked-up";
    public const string Delayed = "delayed";
    public const string AtDoor = "at-door";
    public const string Delivered = "delivered";
    public const string Cancelled = "cancelled";
}

/// <summary>Where a courier's way leads.</summary>
public static class RouteTargets
{
    public const string Shop = "shop";
    public const string Customer = "customer";
}
