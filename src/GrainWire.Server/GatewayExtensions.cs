using System.Diagnostics.Metrics;
using GrainWire.Server.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MqttWire;
using MqttWire.Server;

namespace GrainWire.Server;

public static class GrainWireGatewayExtensions
{
    /// <summary>
    /// Adds the GrainWire gateway: an MQTT 5 endpoint over WebSockets (MqttWire) that connects browsers to room
    /// grains. Works in a host that runs an Orleans silo (<c>UseOrleans</c>) and in one that is only an Orleans
    /// client (<c>UseOrleansClient</c>). Call <see cref="MapGrainWire(WebApplication)"/> on the built app.
    /// <para>
    /// When the host stops, every connection is closed with reason code 0x8B (server shutting down), and the
    /// requests the gateway had already accepted get at most 5 seconds in total to finish.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The gateway, or MqttWire's server, was already added to <paramref name="services"/>: one host has one MQTT handler.
    /// </exception>
    public static IServiceCollection AddGrainWireGateway(this IServiceCollection services, Action<GrainWireGatewayOptions>? configure = null)
    {
        GrainWireGatewayOptions options = new();
        configure?.Invoke(options);
        services.AddSingleton(options);

        // The gateway is MqttWire's handler. MqttWire creates it when the host starts; everything else in GrainWire
        // asks for the same instance.
        services.AddMqttWireServer<Gateway>(mqtt =>
        {
            mqtt.MaxPublishPayloadBytes = options.MaxPayloadBytes;
            mqtt.MaxOutgoingMessages = options.MaxOutgoingQueue;
            mqtt.MaxOutgoingBytes = options.MaxOutgoingBytes;
            mqtt.MaxTotalOutgoingBytes = options.MaxTotalOutgoingBytes;
            mqtt.MaxConnections = options.MaxConnections;
            mqtt.MaxQoS = (MqttQoS)options.MaxQoS;
        });
        services.AddSingleton(static provider => (Gateway)provider.GetRequiredService<IMqttWireHandler>());

        // The gateway asks for it when MqttWire creates it as the host starts, so it exists by then.
        services.AddSingleton(static provider => new GatewayMetrics(provider.GetService<IMeterFactory>()));

        services.TryAddSingleton<IConnectionAuthenticator, DevelopmentAuthenticator>();
        services.AddHostedService<LeaseRenewalService>();
        services.AddHostedService<GatewayStopService>();
        return services;
    }

    /// <summary>Maps the MQTT-over-WebSockets endpoint (default <c>/mqtt</c>) and starts routing. It adds the WebSocket middleware itself.</summary>
    /// <exception cref="ArgumentException">A gateway option has an invalid value; nothing is mapped.</exception>
    public static WebApplication MapGrainWire(this WebApplication app) => app.MapGrainWire(static _ => { });

    /// <summary>
    /// Maps the MQTT-over-WebSockets endpoint (default <c>/mqtt</c>) and starts routing, and hands the endpoint to
    /// <paramref name="configureEndpoint"/> for conventions such as rate limiting (<c>RequireRateLimiting</c>), CORS or
    /// an authorization policy. A rate limiter is how to bound how fast clients connect: the gateway's own limits
    /// apply to connections it has accepted. It adds the WebSocket middleware itself.
    /// </summary>
    /// <param name="app">The app.</param>
    /// <param name="configureEndpoint">Adds conventions to the gateway's endpoint.</param>
    /// <returns><paramref name="app"/>.</returns>
    /// <exception cref="ArgumentException">A gateway option has an invalid value; nothing is mapped.</exception>
    public static WebApplication MapGrainWire(this WebApplication app, Action<IEndpointConventionBuilder> configureEndpoint)
    {
        ArgumentNullException.ThrowIfNull(configureEndpoint);
        GrainWireGatewayOptions options = app.Services.GetRequiredService<GrainWireGatewayOptions>();
        options.Validate();
        app.UseWebSockets();
        configureEndpoint(app.MapMqttWire(options.Path));
        return app;
    }

    /// <summary>For a host that is only an Orleans client (a standalone gateway). Nothing extra is needed today; call it so future versions can add to it.</summary>
    public static IClientBuilder AddGrainWireClient(this IClientBuilder builder) => builder;
}
