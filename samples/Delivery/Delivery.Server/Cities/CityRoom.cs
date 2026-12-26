using DeliverySample.Contracts;
using DeliverySample.Server.Orders;
using GrainWire;

namespace DeliverySample.Server.Cities;

/// <summary>
/// The city: who is on duty, where, and which orders are open. It lives in memory only. Every courier's phone tells it
/// the position each second and every order tells it each step, so after a restart it knows them again by itself.
/// </summary>
[RoomType("city")]
[ImplementsContract(typeof(ICityRoom))]
public sealed partial class CityRoom : RoomGrain<CityState>
{
    /// <summary>The command with which an order asks for the nearest free courier. Server code only.</summary>
    public const string Assign = "assign";

    /// <summary>The command with which an order tells how it stands. Server code only.</summary>
    public const string OrderChanged = "order-changed";

    private const string Tick = "tick";

    // The work is shared: every job a courier was offered counts like this many metres more to the shop.
    private const double MetresPerOffer = 150;

    // An order that ends without telling the city (its silo died) would keep its courier busy for ever.
    private static readonly TimeSpan s_forgetAfter = TimeSpan.FromMinutes(30);

    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        // A courier is offered no job until the phone has said where it is.
        bool courier = context.Data.As<JoinCity>()?.Role == CityRoles.Courier;
        return Task.FromResult(JoinResult.Accept(courier ? CityRoles.Courier : CityRoles.Screen));
    }

    [OnMessage("position", Roles = CityRoles.Courier)]
    public void Position(PlayerId player, DutyPosition request)
    {
        if (!OrderRules.IsInCity(request.At))
        {
            Reject("That is not a place in this city.", "invalid-position");
        }

        State.Couriers[player.Value] = Spot.From(request.At);
        Changed();
    }

    /// <summary>
    /// Picks a free courier near the shop, sooner one who had few jobs, and counts them as busy from now on, so that two
    /// orders at the same moment never get the same one. An order that asks again did not hear the answer, or could not
    /// save it: it gets the courier who is kept for it already.
    /// </summary>
    [OnMessage(Assign, From = CommandSenders.Server)]
    public AssignResult AssignCourier(AssignRequest request)
    {
        bool CanTake(string name) => !request.Passed.Contains(name) && FindMember(new PlayerId(name)) is { IsOnline: true };

        State.Orders.TryGetValue(request.Order, out OpenOrder? order);
        if (order?.OfferedTo is string kept && State.Couriers.ContainsKey(kept) && CanTake(kept))
        {
            order.ChangedAt = Now;
            return new AssignResult(kept);
        }

        HashSet<string> busy = [.. State.Orders.Where(o => o.Key != request.Order).Select(o => o.Value.Courier ?? o.Value.OfferedTo).OfType<string>()];
        Spot shop = Spot.From(request.ShopAt);
        string? nearest = null;
        double best = double.MaxValue;
        foreach ((string name, Spot at) in State.Couriers)
        {
            double metres = OrderRules.Metres(at, shop) + (MetresPerOffer * State.Offers.GetValueOrDefault(name));
            if (metres < best && !busy.Contains(name) && CanTake(name))
            {
                nearest = name;
                best = metres;
            }
        }

        if (nearest is not null)
        {
            if (order is null)
            {
                order = new OpenOrder { ShopAt = shop };
                State.Orders[request.Order] = order;
            }

            State.Offers[nearest] = State.Offers.GetValueOrDefault(nearest) + 1;
            order.ChangedAt = Now;
        }

        // An order asks only while it has no courier, so whoever the city still has for it is free again.
        if (order is not null)
        {
            order.Courier = null;
            order.OfferedTo = nearest;
        }

        return new AssignResult(nearest);
    }

    [OnMessage(OrderChanged, From = CommandSenders.Server)]
    public void ChangeOrder(OrderChange change)
    {
        CityOrder request = change.Order;
        if (request.Status is OrderStatus.Delivered or OrderStatus.Cancelled)
        {
            // Told twice when the order's save failed after it: count it once.
            if (State.Orders.Remove(request.Id) && request.Status == OrderStatus.Delivered)
            {
                State.Delivered++;
            }
        }
        else
        {
            State.Orders[request.Id] = new OpenOrder
            {
                Status = request.Status,
                Shop = request.Shop,
                ShopAt = Spot.From(request.ShopAt),
                Door = Spot.From(request.Door),
                Courier = request.Courier,
                OfferedTo = change.OfferedTo,
                ChangedAt = Now,
            };
        }

        Changed();
    }

    protected override Task OnDeadline(string name)
    {
        State.TickSet = false;
        foreach (string old in State.Orders.Where(o => Now - o.Value.ChangedAt > s_forgetAfter).Select(o => o.Key).ToList())
        {
            State.Orders.Remove(old);
        }

        CityView view = View();
        foreach (RoomMember screen in Members)
        {
            if (screen.Role == CityRoles.Screen && screen.IsOnline)
            {
                SendMovedTo(screen.Player, view);
            }
        }

        return Task.CompletedTask;
    }

    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status)
    {
        Changed();
        return Task.CompletedTask;
    }

    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        State.Couriers.Remove(player.Value);
        State.Offers.Remove(player.Value);
        Changed();
        return Task.CompletedTask;
    }

    protected override object GetSnapshot(PlayerId viewer) =>
        FindMember(viewer)?.Role == CityRoles.Screen ? View() : new CityView([], [], State.Delivered);

    private CityView View()
    {
        Dictionary<string, string> jobs = [];
        foreach ((string id, OpenOrder order) in State.Orders)
        {
            if (order.Courier is not null)
            {
                jobs[order.Courier] = id;
            }
        }

        return new CityView(
            [.. State.Couriers.Select(c => new CityCourier(
                c.Key, c.Value.ToPoint(), jobs.GetValueOrDefault(c.Key), FindMember(new PlayerId(c.Key)) is { IsOnline: true }))],
            [.. State.Orders.Where(o => o.Value.Shop is not null).Select(o => new CityOrder(
                o.Key, o.Value.Status, o.Value.Shop!, o.Value.ShopAt.ToPoint(), o.Value.Door.ToPoint(), o.Value.Courier))],
            State.Delivered);
    }

    /// <summary>
    /// Sends the screens one picture a second for everything that moved in it. A picture for each position would be one
    /// message for every courier and screen each second.
    /// </summary>
    private void Changed()
    {
        if (!State.TickSet)
        {
            State.TickSet = true;
            Schedule(Tick, TimeSpan.FromSeconds(1));
        }
    }
}

[GenerateSerializer]
public sealed class CityState
{
    /// <summary>The couriers on duty who have said where they are.</summary>
    [Id(0)] public Dictionary<string, Spot> Couriers { get; set; } = [];

    /// <summary>The orders that are not finished, by id.</summary>
    [Id(1)] public Dictionary<string, OpenOrder> Orders { get; set; } = [];

    [Id(2)] public int Delivered { get; set; }

    /// <summary>True while a picture for the screens is due.</summary>
    [Id(3)] public bool TickSet { get; set; }

    /// <summary>How many jobs each courier on duty was offered.</summary>
    [Id(4)] public Dictionary<string, int> Offers { get; set; } = [];
}

/// <summary>An order as the city knows it.</summary>
[GenerateSerializer]
public sealed class OpenOrder
{
    [Id(0)] public string Status { get; set; } = OrderStatus.Cooking;

    [Id(1)] public string? Shop { get; set; }

    [Id(2)] public Spot ShopAt { get; set; }

    [Id(3)] public Spot Door { get; set; }

    [Id(4)] public string? Courier { get; set; }

    [Id(5)] public string? OfferedTo { get; set; }

    [Id(6)] public DateTimeOffset ChangedAt { get; set; }
}

/// <summary>The body of order-changed: the order, and who was offered it and has not answered yet.</summary>
public sealed record OrderChange(CityOrder Order, string? OfferedTo);

/// <summary>The body of assign.</summary>
public sealed record AssignRequest(string Order, GeoPoint ShopAt, IReadOnlyList<string> Passed);

/// <summary>The outcome of assign: the courier, or null when nobody is free.</summary>
public sealed record AssignResult(string? Courier);
