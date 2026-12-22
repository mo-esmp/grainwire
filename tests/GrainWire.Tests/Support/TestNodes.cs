using System.Net;
using System.Net.Sockets;
using GrainWire.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;

namespace GrainWire.Tests.Support;

/// <summary>Ports and names of one test cluster, shared by its nodes.</summary>
public sealed class TestClusterInfo
{
    public string ClusterId { get; } = "gw-test-" + Guid.NewGuid().ToString("N")[..8];
    public int PrimarySiloPort { get; } = Ports.Next();
    public List<int> GatewayPorts { get; } = [];
}

/// <summary>
/// Free ports for the servers of the tests. They are below the range the system takes the ports of outgoing connections
/// from (32768 and up on Linux, 49152 and up on Windows and macOS), and none is given out twice until all have been. A port
/// the system chooses itself is free only for the moment: before the server binds it, a client of another test can connect
/// from it, or another test can be given the same one.
/// </summary>
public static class Ports
{
    private const int First = 20_000;
    private const int Count = 12_000;

    // A start of its own for each test process, so that two on one machine rarely meet.
    private static int s_next = Random.Shared.Next(Count);

    /// <summary>The next port on which nothing listens.</summary>
    public static int Next()
    {
        for (int tries = 0; tries < Count; tries++)
        {
            int port = First + (int)((uint)Interlocked.Increment(ref s_next) % Count);
            using TcpListener listener = new(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // Taken: try the next one.
            }
        }

        throw new InvalidOperationException($"No port from {First} to {First + Count - 1} is free.");
    }
}

/// <summary>One process-like node of a test cluster: a silo, a gateway, or both, hosted in a real ASP.NET Core app.</summary>
public sealed class TestNode : IAsyncDisposable
{
    private TestNode(WebApplication app, int httpPort, bool hasGateway, int siloPort)
    {
        App = app;
        HttpPort = httpPort;
        HasGateway = hasGateway;
        SiloPort = siloPort;
    }

    /// <summary>The silo-to-silo port, or 0 for a standalone gateway. Room grains report it in <c>RuntimeIdentity</c>.</summary>
    public int SiloPort { get; }

    /// <summary>True when <paramref name="runtimeIdentity"/> (from the "where" command) names this node's silo.</summary>
    public bool Hosts(string? runtimeIdentity) => SiloPort != 0 && runtimeIdentity is not null && runtimeIdentity.Contains($":{SiloPort}:", StringComparison.Ordinal);

    public WebApplication App { get; }
    public int HttpPort { get; }
    public bool HasGateway { get; }
    public string MqttUrl => $"ws://127.0.0.1:{HttpPort}/mqtt";
    public IGrainFactory Grains => App.Services.GetRequiredService<IGrainFactory>();

    /// <summary>Mode A: an Orleans silo with the gateway in the same process.</summary>
    /// <param name="cluster">The cluster the node joins.</param>
    /// <param name="primary">Whether the node is the cluster's first silo.</param>
    /// <param name="gateway">Changes the gateway's options.</param>
    /// <param name="services">Adds services to the host, after the gateway's own: an authenticator, ASP.NET Core authentication.</param>
    /// <param name="app">Adds to the built app, after the gateway is mapped and before the host starts: an endpoint, for example.</param>
    /// <param name="endpoint">Adds conventions to the gateway's endpoint, through <c>MapGrainWire</c>'s callback.</param>
    public static Task<TestNode> StartSiloWithGateway(TestClusterInfo cluster, bool primary, Action<GrainWireGatewayOptions>? gateway = null, Action<IServiceCollection>? services = null, Action<WebApplication>? app = null, Action<IEndpointConventionBuilder>? endpoint = null) =>
        Start(cluster, silo: true, primary, withGateway: true, gateway, services, app, endpoint);

    /// <summary>A silo with no MQTT endpoint.</summary>
    public static Task<TestNode> StartSiloOnly(TestClusterInfo cluster, bool primary) => Start(cluster, silo: true, primary, withGateway: false, null);

    /// <summary>Mode B: a standalone gateway that is only an Orleans client.</summary>
    /// <param name="cluster">The cluster the node is a client of.</param>
    /// <param name="gateway">Changes the gateway's options.</param>
    /// <param name="services">Adds services to the host, after the gateway's own.</param>
    /// <param name="app">Adds to the built app, after the gateway is mapped and before the host starts.</param>
    public static Task<TestNode> StartGatewayOnly(TestClusterInfo cluster, Action<GrainWireGatewayOptions>? gateway = null, Action<IServiceCollection>? services = null, Action<WebApplication>? app = null) =>
        Start(cluster, silo: false, primary: false, withGateway: true, gateway, services, app);

    private static async Task<TestNode> Start(TestClusterInfo cluster, bool silo, bool primary, bool withGateway, Action<GrainWireGatewayOptions>? gateway, Action<IServiceCollection>? services = null, Action<WebApplication>? configureApp = null, Action<IEndpointConventionBuilder>? endpoint = null)
    {
        int httpPort = Ports.Next();
        int siloPort = 0;
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseUrls($"http://127.0.0.1:{httpPort}");

        if (silo)
        {
            siloPort = primary ? cluster.PrimarySiloPort : Ports.Next();
            int thisSiloPort = siloPort;
            int gatewayPort = Ports.Next();
            cluster.GatewayPorts.Add(gatewayPort);
            builder.UseOrleans(orleans =>
            {
                orleans.UseLocalhostClustering(thisSiloPort, gatewayPort, primary ? null : new IPEndPoint(IPAddress.Loopback, cluster.PrimarySiloPort), cluster.ClusterId, cluster.ClusterId);
                orleans.Configure<ClusterMembershipOptions>(o =>
                {
                    // Notice a stopped silo quickly.
                    o.ProbeTimeout = TimeSpan.FromSeconds(1);
                    o.NumMissedProbesLimit = 1;
                    o.NumVotesForDeathDeclaration = 1;
                    o.TableRefreshTimeout = TimeSpan.FromSeconds(1);
                    o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(1);
                });
                TestSilo.Configure(orleans);
            });
        }
        else
        {
            builder.UseOrleansClient(client =>
            {
                client.UseLocalhostClustering([.. cluster.GatewayPorts], cluster.ClusterId, cluster.ClusterId);
                client.AddGrainWireClient();
            });
        }

        if (withGateway)
        {
            builder.Services.AddGrainWireGateway(options =>
            {
                options.LeaseRenewInterval = TimeSpan.FromMilliseconds(300);

                // Offered everywhere, and changes nothing for a client that does not ask for it.
                options.MessagePack = true;
                gateway?.Invoke(options);
            });
        }

        services?.Invoke(builder.Services);
        WebApplication app = builder.Build();
        if (withGateway)
        {
            app.MapGrainWire(endpoint ?? (static _ => { }));
        }

        configureApp?.Invoke(app);
        await app.StartAsync();
        return new TestNode(app, httpPort, withGateway, siloPort);
    }

    public async Task StopAsync()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
        await App.StopAsync(cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        catch
        {
            // Already stopped, or stopping timed out: nothing more to do in a test.
        }

        await App.DisposeAsync();
    }
}

/// <summary>
/// The cluster most gateway tests share: two silos that each run a gateway (mode A), plus a standalone gateway
/// (mode B) with tight limits and MQTT QoS capped at 1. Tests use their own room ids. The two silos' gateways take
/// tokens that expire (<see cref="ExpiringAuthenticator"/>) and close a connection at most 200 ms after its expiry.
/// </summary>
public sealed class GatewayClusterFixture : IAsyncLifetime
{
    public TestClusterInfo Info { get; } = new();
    public TestNode NodeA { get; private set; } = null!;
    public TestNode NodeB { get; private set; } = null!;
    public TestNode Strict { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        // Many tests create a room as the same player through these two; the strict gateway is the one that limits creations.
        NodeA = await TestNode.StartSiloWithGateway(Info, primary: true, WithExpiries, ExpiringTokens);
        NodeB = await TestNode.StartSiloWithGateway(Info, primary: false, WithExpiries, ExpiringTokens);
        Strict = await TestNode.StartGatewayOnly(Info, options =>
        {
            options.CommandBurst = 5;
            options.CommandsPerSecond = 0.5;
            options.MaxRoomsPerConnection = 2;
            options.MaxConnectionsPerPlayer = 2;
            options.MaxPayloadBytes = 512;
            options.RoomCreationsPerMinute = 3;
            options.MaxQoS = 1;
        });
    }

    private static void WithExpiries(GrainWireGatewayOptions options)
    {
        options.RoomCreationsPerMinute = 1000;
        options.ExpirySpread = TimeSpan.FromMilliseconds(200);
    }

    private static void ExpiringTokens(IServiceCollection services) => services.AddSingleton<IConnectionAuthenticator, ExpiringAuthenticator>();

    public async Task DisposeAsync()
    {
        await Strict.DisposeAsync();
        await NodeB.DisposeAsync();
        await NodeA.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class GatewayCollection : ICollectionFixture<GatewayClusterFixture>
{
    public const string Name = "gateway";
}

/// <summary>One silo of a cluster of its own, with no gateway, for the tests of a class that need nothing else.</summary>
public sealed class SingleSiloFixture : IAsyncLifetime
{
    public TestNode Node { get; private set; } = null!;

    public async Task InitializeAsync() => Node = await TestNode.StartSiloOnly(new TestClusterInfo(), primary: true);

    public async Task DisposeAsync() => await Node.DisposeAsync();
}
