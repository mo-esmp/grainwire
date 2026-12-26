using DeliverySample.Contracts;
using GrainWire.Client;

namespace DeliverySample.Simulator;

/// <summary>Someone who is hungry again and again, so that the city has more to do than the visitor's own order.</summary>
public sealed class SimulatedCustomer(string name, Phone phone, IReadOnlyList<Shop> shops)
{
    /// <summary>Orders until canceled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using GrainWireClient client = await phone.ConnectAsync(name, null, cancellationToken);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2 + (Random.Shared.NextDouble() * 25)), cancellationToken);
            try
            {
                await OrderAsync(client, cancellationToken);
            }
            catch (GrainWireClientException)
            {
                // A connection that was gone too long, or an order the room did not take. Hungry again later.
            }
        }
    }

    private async Task OrderAsync(GrainWireClient client, CancellationToken cancellationToken)
    {
        Shop shop = shops[Random.Shared.Next(shops.Count)];
        PlaceOrder order = new(shop.Id, [new OrderItem(shop.Menu[Random.Shared.Next(shop.Menu.Count)].Id, 1)], "Second bell, two floors up", Places.Random());
        OrderRoom room = await OrderRoom.JoinAsync(
            client, Guid.NewGuid().ToString("N"), new JoinOptions { Create = true, Options = order }, cancellationToken);

        TaskCompletionSource atDoor = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(string status)
        {
            if (status == OrderStatus.AtDoor)
            {
                atDoor.TrySetResult();
            }
            else if (status is OrderStatus.Delivered or OrderStatus.Cancelled)
            {
                over.TrySetResult();
            }
        }

        using IDisposable snapshots = room.Room.OnSnapshot((view, _) => Look(view!.Status));
        using IDisposable steps = room.OnStep(step => Look(step.Status));
        using IDisposable closed = room.Room.OnClosed(_ => over.TrySetResult());
        if (await Task.WhenAny(atDoor.Task, over.Task).WaitAsync(cancellationToken) == atDoor.Task)
        {
            await Task.Delay(TimeSpan.FromSeconds(2 + (Random.Shared.NextDouble() * 4)), cancellationToken);
            await room.Note(new NoteRequest($"The code is {room.Room.View!.Code}."), cancellationToken: cancellationToken);
            await over.Task.WaitAsync(cancellationToken);
        }

        if (!room.Room.IsClosed)
        {
            await room.Room.LeaveAsync(cancellationToken);
        }
    }
}
