using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using DeliverySample.Contracts;
using DeliverySample.Server.Orders;
using DeliverySample.Simulator;
using GrainWire.Client;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using JoinOptions = GrainWire.Client.JoinOptions;
using Order = DeliverySample.Simulator.OrderRoom;

namespace GrainWire.Tests;

/// <summary>
/// The delivery sample's simulated shops and couriers when their requests fail: someone waits for the food, so they try
/// again until the order has answered.
/// </summary>
public sealed class DeliverySimulatorTests(DeliverySimulatorTests.PatientServer server) : IClassFixture<DeliverySimulatorTests.PatientServer>
{
    private static readonly GeoPoint s_door = new(52.3732, 4.88273);
    private static readonly SimulatorOptions s_options = new() { Pace = 60 };

    // Its five minutes take half a second, so that a test waits for the tries and not for the food.
    private static readonly SimulatorOptions s_quickKitchen = new() { Pace = 600 };

    private readonly Shop _shop = ShopCatalog.Find("lantern")!;

    private async Task<(GrainWireClient Client, Order Order, ConcurrentQueue<OrderStep> Steps)> PlaceAsync()
    {
        GrainWireClient client = await GrainWireClient.ConnectAsync(
            new GrainWireClientOptions { Url = server.MqttUrl, Username = DeliveryServerFixture.NewName("ada") });
        PlaceOrder order = new(_shop.Id, [new OrderItem("dandan", 1)], "Rozenstraat 62", s_door);
        Order placed = await Order.JoinAsync(client, Guid.NewGuid().ToString("N"), new JoinOptions { Create = true, Options = order });
        ConcurrentQueue<OrderStep> steps = [];
        placed.OnStep(steps.Enqueue);
        return (client, placed, steps);
    }

    private static async Task StopAsync(CancellationTokenSource stop, Task person)
    {
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => person);
    }

    [Fact]
    public async Task A_shop_tells_the_order_that_the_food_is_ready_however_often_its_till_fails()
    {
        // Three answers of each call are lost in three ways, the last one after the order took the step.
        FailingHttp till = new((path, attempt) => !path.StartsWith("/api/orders/", StringComparison.Ordinal) ? Failure.None : attempt switch
        {
            1 => Failure.NoConnection,
            2 => Failure.Unavailable,
            3 => Failure.LostAnswer,
            _ => Failure.None,
        });
        using HttpClient http = new(till) { BaseAddress = server.Address };
        using CancellationTokenSource stop = new();
        Task shop = new SimulatedShop(_shop, new Phone(http, server.MqttUrl), s_quickKitchen, new ShopSwitches()).RunAsync(stop.Token);

        (GrainWireClient client, _, ConcurrentQueue<OrderStep> steps) = await PlaceAsync();
        await using (client)
        {
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.Accepted), "the shop to accept");
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.Ready), "the food to be ready");
            Assert.Single(steps, s => s.Kind == OrderSteps.Accepted);
            await StopAsync(stop, shop);
        }
    }

    [Fact]
    public async Task A_shop_whose_till_is_down_works_on_a_fixed_number_of_orders_and_on_the_rest_afterwards()
    {
        const int Orders = SimulatedShop.Cooks * 2;
        bool isDown = true;
        ConcurrentDictionary<string, bool> tried = [];
        FailingHttp till = new((path, _) =>
        {
            tried[path] = true;
            return Volatile.Read(ref isDown) ? Failure.Unavailable : Failure.None;
        });
        using HttpClient http = new(till) { BaseAddress = server.Address };
        using CancellationTokenSource stop = new();
        Shop oven = ShopCatalog.Find("night-oven")!;

        // Kept, so that the shop also finds the ones that were placed before it opened.
        for (int i = 0; i < Orders; i++)
        {
            await server.Rooms.SendToUserAsync(new PlayerId(oven.Player), Notices.OrderPlaced, new OrderNotice("none-" + i), keep: true);
        }

        Task shop = new SimulatedShop(oven, new Phone(http, server.MqttUrl), s_quickKitchen, new ShopSwitches()).RunAsync(stop.Token);
        await Polling.Until(() => tried.Count >= SimulatedShop.Cooks, "every cook to have an order");

        // Longer than a cook takes to try the first time.
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(SimulatedShop.Cooks, tried.Count);

        Volatile.Write(ref isDown, false);
        await Polling.Until(() => tried.Count == Orders, "the orders that waited");
        await StopAsync(stop, shop);
    }

    [Fact]
    public async Task A_courier_brings_the_food_although_requests_fail_on_the_way()
    {
        // The first way of the ride to the shop and of the one to the door; the ways before are for riding around.
        bool hasJob = false;
        int failed = 0;
        FailingHttp phone = new((_, _) => Volatile.Read(ref hasJob) && Interlocked.Increment(ref failed) is 1 or 3 ? Failure.Unavailable : Failure.None);
        using HttpClient http = new(phone) { BaseAddress = server.Address };
        using CancellationTokenSource stop = new();
        string ben = DeliveryServerFixture.NewName("ben");
        Task courier = new SimulatedCourier(ben, new Phone(http, server.MqttUrl), _shop.At, s_options).RunAsync(stop.Token);

        (GrainWireClient client, Order ada, ConcurrentQueue<OrderStep> steps) = await PlaceAsync();
        await using (client)
        {
            ada.OnStep(step => Volatile.Write(ref hasJob, step.Courier is not null));
            using HttpClient shop = new() { BaseAddress = server.Address };
            string order = "/api/orders/" + ada.Room.View!.Id;
            Assert.Equal(HttpStatusCode.NoContent, (await shop.PostAsync(order + "/accept", JsonContent.Create(new AcceptRequest(90)))).StatusCode);
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.CourierFound), "a courier");
            Assert.Equal(HttpStatusCode.NoContent, (await shop.PostAsync(order + "/ready", null)).StatusCode);
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.PickedUp), "the courier to have the food");
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.AtDoor), "the courier at the door");

            // The customer says the code once.
            await ada.Note(new NoteRequest($"The code is {ada.Room.View!.Code}."));
            await Polling.Until(() => steps.Any(s => s.Kind == OrderSteps.Delivered), "the food to be handed over");
            Assert.DoesNotContain(steps, s => s.Kind == OrderSteps.CourierLost);
            Assert.All(steps.Where(s => s.Courier is not null), s => Assert.Equal(ben, s.Courier));
            Assert.True(failed >= 3, "No request for a way failed.");
            await StopAsync(stop, courier);
        }
    }

    /// <summary>
    /// The delivery sample's server with time enough for the simulated people, who take a second or two for everything.
    /// Its orders fail at the first <c>take</c> and the first <c>hand-over</c>.
    /// </summary>
    public sealed class PatientServer : DeliveryServerFixture
    {
        protected override void Configure(WebApplicationBuilder builder)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Delivery:ShopSeconds"] = "60",
                ["Delivery:OfferSeconds"] = "30",
                ["Delivery:NoCourierSeconds"] = "60",
                ["Delivery:LateSeconds"] = "60",
                ["Delivery:GraceSeconds"] = "30",
            });
            builder.UseOrleans(silo => silo.AddGrainWire(gw => gw.AddCommandFilter<FailsAtFirst>("order")));
        }
    }

    private sealed class FailsAtFirst : IRoomCommandFilter
    {
        private readonly ConcurrentDictionary<string, bool> _failed = new() { ["take"] = false, ["hand-over"] = false };

        public Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next) =>
            _failed.TryUpdate(command.Name, true, false) ? throw new InvalidOperationException("The test lets this command fail.") : next(command);
    }

    private enum Failure
    {
        None,
        NoConnection,
        Unavailable,
        LostAnswer,
    }

    /// <summary>A connection whose requests fail as the test says, by path and attempt.</summary>
    private sealed class FailingHttp(Func<string, int, Failure> fails) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly ConcurrentDictionary<string, int> _attempts = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            switch (fails(path, _attempts.AddOrUpdate(path, 1, (_, n) => n + 1)))
            {
                case Failure.NoConnection:
                    throw new HttpRequestException("The test cut the connection.");
                case Failure.Unavailable:
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                case Failure.LostAnswer:
                    (await base.SendAsync(request, cancellationToken)).Dispose();
                    throw new HttpRequestException("The test lost the answer.");
                default:
                    return await base.SendAsync(request, cancellationToken);
            }
        }
    }
}
