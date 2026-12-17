using System.Diagnostics;
using System.Text.Json;
using GrainWire.Tests.Support;
using MQTTnet;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// A connection whose token expires is closed with 0xA0 and comes back with a fresh token, keeping its seat; one
/// whose token has expired already is refused. Real MQTT clients against the shared cluster, whose two silos'
/// gateways take tokens that expire (<see cref="ExpiringAuthenticator"/>).
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class GatewayExpiryTests(GatewayClusterFixture cluster)
{
    private const string Meter = "GrainWire.Server";

    private static string NewRoom() => $"counter/{Guid.NewGuid():N}";

    private static bool IsPresence(JsonElement message, string player, string status) =>
        message.Str("t") == "$presence" && message.GetProperty("d").Str("player") == player && message.GetProperty("d").Str("status") == status;

    private static Action<MqttClientOptionsBuilder> WithToken(string player, string token) => options => options.WithCredentials(player, token);

    [Fact]
    public async Task A_connection_whose_token_expires_is_closed_with_0xA0_and_keeps_its_seat_when_it_comes_back()
    {
        string room = NewRoom();
        using MetricRecorder recorder = new(cluster.NodeA.App.Services, Meter);
        await using TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob");
        Stopwatch connected = Stopwatch.StartNew();
        TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", configure: WithToken("alice", ExpiringAuthenticator.Token(2_000)));
        await alice.Join(room);
        await bob.Join(room, create: false);
        await alice.Command(room, "add", new { amount = 3 });

        await Until(() => alice.DisconnectReason is not null, "alice's token expires");

        // Never before the expiry, which is 2 s after the authenticator saw the token.
        Assert.True(connected.Elapsed >= TimeSpan.FromSeconds(2), $"Closed after {connected.Elapsed}.");
        Assert.Equal(MqttClientDisconnectReason.MaximumConnectTime, alice.DisconnectReason);
        Assert.Equal("The token has expired.", alice.DisconnectReasonString);
        await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "reconnecting")));
        await Until(() => recorder.Sum("grainwire.gateway.connections.expired") == 1, "the expired connection is counted");
        await alice.DisposeAsync();

        // The same tab, with a fresh token, rejoins its room within the grace period and is still its owner.
        await using TestClient again = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", clientId: alice.ClientId, configure: WithToken("alice", ExpiringAuthenticator.Token(60_000)));
        JsonElement rejoined = await again.Join(room, create: false);
        Assert.Equal(("ok", "joined"), (rejoined.Status(), rejoined.Code()));
        JsonElement snapshot = Assert.Single(again.Of(room, "$snapshot"));
        Assert.Equal("owner", snapshot.GetProperty("you").Str("role"));
        Assert.Equal(3, snapshot.GetProperty("d").Num("value"));
        await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "online")));
        Assert.DoesNotContain(bob.Inbox(), m => IsPresence(m, "alice", "left"));
        Assert.True(again.IsConnected);
    }

    [Fact]
    public async Task A_token_that_has_already_expired_is_refused()
    {
        using MetricRecorder recorder = new(cluster.NodeA.App.Services, Meter);

        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() =>
            TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", configure: WithToken("alice", ExpiringAuthenticator.Token(-1))));

        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, refused.Code);
        Assert.Equal("The token has expired.", refused.Reason);
        Assert.Equal(1, recorder.Count("grainwire.gateway.connection.refusals", ("grainwire.refusal.reason", "token_expired")));
        Assert.Equal(0, recorder.Sum("grainwire.gateway.connections.expired"));
    }

    [Fact]
    public async Task A_connection_without_an_expiry_stays_open()
    {
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient early = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "carol", configure: WithToken("carol", ExpiringAuthenticator.Token(300)));

        // Past the other connection's expiry and the whole spread.
        await Until(() => early.DisconnectReason is not null, "carol's token expires");
        await Task.Delay(300);

        Assert.True(alice.IsConnected);
        Assert.Null(alice.DisconnectReason);
    }
}
