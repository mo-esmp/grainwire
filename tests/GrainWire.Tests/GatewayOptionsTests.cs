using GrainWire.Server;
using Microsoft.AspNetCore.Builder;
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
    };

    [Fact]
    public void The_defaults_are_valid_and_the_new_options_have_the_documented_defaults()
    {
        GrainWireGatewayOptions options = new();
        options.Validate();
        Assert.Equal(1024 * 1024, options.MaxOutgoingBytes);
        Assert.Equal(2, options.MaxQoS);
        Assert.Equal(1000, options.MaxOutgoingQueue);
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
        }.Validate();
        new GrainWireGatewayOptions { MaxPayloadBytes = 16 * 1024 * 1024, MaxOutgoingBytes = int.MaxValue }.Validate();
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
    public void The_gateway_is_added_once()
    {
        ServiceCollection services = new();
        services.AddGrainWireGateway();
        Assert.Throws<InvalidOperationException>(() => services.AddGrainWireGateway());
    }
}
