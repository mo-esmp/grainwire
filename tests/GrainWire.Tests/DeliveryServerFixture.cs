using DeliverySample.Server;
using GrainWire.Internal;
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
public class DeliveryServerFixture : IAsyncLifetime
{
    private static int _names;

    private readonly int _httpPort = Ports.Next();
    private WebApplication? _app;
    private LosingRoomCommands? _rooms;

    /// <summary>The server's WebSocket address for GrainWire connections.</summary>
    public Uri MqttUrl => new($"ws://127.0.0.1:{_httpPort}/mqtt");

    /// <summary>Sends commands to the server's rooms as its own code does.</summary>
    public IRoomCommands Rooms => _rooms!;

    /// <summary>Loses the server's next command with this name on its way to the room, once.</summary>
    public void LoseNext(string command) => _rooms!.LoseNext(command);

    /// <summary>Whether the command <see cref="LoseNext"/> named has been lost by now.</summary>
    public bool HasLost => _rooms!.HasLost;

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

                // A kitchen that promises one minute has a second, and two more when it is late.
                ["Delivery:Pace"] = "60",
                ["Delivery:LateSeconds"] = "2",
            });
            Configure(builder);
            builder.Services.AddSingleton<LosingRoomCommands>();
            builder.Services.AddSingleton<IRoomCommands>(services => services.GetRequiredService<LosingRoomCommands>());
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Error);
        });
        _rooms = _app.Services.GetRequiredService<LosingRoomCommands>();
        await _app.StartAsync();
    }

    /// <summary>What a test class changes about the server.</summary>
    protected virtual void Configure(WebApplicationBuilder builder)
    {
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

    /// <summary>The server's HTTP address.</summary>
    public Uri Address => new($"http://127.0.0.1:{_httpPort}");

    /// <summary>A client for the server's HTTP endpoints.</summary>
    public HttpClient Http() => new() { BaseAddress = Address };

    /// <summary>GrainWire's own commands, one of which can get lost as when a silo goes down.</summary>
    private sealed class LosingRoomCommands(IServiceProvider services) : IRoomCommands
    {
        private readonly RoomCommands _inner = ActivatorUtilities.CreateInstance<RoomCommands>(services);
        private string? _next;

        public bool HasLost => Volatile.Read(ref _next) is null;

        public void LoseNext(string command) => Volatile.Write(ref _next, command);

        public Task<RoomCommandResult> SendAsync(
            RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null, CancellationToken cancellationToken = default) =>
            Loses(name)
                ? Task.FromException<RoomCommandResult>(new TimeoutException("The test lost the command."))
                : _inner.SendAsync(room, name, data, commandId, incarnation, cancellationToken);

        public void Post(RoomAddress room, string name, object? data = null)
        {
            if (!Loses(name))
            {
                _inner.Post(room, name, data);
            }
        }

        public Task<UserNoticeOutcome> SendToUserAsync(PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default) =>
            _inner.SendToUserAsync(player, name, data, keep, cancellationToken);

        public void PostToUser(PlayerId player, string name, object? data = null, bool keep = false) => _inner.PostToUser(player, name, data, keep);

        private bool Loses(string name) => Volatile.Read(ref _next) == name && Interlocked.CompareExchange(ref _next, null, name) == name;
    }
}

[CollectionDefinition(Name)]
public sealed class DeliveryServerCollection : ICollectionFixture<DeliveryServerFixture>
{
    public const string Name = "DeliveryServer";
}
