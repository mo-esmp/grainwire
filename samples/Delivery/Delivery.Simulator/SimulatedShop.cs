using System.Net.Http.Json;
using System.Threading.Channels;
using DeliverySample.Contracts;
using GrainWire.Client;

namespace DeliverySample.Simulator;

/// <summary>
/// A shop: its screen hears of new orders on the shop's own channel, and its till answers over plain HTTP, as an
/// existing till would.
/// </summary>
public sealed class SimulatedShop(Shop shop, Phone phone, SimulatorOptions options, ShopSwitches switches)
{
    /// <summary>Is open until canceled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Channel<OrderNotice> orders = Channel.CreateUnbounded<OrderNotice>();
        await using GrainWireClient client = await phone.ConnectAsync(
            shop.Player, user => user.On<OrderNotice>(Notices.OrderPlaced, order => orders.Writer.TryWrite(order)), cancellationToken);
        List<Task> cooking = [];
        await foreach (OrderNotice order in orders.Reader.ReadAllAsync(cancellationToken))
        {
            cooking.RemoveAll(t => t.IsCompleted);
            cooking.Add(CookAsync(order.Order, cancellationToken));
        }
    }

    private async Task CookAsync(string order, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2 + (Random.Shared.NextDouble() * 2)), cancellationToken);
        if (switches.IsByHand(shop.Id))
        {
            return;
        }

        if (await PostAsync(order, "accept", new AcceptRequest(shop.Minutes), cancellationToken))
        {
            await Task.Delay(TimeSpan.FromMinutes(shop.Minutes) / options.Pace, cancellationToken);
            await PostAsync(order, "ready", null, cancellationToken);
        }
    }

    private async Task<bool> PostAsync(string order, string step, object? body, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"/api/orders/{order}/{step}");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            // The same key at every try, so that an order is never accepted twice.
            request.Headers.Add("Idempotency-Key", $"{order}-{step}");
            using HttpResponseMessage response = await phone.Http.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode < 500)
            {
                return response.IsSuccessStatusCode;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        return false;
    }
}
