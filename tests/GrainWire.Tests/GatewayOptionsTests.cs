using GrainWire.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests;

/// <summary>The gateway's options are checked before it starts: a gateway with an invalid value does not start.</summary>
public class GatewayOptionsTests
{
    public static TheoryData<string, Action<GrainWireGatewayOptions>> InvalidValues => new()
    {
        { nameof(GrainWireGatewayOptions.Path), o => o.Path = "" },
        { nameof(GrainWireGatewayOptions.Path), o => o.Path = "mqtt" },
        { nameof(GrainWireGatewayOptions.MaxPayloadBytes), o => o.MaxPayloadBytes = 0 },
        { nameof(GrainWireGatewayOptions.MaxPayloadBytes), o => o.MaxPayloadBytes = (16 * 1024 * 1024) + 1 },
        { nameof(GrainWireGatewayOptions.MaxConnectionsPerPlayer), o => o.MaxConnectionsPerPlayer = 0 },
        { nameof(GrainWireGatewayOptions.MaxConnections), o => o.MaxConnections = 0 },
        { nameof(GrainWireGatewayOptions.MaxTotalOutgoingBytes), o => o.MaxTotalOutgoingBytes = o.MaxOutgoingBytes - 1 },
        { nameof(GrainWireGatewayOptions.MaxRoomsPerConnection), o => o.MaxRoomsPerConnection = 0 },
        { nameof(GrainWireGatewayOptions.CommandsPerSecond), o => o.CommandsPerSecond = -1 },
        { nameof(GrainWireGatewayOptions.CommandsPerSecond), o => o.CommandsPerSecond = double.NaN },
        { nameof(GrainWireGatewayOptions.CommandsPerSecond), o => o.CommandsPerSecond = double.PositiveInfinity },
        { nameof(GrainWireGatewayOptions.CommandBurst), o => o.CommandBurst = 0 },
        { nameof(GrainWireGatewayOptions.MaxPendingRequests), o => o.MaxPendingRequests = 0 },
        { nameof(GrainWireGatewayOptions.MaxOutgoingQueue), o => o.MaxOutgoingQueue = 0 },
        { nameof(GrainWireGatewayOptions.MaxOutgoingBytes), o => o.MaxOutgoingBytes = (64 * 1024) - 1 },
        { nameof(GrainWireGatewayOptions.MaxQoS), o => o.MaxQoS = 0 },
        { nameof(GrainWireGatewayOptions.MaxQoS), o => o.MaxQoS = 3 },
        { nameof(GrainWireGatewayOptions.RoomCreationsPerMinute), o => o.RoomCreationsPerMinute = -1 },
        { nameof(GrainWireGatewayOptions.LeaseRenewInterval), o => o.LeaseRenewInterval = TimeSpan.Zero },
        { nameof(GrainWireGatewayOptions.ExpirySpread), o => o.ExpirySpread = TimeSpan.FromTicks(-1) },
        { nameof(GrainWireGatewayOptions.ExpirySpread), o => o.ExpirySpread = TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1) },
    };

    [Fact]
    public void The_defaults_are_valid_and_the_new_options_have_the_documented_defaults()
    {
        GrainWireGatewayOptions options = new();
        options.Validate();
        Assert.Equal(1024 * 1024, options.MaxOutgoingBytes);
        Assert.Equal(2, options.MaxQoS);
        Assert.Equal(1000, options.MaxOutgoingQueue);
        Assert.Null(options.MaxConnections);
        Assert.Null(options.MaxTotalOutgoingBytes);
        Assert.False(options.MessagePack);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ExpirySpread);
    }

    [Fact]
    public void The_smallest_and_largest_values_are_valid()
    {
        new GrainWireGatewayOptions
        {
            MaxPayloadBytes = 1,
            MaxConnectionsPerPlayer = 1,
            MaxRoomsPerConnection = 1,
            CommandsPerSecond = 0,
            CommandBurst = 1,
            MaxPendingRequests = 1,
            MaxOutgoingQueue = 1,
            MaxOutgoingBytes = 64 * 1024,
            MaxQoS = 1,
            RoomCreationsPerMinute = 0,
            MaxConnections = 1,
            MaxTotalOutgoingBytes = 64 * 1024,
            ExpirySpread = TimeSpan.Zero,
        }.Validate();
        new GrainWireGatewayOptions { MaxPayloadBytes = 16 * 1024 * 1024, MaxOutgoingBytes = int.MaxValue, ExpirySpread = TimeSpan.FromMinutes(5) }.Validate();
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void An_invalid_value_is_refused_with_the_name_of_its_option(string option, Action<GrainWireGatewayOptions> change)
    {
        GrainWireGatewayOptions options = new();
        change(options);
        ArgumentException refused = Assert.ThrowsAny<ArgumentException>(options.Validate);
        Assert.Equal(option, refused.ParamName);
    }

    [Fact]
    public async Task A_gateway_with_an_invalid_option_is_not_mapped()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrainWireGateway(options => options.MaxQoS = 3);
        await using WebApplication app = builder.Build();

        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => app.MapGrainWire());
        Assert.Equal(nameof(GrainWireGatewayOptions.MaxQoS), refused.ParamName);
    }

    [Fact]
    public async Task MapGrainWire_hands_the_gateways_endpoint_to_the_host_for_its_conventions()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrainWireGateway(options => options.Path = "/play");
        await using WebApplication app = builder.Build();
        object marker = new();

        app.MapGrainWire(endpoint => endpoint.WithMetadata(marker));

        RouteEndpoint gateway = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>());
        Assert.Equal("/play", gateway.RoutePattern.RawText);
        Assert.Contains(marker, gateway.Metadata);
    }

    [Fact]
    public async Task MapGrainWire_needs_a_callback_and_validates_before_it_is_called()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddGrainWireGateway(options => options.MaxConnections = 0);
        await using WebApplication app = builder.Build();

        Assert.Throws<ArgumentNullException>(() => app.MapGrainWire(null!));
        bool called = false;
        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => app.MapGrainWire(_ => called = true));
        Assert.Equal(nameof(GrainWireGatewayOptions.MaxConnections), refused.ParamName);
        Assert.False(called);
    }

    [Fact]
    public void The_gateway_is_added_once()
    {
        ServiceCollection services = new();
        services.AddGrainWireGateway();
        Assert.Throws<InvalidOperationException>(() => services.AddGrainWireGateway());
    }
}
