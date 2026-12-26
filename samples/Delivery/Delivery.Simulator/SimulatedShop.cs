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
    /// <summary>
    /// How many orders the shop works on at once. While its till has no connection, these are the ones it keeps trying.
    /// </summary>
    public const int Cooks = 20;

    // How many more may wait. After that the oldest is dropped: its room cancels it soonest, because nobody accepted it.
    private const int WaitingOrders = 100;

    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan s_longestRetry = TimeSpan.FromSeconds(5);

    /// <summary>Is open until canceled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Channel<OrderNotice> orders = Channel.CreateBounded<OrderNotice>(
            new BoundedChannelOptions(WaitingOrders) { FullMode = BoundedChannelFullMode.DropOldest });
        await using GrainWireClient client = await phone.ConnectAsync(
            shop.Player, user => user.On<OrderNotice>(Notices.OrderPlaced, order => orders.Writer.TryWrite(order)), cancellationToken);
        try
        {
            // An error nobody planned for ends the shop, which is logged, and the shop opens again.
            await await Task.WhenAny(Enumerable.Range(0, Cooks).Select(_ => WorkAsync(orders.Reader, cancellationToken)));
        }
        finally
        {
            // The other cooks finish what they have accepted, and go.
            orders.Writer.TryComplete();
        }
    }

    /// <summary>One cook: an order at a time.</summary>
    private async Task WorkAsync(ChannelReader<OrderNotice> orders, CancellationToken cancellationToken)
    {
        await foreach (OrderNotice order in orders.ReadAllAsync(cancellationToken))
        {
            await CookAsync(order.Order, cancellationToken);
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
