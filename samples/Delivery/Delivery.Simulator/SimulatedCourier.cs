using System.Text.RegularExpressions;
using System.Threading.Channels;
using DeliverySample.Contracts;
using GrainWire.Client;

namespace DeliverySample.Simulator;

/// <summary>
/// A courier's phone. It sends the messages a real one would: the position each second, the way it has worked out, and
/// what its owner presses. Only the GPS and the owner are made up.
/// </summary>
public sealed partial class SimulatedCourier(string name, Phone phone, GeoPoint start, SimulatorOptions options)
{
    // How far before a closed bridge the courier sees that it is closed, in metres.
    private const double SeesBridgeAt = 40;

    // A detour longer than this is not taken: nobody would send the courier around half the city.
    private const double MaxDetourSeconds = 1500;

    private static readonly TimeSpan s_second = TimeSpan.FromSeconds(1);

    private GeoPoint _at = start;

    /// <summary>Works until canceled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Channel<JobOffer> offers = Channel.CreateUnbounded<JobOffer>();
        await using GrainWireClient client = await phone.ConnectAsync(
            name, user => user.On<JobOffer>(Notices.JobOffered, offer => offers.Writer.TryWrite(offer)), cancellationToken);
        CityRoom city = await CityRoom.JoinAsync(
            client, "amsterdam", new JoinOptions { Create = true, Data = new JoinCity(CityRoles.Courier) }, cancellationToken);

        while (true)
        {
            JobOffer offer = await RoamAsync(city, offers.Reader, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken);
            Job job;
            try
            {
                job = new Job(await OrderRoom.JoinAsync(client, offer.Order, cancellationToken: cancellationToken), name);
                await job.Order.Take(cancellationToken: cancellationToken);
            }
            catch (GrainWireClientException)
            {
                // The job went to someone else, or was cancelled. On to the next.
                continue;
            }

            // Someone waits for this food, so a request that fails (a bad connection, say) is no reason to give up: the
            // courier looks where the order stands and goes on from there.
            while (!job.IsOver)
            {
                try
                {
                    await DeliverAsync(job, city, cancellationToken);
                }
                catch (GrainWireClientException)
                {
                    await Task.Delay(s_second, cancellationToken);
                }
            }

            if (!job.Order.Room.IsClosed)
            {
                await job.Order.Room.LeaveAsync(cancellationToken);
            }
        }
    }

    /// <summary>Cycles around without hurry until a job is offered.</summary>
    private async Task<JobOffer> RoamAsync(CityRoom city, ChannelReader<JobOffer> offers, CancellationToken cancellationToken)
    {
        Ride? ride = null;
        using PeriodicTimer timer = new(s_second);
        while (true)
        {
            while (offers.TryRead(out JobOffer? offer))
            {
                if (offer.Until > DateTimeOffset.UtcNow)
                {
                    return offer;
                }
            }

            if (ride is null || ride.IsOver)
            {
                StreetRoute? route = await phone.RouteAsync(_at, Places.Random(), null, cancellationToken);
                ride = route is null ? null : new Ride(route.Line, Math.Max(1, route.Seconds * 1.6));
            }

            ride?.Move(1);
            _at = ride?.At ?? _at;
            city.Position(new DutyPosition(_at));
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }

    /// <summary>Does what is left of a job, from where the order stands.</summary>
    private async Task DeliverAsync(Job job, CityRoom city, CancellationToken cancellationToken)
    {
        OrderView view = job.Order.Room.View!;
        if (job.Status is OrderStatus.Cooking or OrderStatus.Ready)
        {
            if (!await RideToAsync(job, city, RouteTargets.Shop, view.ShopAt, false, cancellationToken))
            {
                return;
            }

            await WaitAsync(city, () => job.IsOver || job.Status == OrderStatus.Ready, cancellationToken);
            if (job.IsOver)
            {
                return;
            }

            await Task.Delay(s_second, cancellationToken);
            await job.Order.PickUp(cancellationToken: cancellationToken);
        }

        if (job.Status != OrderStatus.AtDoor)
        {
            // For a visitor's order there is always a closed bridge on the way, when the way has one to go around.
            bool closes = !People.Customers.Contains(view.Customer) || Random.Shared.Next(4) == 0;
            if (!await RideToAsync(job, city, RouteTargets.Customer, view.Door, closes, cancellationToken))
            {
                return;
            }

            await job.Order.AtDoor(cancellationToken: cancellationToken);
        }

        while (!job.IsOver)
        {
            await WaitAsync(city, () => job.IsOver || job.HasCode, cancellationToken);
            if (job.TakeCode() is string code)
            {
                await job.Order.HandOver(new HandOverRequest(code), cancellationToken: cancellationToken);
            }
        }
    }

    /// <summary>Rides to a place. Returns false when the order ended on the way.</summary>
    private async Task<bool> RideToAsync(
        Job job, CityRoom city, string to, GeoPoint place, bool bridgeCloses, CancellationToken cancellationToken)
    {
        StreetRoute route = await phone.RouteAsync(_at, place, null, cancellationToken)
            ?? throw new InvalidOperationException("There is no way to the next stop.");
        await job.Order.Route(new RouteRequest(to, route.Line, route.Seconds, null), cancellationToken: cancellationToken);
        Bridge? bridge = !bridgeCloses ? null : route.Bridges.FirstOrDefault(b => b.Metres > route.Metres * 0.3 && b.Metres < route.Metres * 0.85);
        Ride ride = new(route.Line, route.Seconds);

        using PeriodicTimer timer = new(s_second);
        while (!ride.IsOver)
        {
            await timer.WaitForNextTickAsync(cancellationToken);
            if (job.IsOver)
            {
                return false;
            }

            ride.Move(1);
            _at = ride.At;
            if (bridge is not null && ride.Done >= bridge.Metres - SeesBridgeAt - (route.Metres / Math.Max(1, route.Seconds)))
            {
                StreetRoute? around = await phone.RouteAsync(_at, place, bridge.At, cancellationToken);
                if (around is not null && around.Seconds * options.Pace <= MaxDetourSeconds)
                {
                    string what = bridge.Name is null ? "The bridge ahead" : $"The bridge at {bridge.Name}";
                    await job.Order.Route(new RouteRequest(to, around.Line, around.Seconds, $"{what} is closed. Taking another way."), cancellationToken: cancellationToken);
                    ride = new Ride(around.Line, around.Seconds);
                }

                bridge = null;
            }

            job.Order.Position(new PositionRequest(_at, Math.Round(ride.SecondsLeft, 1)));
            city.Position(new DutyPosition(_at));
        }

        return true;
    }

    /// <summary>Stands still, and keeps saying where.</summary>
    private async Task WaitAsync(CityRoom city, Func<bool> until, CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(s_second);
        while (!until())
        {
            city.Position(new DutyPosition(_at));
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }

    /// <summary>What the phone knows about an order. The room's events come in order, on another thread.</summary>
    private sealed partial class Job
    {
        private string _status;
        private string? _code;

        public Job(OrderRoom order, string courier)
        {
            Order = order;
            _status = order.Room.View!.Status;
            order.Room.OnSnapshot((view, _) => Volatile.Write(ref _status, view!.Status));
            order.OnStep(step => Volatile.Write(ref _status, step.Status));
            order.OnNoted(note =>
            {
                if (note.From != courier && CodeInNote().Match(note.Text) is { Success: true } match)
                {
                    Volatile.Write(ref _code, match.Value);
                }
            });
        }

        public OrderRoom Order { get; }

        public string Status => Volatile.Read(ref _status);

        public bool IsOver => Order.Room.IsClosed || Status is OrderStatus.Cancelled or OrderStatus.Delivered;

        public bool HasCode => Volatile.Read(ref _code) is not null;

        /// <summary>The code the customer told, once.</summary>
        public string? TakeCode() => Interlocked.Exchange(ref _code, null);

        /// <summary>The four digits in what the customer says at the door.</summary>
        [GeneratedRegex(@"\b\d{4}\b")]
        private static partial Regex CodeInNote();
    }
}
