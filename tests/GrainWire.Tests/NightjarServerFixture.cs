using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NightjarSample.Server;

namespace GrainWire.Tests;

/// <summary>
/// Runs the heist sample's server in this process, on fresh ports and in Production, which its authenticator is made
/// for. A player whose connection is gone is waited for three seconds, so that a test can see a heist end.
/// </summary>
public sealed class NightjarServerFixture : IAsyncLifetime
{
    private readonly int _httpPort = Ports.Next();
    private WebApplication? _app;

    /// <summary>The server's WebSocket address for GrainWire connections.</summary>
    public string MqttUrl => $"ws://127.0.0.1:{_httpPort}/mqtt";

    /// <summary>The address of the page, which is not there: nobody has built it for the tests.</summary>
    public Uri PageUrl => new($"http://127.0.0.1:{_httpPort}/");

    public async Task InitializeAsync()
    {
        _app = NightjarServerHost.Build(["--environment", Environments.Production], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = $"http://127.0.0.1:{_httpPort}",
                ["Orleans:SiloPort"] = Ports.Next().ToString(),
                ["Orleans:GatewayPort"] = Ports.Next().ToString(),
                ["Nightjar:GraceSeconds"] = "3",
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
}

[CollectionDefinition(Name)]
public sealed class NightjarServerCollection : ICollectionFixture<NightjarServerFixture>
{
    public const string Name = "NightjarServer";
}
