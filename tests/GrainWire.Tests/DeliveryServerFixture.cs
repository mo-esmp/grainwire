using DeliverySample.Server;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests;

/// <summary>
/// Runs the delivery sample's server in this process, on fresh ports, in Development (where the tills' endpoints are
/// mapped) and without the simulated city, so that every step in a test is the test's own. The times are short: the
/// shop has two seconds to answer, a courier one, and a phone may be gone for one.
/// </summary>
public sealed class DeliveryServerFixture : IAsyncLifetime
{
    private static int _names;

    private readonly int _httpPort = Ports.Next();
    private WebApplication? _app;

    /// <summary>The server's WebSocket address for GrainWire connections.</summary>
    public Uri MqttUrl => new($"ws://127.0.0.1:{_httpPort}/mqtt");

    /// <summary>Sends commands to the server's rooms as its own code does.</summary>
    public IRoomCommands Rooms => _app!.Services.GetRequiredService<IRoomCommands>();

    /// <summary>A name nobody has used yet on this server, so tests can share it.</summary>
    public static string NewName(string prefix) => prefix + "-" + Interlocked.Increment(ref _names);

    public async Task InitializeAsync()
    {
        // In the arguments, so the host is in Development from the start: the development authenticator refuses to run
        // in Production.
        _app = DeliveryServerHost.Build(["--environment", Environments.Development], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = $"http://127.0.0.1:{_httpPort}",
                ["Orleans:SiloPort"] = Ports.Next().ToString(),
                ["Orleans:GatewayPort"] = Ports.Next().ToString(),
                ["Delivery:Simulate"] = "false",
                ["Delivery:ShopSeconds"] = "2",
                ["Delivery:OfferSeconds"] = "1",
                ["Delivery:RetrySeconds"] = "0.2",
                ["Delivery:NoCourierSeconds"] = "6",
                ["Delivery:GraceSeconds"] = "1",
            });
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Error);
        });
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
            try
            {
                await _app.StopAsync(cts.Token);
            }
            catch
            {
                // Stopping timed out: nothing more to do in a test.
            }

            await _app.DisposeAsync();
        }
    }

    /// <summary>A client for the server's HTTP endpoints.</summary>
    public HttpClient Http() => new() { BaseAddress = new Uri($"http://127.0.0.1:{_httpPort}") };
}

[CollectionDefinition(Name)]
public sealed class DeliveryServerCollection : ICollectionFixture<DeliveryServerFixture>
{
    public const string Name = "DeliveryServer";
}
