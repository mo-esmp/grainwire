using FeedSample.Server;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests;

/// <summary>
/// Runs the feed sample's server in this process, on fresh ports, in Development (where the announcements endpoint is
/// mapped). Every setting is passed in memory: a grace period of one second, so a test can be removed from a feed
/// quickly, and a history of 100 notices, so a test can pass the limit quickly.
/// </summary>
public sealed class FeedServerFixture : IAsyncLifetime
{
    /// <summary>The history limit the server runs with here.</summary>
    public const int MaxEvents = 100;

    private static int _names;

    private readonly int _httpPort = Ports.Next();
    private WebApplication? _app;

    /// <summary>The server's WebSocket address for GrainWire connections.</summary>
    public Uri MqttUrl => new($"ws://127.0.0.1:{_httpPort}/mqtt");

    /// <summary>
    /// A name nobody has used yet on this server, by the feed's name rule (lowercase letters and digits), so tests can
    /// share the server.
    /// </summary>
    public static string NewName(string prefix) => prefix + Interlocked.Increment(ref _names);

    public async Task InitializeAsync()
    {
        // In the arguments, so the host is in Development from the start: the development authenticator refuses to run
        // in Production, and the announcements endpoint is mapped only in Development.
        _app = FeedServerHost.Build(["--environment", Environments.Development], builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Urls"] = $"http://127.0.0.1:{_httpPort}",
                ["Orleans:SiloPort"] = Ports.Next().ToString(),
                ["Orleans:GatewayPort"] = Ports.Next().ToString(),
                ["Feed:GraceSeconds"] = "1",
                ["Feed:MaxEvents"] = MaxEvents.ToString(),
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
public sealed class FeedServerCollection : ICollectionFixture<FeedServerFixture>
{
    public const string Name = "FeedServer";
}
