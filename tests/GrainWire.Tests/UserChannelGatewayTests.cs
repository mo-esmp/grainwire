using System.Text;
using System.Text.Json;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;

namespace GrainWire.Tests;

/// <summary>
/// The user channel through real gateways: what a client is told when it connects, how it joins <c>$user/me</c>, and
/// how a notice from server code reaches every connection of its user, on any gateway.
/// </summary>
public sealed class UserChannelGatewayTests(UserChannelGatewayFixture cluster) : IClassFixture<UserChannelGatewayFixture>
{
    private const string Channel = "$user/me";

    private static string NewPlayer() => "user-" + Guid.NewGuid().ToString("N");

    private static string? Offered(TestClient client) =>
        client.ConnectResult.UserProperties?.SingleOrDefault(p => p.Name == "gw-user-channel") is { } property
            ? Encoding.UTF8.GetString(property.ValueBuffer.Span)
            : null;

    private IRoomCommands Commands() => cluster.WithChannels.App.Services.GetRequiredService<IRoomCommands>();

    [Fact]
    public async Task A_gateway_tells_a_client_in_its_connack_whether_it_has_user_channels()
    {
        await using TestClient on = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, NewPlayer());
        await using TestClient off = await TestClient.ConnectAsync(cluster.WithoutChannels.MqttUrl, NewPlayer());
        Assert.Equal("1", Offered(on));
        Assert.Null(Offered(off));

        // Where the gateway has none, joining one is refused as any unknown room type is.
        JsonElement refused = await off.Join(Channel);
        Assert.Equal(("error", "unknown-room-type", Channel), (refused.Status(), refused.Code(), refused.Str("room")));
    }

    [Fact]
    public async Task A_notice_reaches_every_connection_of_its_user_on_every_gateway_and_names_the_channel_as_me()
    {
        string alice = NewPlayer();
        string bob = NewPlayer();
        await using TestClient tab1 = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, alice);
        await using TestClient tab2 = await TestClient.ConnectAsync(cluster.Other.MqttUrl, alice);
        await using TestClient bobs = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, bob);

        JsonElement joined = await tab1.Join(Channel);
        Assert.Equal(("ok", Channel), (joined.Status(), joined.Str("room")));
        JsonElement snapshot = Assert.Single(tab1.Of(Channel, "$snapshot"));
        Assert.Equal(alice, snapshot.GetProperty("you").Str("player"));
        Assert.Equal("ok", (await tab2.Join(Channel)).Status());
        Assert.Equal("ok", (await bobs.Join(Channel)).Status());

        Assert.Equal(UserNoticeOutcome.Sent, await Commands().SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }));
        foreach (TestClient tab in new[] { tab1, tab2 })
        {
            JsonElement invite = Assert.Single(await tab.WaitForType(Channel, "invite"));
            Assert.Equal(("g1", 1L), (invite.GetProperty("d").Str("game"), invite.Num("seq")));
        }

        // Nothing of alice's reaches bob, whose channel has the same name on the wire.
        Assert.Equal(UserNoticeOutcome.Sent, await Commands().SendToUserAsync(new PlayerId(bob), "ping"));
        await bobs.WaitForType(Channel, "ping");
        Assert.Empty(bobs.Of(Channel, "invite"));
        Assert.DoesNotContain(bobs.Inbox(), m => m.GetRawText().Contains(alice, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_client_cannot_send_commands_to_its_channel_or_name_anyone_elses()
    {
        string alice = NewPlayer();
        await using TestClient client = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, alice);
        await client.Join(Channel);

        Assert.False((await client.Publish($"rooms/{Channel}/cmd/notify", """{"cmd":"c1"}""")).IsSuccess);
        Assert.False((await client.Publish($"rooms/$user/{alice}/sys/join", """{"cmd":"c2"}""")).IsSuccess);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task The_channel_is_not_counted_against_the_rooms_a_connection_may_be_in_or_create()
    {
        // The gateway lets a connection be in one room, and a player create one room a minute.
        await using TestClient client = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, NewPlayer());
        Assert.Equal("ok", (await client.Join(Channel)).Status());
        Assert.Equal("ok", (await client.Join($"counter/{Guid.NewGuid():N}")).Status());

        JsonElement second = await client.Join($"counter/{Guid.NewGuid():N}");
        Assert.Equal(("rejected", "too-many-rooms"), (second.Status(), second.Code()));

        // Leaving and joining the channel again is still allowed: it is not a new room to create.
        Assert.Equal("ok", (await client.Request(Channel, "sys/leave")).Status());
        Assert.Equal("ok", (await client.Join(Channel)).Status());
    }

    [Fact]
    public async Task A_kept_notice_is_in_the_history_the_client_asks_its_channel_for()
    {
        string alice = NewPlayer();
        await using TestClient client = await TestClient.ConnectAsync(cluster.WithChannels.MqttUrl, alice);
        await client.Join(Channel);

        Assert.Equal(UserNoticeOutcome.Sent, await Commands().SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }, keep: true));
        JsonElement live = Assert.Single(await client.WaitForType(Channel, "invite"));
        Assert.Equal(1, live.Num("h"));

        JsonElement page = await client.Request(Channel, "sys/history");
        Assert.Equal(("ok", "history", Channel), (page.Status(), page.Code(), page.Str("room")));
        JsonElement kept = Assert.Single(page.GetProperty("events").EnumerateArray());
        Assert.Equal(("invite", 1L, "g1"), (kept.Str("t"), kept.Num("h"), kept.GetProperty("d").Str("game")));
    }
}

/// <summary>A silo with a gateway that has user channels, another gateway that has them, and one that has not.</summary>
public sealed class UserChannelGatewayFixture : IAsyncLifetime
{
    public TestClusterInfo Info { get; } = new();
    public TestNode WithChannels { get; private set; } = null!;
    public TestNode Other { get; private set; } = null!;
    public TestNode WithoutChannels { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        WithChannels = await TestNode.StartSiloWithGateway(Info, primary: true, options =>
        {
            options.UserChannels = true;
            options.MaxRoomsPerConnection = 1;
            options.RoomCreationsPerMinute = 1;
        });
        Other = await TestNode.StartGatewayOnly(Info, options => options.UserChannels = true);
        WithoutChannels = await TestNode.StartGatewayOnly(Info);
    }

    public async Task DisposeAsync()
    {
        await WithoutChannels.DisposeAsync();
        await Other.DisposeAsync();
        await WithChannels.DisposeAsync();
    }
}
