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
    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan s_longestRetry = TimeSpan.FromSeconds(5);

    /// <summary>Is open until canceled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Channel<OrderNotice> orders = Channel.CreateUnbounded<OrderNotice>();
        await using GrainWireClient client = await phone.ConnectAsync(
            shop.Player, user => user.On<OrderNotice>(Notices.OrderPlaced, order => orders.Writer.TryWrite(order)), cancellationToken);
        List<Task> cooking = [];
        await foreach (OrderNotice order in orders.Reader.ReadAllAsync(cancellationToken))
        {
            cooking.Add(CookAsync(order.Order, cancellationToken));
            foreach (Task done in cooking.Where(t => t.IsCompleted).ToList())
            {
                cooking.Remove(done);

                // An error nobody planned for ends the shop, which is logged, and the shop opens again.
                await done;
            }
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

    /// <summary>
    /// Tells the order one step, and again until it has answered: a courier waits for the food. It ends by itself, because
    /// the room cancels an order whose shop stays silent, and answers from then on that it is too late.
    /// </summary>
    /// <returns>Whether the order took the step.</returns>
    private async Task<bool> PostAsync(string order, string step, object? body, CancellationToken cancellationToken)
    {
        for (TimeSpan wait = s_firstRetry; ; wait = wait * 2 < s_longestRetry ? wait * 2 : s_longestRetry)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"/api/orders/{order}/{step}");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            // The same key at every try, so that an order is never accepted twice.
            request.Headers.Add("Idempotency-Key", $"{order}-{step}");
            try
            {
                using HttpResponseMessage response = await phone.Http.SendAsync(request, cancellationToken);
                if ((int)response.StatusCode < 500)
                {
                    return response.IsSuccessStatusCode;
                }
            }
            catch (Exception error) when (Phone.IsBadConnection(error, cancellationToken))
            {
                // The till has no connection right now.
            }

            await Task.Delay(wait, cancellationToken);
        }
    }
}
