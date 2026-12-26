using System.Net.Http.Json;
using DeliverySample.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeliverySample.Simulator;

/// <summary>
/// The people of the city. Each has a connection of their own to the server's public address and uses only the client
/// package and the HTTP endpoints, so a real phone or till can take the place of any of them and the server cannot tell.
/// </summary>
public sealed partial class SimulatedCity(
    IServer server, IHostApplicationLifetime lifetime, SimulatorOptions options, ShopSwitches switches, ILogger<SimulatedCity> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);

        Uri address = Address();
        using HttpClient http = new() { BaseAddress = address };
        Phone phone = new(http, new UriBuilder(address) { Scheme = address.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", Path = "/mqtt" }.Uri);
        Shop[] shops = await http.GetFromJsonAsync<Shop[]>("/api/shops", stoppingToken) ?? [];

        List<Task> people = [];
        foreach (Shop shop in shops)
        {
            people.Add(KeepAsync(shop.Player, new SimulatedShop(shop, phone, options, switches).RunAsync, stoppingToken));
        }

        // The first couriers wait near the shops, so that a visitor's order finds one at once.
        for (int i = 0; i < Math.Min(options.Couriers, People.Couriers.Count); i++)
        {
            GeoPoint start = i < shops.Length ? shops[i].At : Places.Random();
            people.Add(KeepAsync(People.Couriers[i], new SimulatedCourier(People.Couriers[i], phone, start, options).RunAsync, stoppingToken));
        }

        for (int i = 0; i < Math.Min(options.Customers, People.Customers.Count); i++)
        {
            people.Add(KeepAsync(People.Customers[i], new SimulatedCustomer(People.Customers[i], phone, shops).RunAsync, stoppingToken));
        }

        await Task.WhenAll(people);
    }

    /// <summary>Starts someone again when their app has crashed, as their owner would.</summary>
    private async Task KeepAsync(string name, Func<CancellationToken, Task> run, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await run(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                LogStopped(name, error);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private Uri Address()
    {
        string address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("The server listens nowhere.");
        // A server that listens on every address is reached on this machine by its name.
        return new Uri(address.Replace("*", "localhost").Replace("+", "localhost").Replace("0.0.0.0", "localhost").Replace("[::]", "localhost"));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The simulated {Name} stopped, and starts again")]
    private partial void LogStopped(string name, Exception error);
}

/// <summary>Adds the simulated city to a server, and the switch of its tills.</summary>
public static class SimulatedCityExtensions
{
    /// <summary>Runs the simulated couriers, shops and customers against the server they are added to.</summary>
    public static IServiceCollection AddSimulatedCity(this IServiceCollection services, SimulatorOptions options) => services
        .AddSingleton(options)
        .AddSingleton<ShopSwitches>()
        .AddHostedService<SimulatedCity>();

    /// <summary>
    /// Maps <c>POST /api/simulator/shops/{id}?byHand=true</c>, with which a person takes a shop over from its simulated
    /// till, and gives it back with <c>false</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapSimulatedCity(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/simulator/shops/{id}", (string id, bool byHand, ShopSwitches switches) =>
        {
            switches.Set(id, byHand);
            return Results.NoContent();
        });
        return app;
    }
}
