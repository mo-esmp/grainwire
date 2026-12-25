using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeliverySample.Contracts;
using DeliverySample.Server.Cities;
using GrainWire.Client;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using JoinOptions = GrainWire.Client.JoinOptions;
using Order = DeliverySample.Simulator.OrderRoom;

namespace GrainWire.Tests;

/// <summary>
/// The delivery sample's server, through the .NET client and the tills' HTTP endpoints: who may do what with an order,
/// what it keeps, and what it does by itself. The browser tests in samples/Delivery/Delivery.WebClient/e2e cover the
/// page and the simulated city.
/// </summary>
[Collection(DeliveryServerCollection.Name)]
public sealed class DeliveryServerTests(DeliveryServerFixture server) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly GeoPoint s_shopAt = new(52.37476, 4.90077);
    private static readonly GeoPoint s_door = new(52.3732, 4.88273);
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    private readonly List<GrainWireClient> _clients = [];
    private readonly List<string> _orders = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // An order that is still open would ask the couriers of the next test.
        foreach (string order in _orders)
        {
            await TillAsync(order, "cancel", new { reason = "The test is over." });
        }

        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }
    }

    private async Task<GrainWireClient> ConnectAsync(string name, Action<UserChannel>? user = null)
    {
        GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = server.MqttUrl, Username = name, OnUserChannel = user });
        _clients.Add(client);
        return client;
    }

    private async Task<Order> PlaceAsync(string? shop = "lantern", string dish = "dandan", GeoPoint? door = null, string address = "Rozenstraat 62")
    {
        GrainWireClient client = await ConnectAsync(DeliveryServerFixture.NewName("ada"));
        PlaceOrder order = new(shop!, [new OrderItem(dish, 1)], address, door ?? s_door);
        string id = Guid.NewGuid().ToString("N");
        Order placed = await Order.JoinAsync(client, id, new JoinOptions { Create = true, Options = order }).WaitAsync(Wait);
        _orders.Add(id);
        return placed;
    }

    /// <summary>A courier who is on duty in the city, at the shop unless told otherwise, and hears of jobs.</summary>
    private async Task<Rider> RiderAsync(GeoPoint? at = null)
    {
        string name = DeliveryServerFixture.NewName("ben");
        ConcurrentQueue<JobOffer> offers = [];
        GrainWireClient client = await ConnectAsync(name, user => user.On<JobOffer>(Notices.JobOffered, offers.Enqueue));
        Room<CityView> city = await client.JoinAsync<CityView>(
            CityMap.Room.Type, CityMap.Room.Id, new JoinOptions { Create = true, Data = new JoinCity(CityRoles.Courier) }).WaitAsync(Wait);
        await city.RequestAsync("position", new DutyPosition(at ?? s_shopAt)).WaitAsync(Wait);
        return new Rider(name, client, offers);
    }

    /// <summary>A screen that shows the city.</summary>
    private async Task<CityRoomWatch> WatchCityAsync()
    {
        GrainWireClient watcher = await ConnectAsync(DeliveryServerFixture.NewName("eve"));
        Room<CityView> city = await watcher.JoinAsync<CityView>(CityMap.Room.Type, CityMap.Room.Id, new JoinOptions { Create = true }).WaitAsync(Wait);
        return new CityRoomWatch(city);
    }

    private sealed class CityRoomWatch
    {
        private CityView _view;

        public CityRoomWatch(Room<CityView> city)
        {
            _view = city.View!;
            city.On<CityView>("moved", moved => Volatile.Write(ref _view, moved));
        }

        public CityView View => Volatile.Read(ref _view);

        public Task UntilAsync(Func<CityView, bool> shows, string what) => Polling.Until(() => shows(View), what);
    }

    private sealed record Rider(string Name, GrainWireClient Client, ConcurrentQueue<JobOffer> Offers)
    {
        public async Task<Order> OpenAsync(Order order)
        {
            string id = order.Room.View!.Id;
            await Polling.Until(() => Offers.Any(o => o.Order == id), $"the job for {Name}");
            return await Order.JoinAsync(Client, id).WaitAsync(Wait);
        }

        public async Task<Order> TakeAsync(Order order)
        {
            Order mine = await OpenAsync(order);
            await mine.Take().WaitAsync(Wait);
            return mine;
        }

        /// <summary>Takes the job, gets the food and rides to the door.</summary>
        public async Task<Order> BringAsync(DeliveryServerTests test, Order order)
        {
            Order mine = await TakeAsync(order);
            await mine.Route(new RouteRequest(RouteTargets.Shop, [s_shopAt, s_shopAt], 0, null)).WaitAsync(Wait);
            Assert.Equal(HttpStatusCode.NoContent, await test.TillAsync(order, "ready"));
            await mine.PickUp().WaitAsync(Wait);
            await mine.Route(new RouteRequest(RouteTargets.Customer, [s_door, s_door], 0, null)).WaitAsync(Wait);
            await mine.AtDoor().WaitAsync(Wait);
            return mine;
        }
    }

    private async Task<HttpStatusCode> TillAsync(Order order, string step, object? body = null, string? key = null) =>
        (await TillAsync(order.Room.View!.Id, step, body, key)).Status;

    private async Task<(HttpStatusCode Status, string? Code)> TillAsync(string order, string step, object? body = null, string? key = null)
    {
        using HttpClient http = server.Http();
        using HttpRequestMessage request = new(HttpMethod.Post, $"/api/orders/{order}/{step}") { Content = body is null ? null : JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        using HttpResponseMessage response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return (response.StatusCode, null);
        }

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.GetProperty("code").GetString());
    }

    /// <summary>The shop accepts, and the food takes longer than any test: the test says when it is ready.</summary>
    private async Task AcceptAsync(Order order) => Assert.Equal(HttpStatusCode.NoContent, await TillAsync(order, "accept", new { minutes = 90 }));

    /// <summary>The kept events a member can read, oldest first.</summary>
    private static async Task<List<HistoryEvent>> KeptAsync(Order order) =>
        [.. (await order.Room.GetHistoryAsync(100, int.MaxValue).WaitAsync(Wait)).Events];

    private static async Task<List<string>> StepsAsync(Order order) =>
        [.. (await KeptAsync(order)).Where(e => e.Name == "step").Select(e => e.Data.Deserialize<OrderStep>(s_web)!.Kind)];

    /// <summary>What a member sees now, on a second device: a client that misses nothing gets no new snapshot.</summary>
    private async Task<OrderView> ViewAsync(Order order)
    {
        await using GrainWireClient second = await GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = server.MqttUrl, Username = order.Room.You!.Player });
        return (await Order.JoinAsync(second, order.Room.View!.Id).WaitAsync(Wait)).Room.View!;
    }

    private static async Task<string> RejectedAsync(Func<Task> call) => (await Assert.ThrowsAsync<RejectedException>(() => call().WaitAsync(Wait))).Code;

    [Fact]
    public async Task An_order_goes_from_the_shop_to_the_door_and_keeps_every_step_and_no_position()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        ConcurrentQueue<CourierMoved> moves = [];
        ada.OnMoved(moves.Enqueue);
        await AcceptAsync(ada);
        Order job = await ben.BringAsync(this, ada);
        job.Position(new PositionRequest(s_door, 0));
        await Polling.Until(() => !moves.IsEmpty, "the courier's position");

        Assert.Equal(new HandOverResult(true, 0), await job.HandOver(new HandOverRequest(ada.Room.View!.Code!)).WaitAsync(Wait));
        Assert.Equal(
            [OrderSteps.Placed, OrderSteps.Accepted, OrderSteps.CourierFound, OrderSteps.Ready, OrderSteps.PickedUp, OrderSteps.AtDoor, OrderSteps.Delivered],
            await StepsAsync(ada));
        Assert.All(await KeptAsync(ada), kept => Assert.Equal("step", kept.Name));
        OrderView view = await ViewAsync(ada);
        Assert.Equal(OrderStatus.Delivered, view.Status);
        Assert.Equal(1390 + 299, view.TotalCents);
    }

    [Fact]
    public async Task An_order_the_shop_does_not_answer_is_cancelled_by_its_room()
    {
        Order ada = await PlaceAsync();
        ConcurrentQueue<OrderStep> steps = [];
        ada.OnStep(steps.Enqueue);
        await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.Cancelled), "the order to be cancelled");
        Assert.Equal("The shop did not answer in time.", steps.Last().Text);
        Assert.Equal((HttpStatusCode.Conflict, "wrong-status"), await TillAsync(ada.Room.View!.Id, "accept", new { minutes = 8 }));
    }

    [Fact]
    public async Task An_order_whose_shop_never_says_that_the_food_is_ready_is_cancelled_and_its_courier_is_free_again()
    {
        CityRoomWatch city = await WatchCityAsync();
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        ConcurrentQueue<OrderStep> steps = [];
        ada.OnStep(steps.Enqueue);
        Assert.Equal(HttpStatusCode.NoContent, await TillAsync(ada, "accept", new { minutes = 1 }));
        await ben.TakeAsync(ada);

        await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.Cancelled), "the order to be cancelled");
        Assert.Equal("The shop did not finish the food in time.", steps.Last().Text);
        await city.UntilAsync(view => view.Couriers.Any(c => c.Name == ben.Name && c.Order is null), "the courier to be free");
    }

    [Theory]
    [InlineData("closed-years-ago", "dandan", 52.3732, 4.88273, "Rozenstraat 62")]
    [InlineData("lantern", "pizza", 52.3732, 4.88273, "Rozenstraat 62")]
    [InlineData("lantern", "dandan", 52.3, 4.88273, "Rozenstraat 62")]
    [InlineData("lantern", "dandan", 52.3732, 4.88273, "")]
    public async Task An_order_that_makes_no_sense_is_not_placed(string shop, string dish, double lat, double lng, string address)
    {
        Assert.Equal("create-denied", await RejectedAsync(() => PlaceAsync(shop, dish, new GeoPoint(lat, lng), address)));
    }

    [Fact]
    public async Task A_till_that_sends_a_call_again_with_its_key_is_answered_the_same_and_the_order_does_it_once()
    {
        Order ada = await PlaceAsync();
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.NoContent, await TillAsync(ada, "accept", new { minutes = 8 }, "call-1"));
        }

        Assert.Equal(HttpStatusCode.Conflict, await TillAsync(ada, "accept", new { minutes = 8 }, "call-2"));
        Assert.Equal([OrderSteps.Placed, OrderSteps.Accepted], await StepsAsync(ada));
    }

    [Fact]
    public async Task A_till_hears_what_is_wrong_with_its_call()
    {
        Assert.Equal((HttpStatusCode.NotFound, "room-not-found"), await TillAsync("no-such-order", "ready"));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-order"), await TillAsync("not%20an%20id", "ready"));
        Order ada = await PlaceAsync();
        string id = ada.Room.View!.Id;
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-key"), await TillAsync(id, "ready", key: new string('k', 65)));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-minutes"), await TillAsync(id, "accept", new { minutes = 0 }));
        Assert.Equal((HttpStatusCode.Conflict, "wrong-status"), await TillAsync(id, "ready"));
        Assert.Equal(HttpStatusCode.NoContent, await TillAsync(ada, "cancel", new { reason = "We are out of noodles." }));
        Assert.Equal("We are out of noodles.", (await ViewAsync(ada)).Reason);
    }

    [Fact]
    public async Task A_note_reaches_the_courier_and_the_shop_cannot_read_it()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        Order job = await ben.TakeAsync(ada);
        Order shop = await Order.JoinAsync(await ConnectAsync("shop-lantern"), ada.Room.View!.Id).WaitAsync(Wait);
        ConcurrentQueue<string> heard = [];
        job.OnNoted(note => heard.Enqueue(note.Text));
        shop.OnNoted(note => heard.Enqueue("the shop: " + note.Text));

        await ada.Note(new NoteRequest(" The bell is broken, call me. ")).WaitAsync(Wait);
        // The step after it has reached the shop, so the note would have, too.
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        shop.OnStep(step => ready.TrySetResult());
        await shop.Ready().WaitAsync(Wait);
        await ready.Task.WaitAsync(Wait);
        await Polling.Until(() => !heard.IsEmpty, "the note");
        Assert.Equal(["The bell is broken, call me."], heard);
        Assert.Contains(await KeptAsync(job), kept => kept.Name == "note");
        Assert.DoesNotContain(await KeptAsync(shop), kept => kept.Name == "note");
        Assert.Equal("forbidden", await CodeAsync(() => shop.Note(new NoteRequest("Hello?"))));
    }

    private static async Task<string> CodeAsync(Func<Task> call) => (await Record.ExceptionAsync(() => call().WaitAsync(Wait))) switch
    {
        RejectedException rejected => rejected.Code,
        RoomException room => room.Code,
        Exception error => error.GetType().Name,
        null => "none",
    };

    [Fact]
    public async Task Only_the_customer_sees_the_code_and_gets_a_new_one_after_five_wrong_tries()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        string code = ada.Room.View!.Code!;
        Assert.Matches("^[0-9]{4}$", code);
        ConcurrentQueue<string> codes = [];
        ada.OnCodeChanged(changed => codes.Enqueue(changed.Code));
        await AcceptAsync(ada);
        Order job = await ben.BringAsync(this, ada);
        Assert.Null((await ViewAsync(job)).Code);

        for (int left = 4; left >= 1; left--)
        {
            Assert.Equal(new HandOverResult(false, left), await job.HandOver(new HandOverRequest("none")).WaitAsync(Wait));
        }

        Assert.False((await job.HandOver(new HandOverRequest("none")).WaitAsync(Wait)).Delivered);
        await Polling.Until(() => !codes.IsEmpty, "a new code");
        Assert.Equal(codes.Single(), (await ViewAsync(ada)).Code);
        Assert.True((await job.HandOver(new HandOverRequest(codes.Single())).WaitAsync(Wait)).Delivered);
    }

    [Fact]
    public async Task A_job_that_a_courier_passes_or_does_not_answer_goes_to_the_next_one()
    {
        // The nearest one is asked first.
        Rider near = await RiderAsync();
        Rider middle = await RiderAsync(new GeoPoint(52.3725, 4.8955));
        Rider far = await RiderAsync(new GeoPoint(52.366, 4.889));
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        Order offered = await near.OpenAsync(ada);
        Assert.Empty(middle.Offers);
        await offered.Pass().WaitAsync(Wait);
        await middle.OpenAsync(ada);
        await far.TakeAsync(ada);
        Assert.Equal(far.Name, (await ViewAsync(ada)).Courier);
        Assert.Equal("join-rejected", await CodeAsync(() => Order.JoinAsync(near.Client, ada.Room.View!.Id)));
        Assert.Single(near.Offers);
    }

    [Fact]
    public async Task An_order_that_asks_again_because_it_never_heard_the_answer_gets_the_courier_kept_for_it()
    {
        Rider near = await RiderAsync();
        Rider next = await RiderAsync(new GeoPoint(52.3725, 4.8955));
        string order = Guid.NewGuid().ToString("N");
        async Task<string?> AskAsync(params string[] passed)
        {
            RoomCommandResult result = await server.Rooms.SendAsync(CityMap.Room, CityRoom.Assign, new AssignRequest(order, s_shopAt, passed));
            Assert.Equal(ReplyStatus.Ok, result.Status);
            return result.Data.As<AssignResult>()!.Courier;
        }

        Assert.Equal(near.Name, await AskAsync());
        Assert.Equal(near.Name, await AskAsync());

        // One who passed is not kept for it any longer, and is free for others at once.
        Assert.Equal(next.Name, await AskAsync(near.Name));
        string first = order;
        order = Guid.NewGuid().ToString("N");
        Assert.Equal(near.Name, await AskAsync());

        foreach (string id in new[] { first, order })
        {
            CityOrder over = new(id, OrderStatus.Cancelled, "lantern", s_shopAt, s_door, null);
            await server.Rooms.SendAsync(CityMap.Room, CityRoom.OrderChanged, new OrderChange(over, null));
        }
    }

    [Fact]
    public async Task A_courier_is_free_again_when_the_city_did_not_hear_at_first_that_the_order_is_over()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        await ben.TakeAsync(ada);
        CityRoomWatch city = await WatchCityAsync();
        string id = ada.Room.View!.Id;
        await city.UntilAsync(view => view.Couriers.Any(c => c.Name == ben.Name && c.Order == id), "the courier with the order");

        server.LoseNext(CityRoom.OrderChanged);
        await TillAsync(id, "cancel", new { reason = "The oven broke." });
        await Polling.Until(() => server.HasLost, "the lost command");
        await city.UntilAsync(view => view.Orders.All(o => o.Id != id), "the city without the order");

        Order eve = await PlaceAsync();
        await AcceptAsync(eve);
        await ben.TakeAsync(eve);
    }

    [Fact]
    public async Task A_courier_who_disappears_before_they_have_the_food_loses_the_job_to_another_one()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        await ben.TakeAsync(ada);
        Rider noor = await RiderAsync();
        await ben.Client.DisposeAsync();
        await noor.TakeAsync(ada);
        Assert.Equal(
            [OrderSteps.Placed, OrderSteps.Accepted, OrderSteps.CourierFound, OrderSteps.CourierLost, OrderSteps.CourierFound], await StepsAsync(ada));
    }

    [Fact]
    public async Task A_courier_who_disappears_with_the_food_can_come_back_and_the_order_ends_when_they_do_not()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        ConcurrentQueue<OrderStep> steps = [];
        ada.OnStep(steps.Enqueue);
        Order job = await ben.BringAsync(this, ada);
        await job.Room.LeaveAsync().WaitAsync(Wait);
        job = await Order.JoinAsync(ben.Client, ada.Room.View!.Id).WaitAsync(Wait);
        Assert.Equal("wrong-status", await RejectedAsync(() => job.AtDoor()));

        await ben.Client.DisposeAsync();
        await Polling.Until(() => steps.Any(step => step.Kind == OrderSteps.Cancelled), "the order to end");
        Assert.Equal("The courier did not come back.", steps.Last().Text);
    }

    [Fact]
    public async Task A_courier_has_to_be_where_they_say_they_are()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        Order job = await ben.TakeAsync(ada);
        Assert.Equal(HttpStatusCode.NoContent, await TillAsync(ada, "ready"));
        Assert.Equal("too-far", await RejectedAsync(() => job.PickUp()));
        Assert.Equal("wrong-way", await RejectedAsync(() => job.Route(new RouteRequest(RouteTargets.Customer, [s_shopAt, s_door], 60, null))));
        Assert.Equal("invalid-route", await RejectedAsync(() => job.Route(new RouteRequest(RouteTargets.Shop, [s_shopAt, new GeoPoint(0, 0)], 60, null))));
        await job.Route(new RouteRequest(RouteTargets.Shop, [s_shopAt, s_shopAt], 0, null)).WaitAsync(Wait);
        await job.PickUp().WaitAsync(Wait);
        Assert.Equal("too-far", await RejectedAsync(() => job.AtDoor()));
    }

    [Fact]
    public async Task A_way_with_a_reason_is_a_delay_that_is_kept_and_a_way_without_one_is_not()
    {
        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        Order job = await ben.TakeAsync(ada);
        await job.Route(new RouteRequest(RouteTargets.Shop, [s_door, s_shopAt], 60, null)).WaitAsync(Wait);
        await job.Route(new RouteRequest(RouteTargets.Shop, [s_door, s_shopAt], 90, "Reesluis is closed.")).WaitAsync(Wait);
        List<HistoryEvent> kept = await KeptAsync(ada);
        Assert.Equal(OrderSteps.Delayed, kept[^1].Data.Deserialize<OrderStep>(s_web)!.Kind);
        Assert.Equal("Reesluis is closed.", kept[^1].Data.Deserialize<OrderStep>(s_web)!.Text);
        Assert.Equal(4, kept.Count);
        Assert.Equal(RouteTargets.Shop, (await ViewAsync(ada)).Route!.To);
    }

    [Fact]
    public async Task A_stranger_cannot_open_an_order_and_a_customer_cannot_cancel_once_the_shop_cooks()
    {
        Order ada = await PlaceAsync();
        GrainWireClient eve = await ConnectAsync(DeliveryServerFixture.NewName("eve"));
        Assert.Equal("join-rejected", await CodeAsync(() => Order.JoinAsync(eve, ada.Room.View!.Id)));
        await AcceptAsync(ada);
        Assert.Equal("too-late", await RejectedAsync(() => ada.Cancel(new CancelRequest("Changed my mind."))));
    }

    [Fact]
    public async Task The_city_shows_its_couriers_and_open_orders_and_counts_the_delivered_ones()
    {
        CityRoomWatch city = await WatchCityAsync();
        int before = city.View.Delivered;

        Rider ben = await RiderAsync();
        Order ada = await PlaceAsync();
        await AcceptAsync(ada);
        Order job = await ben.BringAsync(this, ada);
        string id = ada.Room.View!.Id;
        await city.UntilAsync(view => view.Couriers.Any(c => c.Name == ben.Name && c.Order == id), "the courier with the order");
        Assert.Equal(OrderStatus.AtDoor, (await ViewAsync(job)).Status);
        await job.HandOver(new HandOverRequest(ada.Room.View!.Code!)).WaitAsync(Wait);
        await city.UntilAsync(view => view.Orders.All(o => o.Id != id) && view.Delivered == before + 1, "the delivered order");
    }
}
