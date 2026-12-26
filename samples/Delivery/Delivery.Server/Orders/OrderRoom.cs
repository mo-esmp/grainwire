using DeliverySample.Contracts;
using DeliverySample.Server.Cities;
using DeliverySample.Server.Streets;
using GrainWire;
using GrainWire.Protocol;
using Microsoft.Extensions.Options;

namespace DeliverySample.Server.Orders;

/// <summary>
/// One order. Its commands and events are declared in <see cref="IOrderRoom"/> (Delivery.Contracts): the build checks
/// the handlers against it, and writes the <c>Broadcast…</c> and <c>Send…To</c> methods that send its events.
/// </summary>
/// <remarks>
/// What the order tells others (the shop, a courier, the city) goes out from a deadline that is due at once, and not
/// from the command itself. A command may still be undone when it cannot be saved; a deadline runs only after the change
/// it belongs to was saved, and is tried again until it succeeds.
/// </remarks>
[RoomType("order")]
[ImplementsContract(typeof(IOrderRoom))]
public sealed partial class OrderRoom(IRoomCommands rooms, StreetMap streets, IOptions<DeliveryOptions> options) : RoomGrain<OrderState>
{
    private const string CustomerRole = "customer";
    private const string ShopRole = "shop";
    private const string CourierRole = "courier";

    private const string TellShop = "tell-shop";
    private const string TellCity = "tell-city";
    private const string ShopSilent = "shop-silent";
    private const string FoodLate = "food-late";
    private const string FindCourier = "find-courier";
    private const string OfferOver = "offer-over";
    private const string NobodyHome = "nobody-home";
    private const string CourierGone = "courier-gone";
    private const string Close = "close";

    // The order's other commands wait meanwhile.
    private static readonly TimeSpan s_cityAnswersIn = TimeSpan.FromSeconds(5);

    private readonly DeliveryOptions _options = options.Value;

    private Shop Shop => ShopCatalog.Find(State.Shop) ?? throw new InvalidOperationException($"The shop '{State.Shop}' is not in the catalog.");

    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        PlaceOrder? order = context.Options.As<PlaceOrder>();
        Shop? shop = order is null ? null : ShopCatalog.Find(order.Shop);
        if (order is null || shop is null)
        {
            return Task.FromResult(CreateResult.Deny("There is no such shop."));
        }

        if (OrderRules.Price(shop, order.Items) is not List<OrderedDish> dishes)
        {
            return Task.FromResult(CreateResult.Deny("Choose 1 to 20 dishes from the menu, each 1 to 9 times."));
        }

        if (OrderRules.CleanLine(order.Address) is not string address || !OrderRules.IsInCity(order.Door))
        {
            return Task.FromResult(CreateResult.Deny("The address is not in the part of the city we deliver in."));
        }

        // The courier has to come near enough to be at the door.
        if (!streets.HasStreetNear(order.Door, OrderRules.NearMetres))
        {
            return Task.FromResult(CreateResult.Deny("No street leads to that address."));
        }

        State.Shop = shop.Id;
        State.Customer = context.Creator.Value;
        State.Address = address;
        State.Door = Spot.From(order.Door);
        State.Dishes = dishes;
        State.Code = OrderRules.NewCode();
        State.PlacedAt = Now;
        State.AnswerBy = Now + TimeSpan.FromSeconds(_options.ShopSeconds);
        Schedule(ShopSilent, State.AnswerBy.Value);
        Schedule(TellShop, TimeSpan.Zero);
        Tell(OrderSteps.Placed);
        return Task.FromResult(CreateResult.Allow());
    }

    /// <summary>
    /// The room knows who belongs to it, so nobody can join as someone else, and a member who was removed gets their
    /// role back.
    /// </summary>
    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        string player = context.Player.Value;
        return Task.FromResult(
            player == State.Customer ? JoinResult.Accept(CustomerRole)
            : player == Shop.Player ? JoinResult.Accept(ShopRole)
            : player == State.Courier || player == State.OfferedTo ? JoinResult.Accept(CourierRole)
            : JoinResult.Reject("This order is not yours."));
    }

    // The shop. Its screen sends these as a member, and its till over HTTP (see TillEndpoints), which comes from the server.

    [OnMessage("accept", Roles = ShopRole, From = CommandSenders.Any)]
    public void Accept(AcceptRequest request)
    {
        Require(OrderStatus.Placed);
        if (request.Minutes is < 1 or > 90)
        {
            Reject("The food takes 1 to 90 minutes.", "invalid-minutes");
        }

        State.Status = OrderStatus.Cooking;
        State.AnswerBy = null;
        State.ReadyAt = Now + (TimeSpan.FromMinutes(request.Minutes) / _options.Pace);
        State.ArrivesAt = State.ReadyAt + RideEstimate();
        CancelSchedule(ShopSilent);
        Schedule(FoodLate, State.ReadyAt.Value + TimeSpan.FromSeconds(_options.LateSeconds));
        Tell(OrderSteps.Accepted);
        LookForCourier();
    }

    [OnMessage("ready", Roles = ShopRole, From = CommandSenders.Any)]
    public void Ready()
    {
        Require(OrderStatus.Cooking);
        State.Status = OrderStatus.Ready;
        State.ReadyAt = Now;
        CancelSchedule(FoodLate);
        Tell(OrderSteps.Ready);
    }

    [OnMessage("cancel", Roles = CustomerRole + "," + ShopRole, From = CommandSenders.Any)]
    public void Cancel(PlayerId player, CancelRequest request)
    {
        bool byCustomer = player.Value == State.Customer;
        bool allowed = byCustomer
            ? State.Status == OrderStatus.Placed
            : State.Status is OrderStatus.Placed or OrderStatus.Cooking or OrderStatus.Ready;
        if (!allowed)
        {
            Reject(byCustomer ? "The shop is already cooking." : "The courier has the food already.", "too-late");
        }

        End(OrderStatus.Cancelled, OrderRules.CleanLine(request.Reason) ?? (byCustomer ? "Cancelled by the customer." : "Cancelled by the shop."));
    }

    // The courier.

    [OnMessage("take", Roles = CourierRole)]
    public void Take(PlayerId player)
    {
        RequireOffer(player);
        State.Courier = player.Value;
        State.OfferedTo = null;
        State.CourierBy = null;
        CancelSchedule(OfferOver);
        Tell(OrderSteps.CourierFound);
    }

    [OnMessage("pass", Roles = CourierRole)]
    public void Pass(PlayerId player)
    {
        RequireOffer(player);
        RemoveMember(player);
        OfferElsewhere();
    }

    [OnMessage("route", Roles = CourierRole)]
    public void Route(PlayerId player, RouteRequest request)
    {
        RequireCourier(player);
        string expected = HasFood ? RouteTargets.Customer : RouteTargets.Shop;
        if (request.To != expected)
        {
            Reject($"The way has to lead to the {expected} now.", "wrong-way");
        }

        if (request.Line is null || request.Line.Count is < 2 or > OrderRules.MaxRoutePoints || !request.Line.All(OrderRules.IsInCity) || !IsRide(request.Seconds))
        {
            Reject("That is no way through this city.", "invalid-route");
        }

        string? delay = null;
        if (request.Delay is not null)
        {
            delay = OrderRules.CleanLine(request.Delay);
            if (delay is null)
            {
                Reject("The reason of a delay is 1 to 120 characters on one line.", "invalid-text");
            }
        }

        State.RouteTo = request.To;
        State.Route = [.. request.Line.Select(Spot.From)];
        State.CourierAt = State.Route[0];
        State.ArrivesAt = Arrival(request.Seconds);
        BroadcastRouted(RouteView()!);
        if (delay is not null)
        {
            Tell(OrderSteps.Delayed, delay);
        }
    }

    /// <summary>
    /// The room holds only the newest position and does not keep the event, so an hour of riding takes no more storage
    /// than a second of it. The room is saved after it all the same, as after every command.
    /// </summary>
    [OnMessage("position", Roles = CourierRole)]
    public void Position(PlayerId player, PositionRequest request)
    {
        RequireCourier(player);
        if (!OrderRules.IsInCity(request.At) || !IsRide(request.Seconds))
        {
            Reject("That is not a place in this city.", "invalid-position");
        }

        State.CourierAt = Spot.From(request.At);
        State.ArrivesAt = State.Status == OrderStatus.AtDoor ? State.ArrivesAt : Arrival(request.Seconds);
        BroadcastMoved(new CourierMoved(request.At, State.ArrivesAt), except: player);
    }

    [OnMessage("pick-up", Roles = CourierRole)]
    public void PickUp(PlayerId player)
    {
        RequireCourier(player);
        Require(OrderStatus.Ready);
        RequireNear(Spot.From(Shop.At), "the shop");
        State.Status = OrderStatus.OnTheWay;
        State.RouteTo = null;
        State.Route = [];
        State.ArrivesAt = Now + RideEstimate();
        Tell(OrderSteps.PickedUp);
    }

    [OnMessage("at-door", Roles = CourierRole)]
    public void AtDoor(PlayerId player)
    {
        RequireCourier(player);
        Require(OrderStatus.OnTheWay);
        RequireNear(State.Door, "the door");
        State.Status = OrderStatus.AtDoor;
        State.ArrivesAt = Now;
        Schedule(NobodyHome, TimeSpan.FromSeconds(_options.DoorSeconds));
        Tell(OrderSteps.AtDoor);
    }

    /// <summary>
    /// A wrong code is an answer and not a rejection: a rejected command is undone, and the count of wrong tries with it.
    /// </summary>
    [OnMessage("hand-over", Roles = CourierRole)]
    public HandOverResult HandOver(PlayerId player, HandOverRequest request)
    {
        RequireCourier(player);
        Require(OrderStatus.AtDoor);
        if (request.Code == State.Code)
        {
            End(OrderStatus.Delivered, null);
            return new HandOverResult(true, 0);
        }

        State.WrongCodes++;
        if (State.WrongCodes == OrderRules.MaxTries)
        {
            State.WrongCodes = 0;
            State.Code = OrderRules.NewCode();
            SendCodeChangedTo(new PlayerId(State.Customer), new CodeChanged(State.Code));
        }

        return new HandOverResult(false, OrderRules.MaxTries - State.WrongCodes);
    }

    // The customer and the courier.

    /// <summary>
    /// Kept for two members, one private event each: it waits for a courier who is in a tunnel, and the shop can read it
    /// neither live nor in the room's history.
    /// </summary>
    [OnMessage("note", Roles = CustomerRole + "," + CourierRole)]
    public void Note(PlayerId player, NoteRequest request)
    {
        if (State.IsOver)
        {
            Reject("The order is over.", "too-late");
        }

        if (State.Courier is null)
        {
            Reject("There is no courier yet.", "no-courier");
        }

        // The other member with the role: a courier who was only offered the job.
        if (player.Value != State.Customer)
        {
            RequireCourier(player);
        }

        if (OrderRules.CleanNote(request.Text) is not string text)
        {
            Reject("A note is 1 to 200 characters on one line.", "invalid-text");
            return;
        }

        OrderNote note = new(player.Value, text, Now);
        SendNotedTo(new PlayerId(State.Customer), note, keep: true);
        SendNotedTo(new PlayerId(State.Courier), note, keep: true);
    }

    protected override async Task OnDeadline(string name)
    {
        switch (name)
        {
            case TellShop:
                // Kept, so a shop whose screen is off finds the order when it comes back.
                await rooms.SendToUserAsync(new PlayerId(Shop.Player), Notices.OrderPlaced, new OrderNotice(RoomId), keep: true);
                break;

            case TellCity:
                await TellCityAsync();
                break;

            case ShopSilent when State.Status == OrderStatus.Placed:
                End(OrderStatus.Cancelled, "The shop did not answer in time.");
                break;

            case FoodLate when State.Status == OrderStatus.Cooking:
                End(OrderStatus.Cancelled, "The shop did not finish the food in time.");
                break;

            case NobodyHome when State.Status == OrderStatus.AtDoor:
                End(OrderStatus.Cancelled, "Nobody opened the door.");
                break;

            case CourierGone when HasFood && FindMember(new PlayerId(State.Courier!)) is null:
                End(OrderStatus.Cancelled, "The courier did not come back.");
                break;

            case FindCourier when IsWithoutCourier:
                await OfferAsync();
                break;

            case OfferOver when State.OfferedTo is string courier:
                if (FindMember(new PlayerId(courier)) is not null)
                {
                    RemoveMember(new PlayerId(courier));
                }

                OfferElsewhere();
                break;

            case Close:
                CloseRoom("The order is over.");
                break;
        }
    }

    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        // A courier whose phone stays silent before they have the food: the job goes to another one. With the food, the
        // order waits for them, and they are let in again when their phone is back.
        if (player.Value == State.Courier && HasFood)
        {
            Schedule(CourierGone, TimeSpan.FromSeconds(_options.NoCourierSeconds));
        }
        else if (player.Value == State.Courier && !State.IsOver)
        {
            State.Courier = null;
            State.CourierAt = null;
            State.RouteTo = null;
            State.Route = [];
            State.Passed.Add(player.Value);
            Tell(OrderSteps.CourierLost);
            LookForCourier();
        }
        else if (player.Value == State.OfferedTo)
        {
            OfferElsewhere();
        }

        return Task.CompletedTask;
    }

    /// <summary>The code at the door is in the customer's own view and in no other.</summary>
    protected override object GetSnapshot(PlayerId viewer) => new OrderView(
        RoomId, State.Status, State.Shop, Shop.Name, Shop.At, State.Customer, State.Address, State.Door.ToPoint(),
        [.. State.Dishes.Select(d => new OrderLine(d.Name, d.Count, d.Cents))],
        State.Dishes.Sum(d => d.Count * d.Cents) + OrderRules.DeliveryCents,
        State.PlacedAt, State.AnswerBy, State.ReadyAt, State.ArrivesAt, State.Courier, State.CourierAt?.ToPoint(), RouteView(),
        viewer.Value == State.Customer ? State.Code : null, State.Reason, _options.Pace, Now);

    private bool HasFood => State.Status is OrderStatus.OnTheWay or OrderStatus.AtDoor;

    private bool IsWithoutCourier => State.Courier is null && State.OfferedTo is null && State.Status is OrderStatus.Cooking or OrderStatus.Ready;

    private CourierRoute? RouteView() =>
        State.RouteTo is null ? null : new CourierRoute(State.RouteTo, [.. State.Route.Select(s => s.ToPoint())], State.ArrivesAt);

    private TimeSpan RideEstimate() => OrderRules.RideEstimate(Spot.From(Shop.At), State.Door, _options.Pace);

    /// <summary>
    /// When the food is at the door, from what the courier's phone says is left of the way. On the way to the shop the
    /// ride from there comes on top, and starts no earlier than the food is ready. The phone sends how long and not until
    /// when, so its clock does not matter.
    /// </summary>
    private DateTimeOffset Arrival(double seconds)
    {
        DateTimeOffset there = Now + TimeSpan.FromSeconds(seconds);
        if (HasFood)
        {
            return there;
        }

        DateTimeOffset ready = State.ReadyAt ?? there;
        return (ready > there ? ready : there) + RideEstimate();
    }

    private static bool IsRide(double seconds) => seconds is >= 0 and <= 7200;

    /// <summary>Tells everyone what happened, keeps it for whoever is away, and lets the city know.</summary>
    private void Tell(string kind, string? text = null)
    {
        BroadcastStep(new OrderStep(kind, State.Status, Now, State.Courier, State.ReadyAt, State.ArrivesAt, text), keep: true);
        Schedule(TellCity, TimeSpan.Zero);
    }

    /// <summary>
    /// Tells the city how the order stands and waits until it has heard: it keeps the courier busy until it knows that
    /// the order is over. When this throws, the deadline is tried again, with how the order stands by then. The city never
    /// asks an order back and waits, so the two cannot wait for each other.
    /// </summary>
    private async Task TellCityAsync()
    {
        OrderChange change = new(new CityOrder(RoomId, State.Status, State.Shop, Shop.At, State.Door.ToPoint(), State.Courier), State.OfferedTo);
        using CancellationTokenSource slow = new(s_cityAnswersIn);
        RoomCommandResult result = await rooms.SendAsync(CityMap.Room, CityRoom.OrderChanged, change, cancellationToken: slow.Token);

        // A city that is not there, because nobody is in it, keeps no courier.
        if (result.Status != ReplyStatus.Ok && result.Code != "room-not-found")
        {
            throw new InvalidOperationException($"The city did not take the order's news: {result.Code}.");
        }
    }

    private void LookForCourier()
    {
        State.CourierBy ??= Now + TimeSpan.FromSeconds(_options.NoCourierSeconds);
        Schedule(FindCourier, TimeSpan.Zero);
    }

    /// <summary>
    /// Asks the city for the nearest free courier and offers them the job on their own channel. The city never asks an
    /// order back and waits, so the two cannot wait for each other.
    /// </summary>
    private async Task OfferAsync()
    {
        if (Now >= State.CourierBy)
        {
            End(OrderStatus.Cancelled, "No courier was free.");
            return;
        }

        RoomCommandResult result = await rooms.SendAsync(CityMap.Room, CityRoom.Assign, new AssignRequest(RoomId, Shop.At, State.Passed));
        string? courier = result.Status == ReplyStatus.Ok ? result.Data.As<AssignResult>()?.Courier : null;
        if (courier is null)
        {
            Schedule(FindCourier, TimeSpan.FromSeconds(_options.RetrySeconds));
            return;
        }

        DateTimeOffset until = Now + TimeSpan.FromSeconds(_options.OfferSeconds);
        State.OfferedTo = courier;
        Schedule(OfferOver, until);
        JobOffer offer = new(RoomId, Shop.Name, Shop.At, State.Door.ToPoint(), until);
        await rooms.SendToUserAsync(new PlayerId(courier), Notices.JobOffered, offer);
    }

    private void OfferElsewhere()
    {
        State.Passed.Add(State.OfferedTo!);
        State.OfferedTo = null;
        CancelSchedule(OfferOver);
        Schedule(TellCity, TimeSpan.Zero);
        LookForCourier();
    }

    private void End(string status, string? reason)
    {
        State.Status = status;
        State.Reason = reason;
        State.AnswerBy = null;
        State.OfferedTo = null;
        State.RouteTo = null;
        State.Route = [];
        CancelSchedule(ShopSilent);
        CancelSchedule(FoodLate);
        CancelSchedule(FindCourier);
        CancelSchedule(OfferOver);
        CancelSchedule(NobodyHome);
        CancelSchedule(CourierGone);
        Tell(status == OrderStatus.Delivered ? OrderSteps.Delivered : OrderSteps.Cancelled, reason);
        Schedule(Close, TimeSpan.FromMinutes(_options.KeepMinutes));
    }

    private void Require(string status)
    {
        if (State.Status != status)
        {
            Reject($"The order is {State.Status}, not {status}.", "wrong-status");
        }
    }

    private void RequireOffer(PlayerId player)
    {
        if (State.OfferedTo != player.Value)
        {
            Reject("This job is not offered to you any more.", "offer-over");
        }
    }

    private void RequireCourier(PlayerId player)
    {
        if (State.Courier != player.Value || State.IsOver)
        {
            Reject("You are not riding for this order.", "not-your-job");
        }
    }

    private void RequireNear(Spot place, string name)
    {
        if (State.CourierAt is not Spot at || OrderRules.Metres(at, place) > OrderRules.NearMetres)
        {
            Reject($"You are not at {name} yet.", "too-far");
        }
    }
}
