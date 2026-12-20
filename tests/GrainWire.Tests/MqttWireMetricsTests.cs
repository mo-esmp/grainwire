using GrainWire.Server;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// What MqttWire's server reports through its meter <c>MqttWire.Server</c> in a host of the gateway: the open
/// connections, their ends and refusals, the messages and the bytes. GrainWire leaves these numbers to MqttWire and
/// does not repeat them, so these tests hold what <c>docs/metrics.md</c> says of them: that a GrainWire host reports
/// them, and how they read beside the gateway's own.
/// </summary>
public sealed class MqttWireMetricsTests(GatewayMetricsFixture fixture) : IClassFixture<GatewayMetricsFixture>
{
    private const string Meter = "MqttWire.Server";
    private const string Active = "mqttwire.server.connection.active";
    private const string Away = "mqttwire.server.session.away";
    private const string Duration = "mqttwire.server.connection.duration";
    private const string Refusals = "mqttwire.server.connection.refusals";
    private const string Messages = "mqttwire.server.messages";
    private const string Bytes = "mqttwire.server.network.io";
    private const string QueueLength = "mqttwire.server.queue.length";
    private const string QueueSize = "mqttwire.server.queue.size";
    private const string CloseReasonTag = "mqttwire.close.reason";
    private const string RefusalReasonTag = "mqttwire.refusal.reason";
    private const string ReasonCodeTag = "mqttwire.reason_code";
    private const string DirectionTag = "network.io.direction";

    private const string GatewayMeter = "GrainWire.Server";
    private const string GatewayRefusals = "grainwire.gateway.connection.refusals";
    private const string GatewayExpired = "grainwire.gateway.connections.expired";
    private const string GatewayReasonTag = "grainwire.refusal.reason";

    // Longer than MqttWire gives an authentication: 10 seconds, and up to 2 more until its sweep finds it.
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(40);

    private static string NewPlayer() => "p" + Guid.NewGuid().ToString("N");

    /// <summary>What an observable instrument reports now, summed over the measurements with these tags.</summary>
    private static double Now(MetricRecorder recorder, string instrument, params (string Key, string Value)[] tags)
    {
        recorder.Observe();
        return recorder.Sum(instrument, tags);
    }

    private static Task UntilNoneOpen(MetricRecorder recorder) =>
        Until(() => Now(recorder, Active) == 0, "the host's connections to end");

    /// <summary>
    /// A recorder of MqttWire's meter that starts once no connection of an earlier test of this class is open on the
    /// host. A connection's end is recorded before it leaves the open ones, so the recorder hears nothing of them.
    /// </summary>
    private static async Task<MetricRecorder> RecordOnceNoneOpen(TestNode node)
    {
        using (MetricRecorder earlier = new(node.App.Services, Meter))
        {
            await UntilNoneOpen(earlier);
        }

        return new MetricRecorder(node.App.Services, Meter);
    }

    [Fact]
    public void A_gateways_host_reports_the_eight_instruments_of_MqttWires_meter()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);

        Assert.Equal(
            [Active, Duration, Refusals, Messages, Bytes, QueueLength, QueueSize, Away],
            recorder.Published.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task A_connection_shows_as_open_and_its_end_shows_once_with_its_reason()
    {
        TestNode node = fixture.Burst;
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);

        TestClient client = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        Assert.Equal(1, Now(recorder, Active));
        Assert.Empty(recorder.Of(Duration));

        await client.DisposeAsync();
        await Until(() => recorder.Count(Duration) >= 1, "the end of the connection to be recorded");
        await UntilNoneOpen(recorder);

        // One value, the time the connection lasted, and the reason is the only tag: no client id, no player. The
        // reason is the client's DISCONNECT. MQTTnet's client closes its socket right behind that packet, and in one
        // run of some hundred the server saw the socket end first, so that reason is accepted too; the ends the
        // gateway causes have their own tests below, with one reason each.
        Measured end = Assert.Single(recorder.Of(Duration));
        Assert.Contains(end.Tags[CloseReasonTag], new[] { "client_disconnected", "connection_lost" });
        Assert.Equal([CloseReasonTag], end.Tags.Keys);
        Assert.InRange(end.Value, 0, 15);

        // The gateway keeps no MQTT session, so none is ever away.
        Assert.Equal(0, Now(recorder, Away));
    }

    [Fact]
    public async Task A_connection_to_one_host_is_not_in_the_numbers_of_another_host_of_the_process()
    {
        using MetricRecorder here = await RecordOnceNoneOpen(fixture.Burst);
        using MetricRecorder other = await RecordOnceNoneOpen(fixture.Node);

        await using TestClient client = await TestClient.ConnectAsync(fixture.Burst.MqttUrl, NewPlayer());

        Assert.Equal(1, Now(here, Active));
        Assert.Equal(0, Now(other, Active));
    }

    [Fact]
    public async Task Each_connection_the_gateway_refuses_is_in_MqttWires_refusals_as_refused_by_the_host_with_its_reason_code()
    {
        TestNode node = fixture.Node;
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        using MetricRecorder gateway = new(node.App.Services, GatewayMeter);

        // A client id the gateway does not accept; an authenticator that says no, and one that throws.
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, NewPlayer(), clientId: "short"));
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, "deny-" + NewPlayer()));
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, "throw-" + NewPlayer()));

        // Another player asks for a client id that is in use, and the same player opens a second connection.
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, NewPlayer(), clientId: alice.ClientId));
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, alice.Player));

        await Until(() => recorder.Count(Refusals) >= 5 && gateway.Count(GatewayRefusals) >= 5, "the five refusals to be counted by both meters");

        // The gateway's meter says which rule refused; MqttWire's says the host did, and the code the client was told.
        foreach ((string gatewayReason, string reasonCode, int connections) in new[]
        {
            ("bad_client_id", "client_identifier_not_valid", 2),
            ("client_id_in_use", "client_identifier_not_valid", 2),
            ("authentication_failed", "bad_user_name_or_password", 1),
            ("authenticator_error", "server_unavailable", 1),
            ("too_many_connections", "quota_exceeded", 1),
        })
        {
            Assert.Equal(1, gateway.Sum(GatewayRefusals, (GatewayReasonTag, gatewayReason)));
            Assert.Equal(connections, recorder.Sum(Refusals, (RefusalReasonTag, "refused_by_host"), (ReasonCodeTag, reasonCode)));
        }

        Assert.Equal(5, recorder.Sum(Refusals));
        Assert.Equal(5, gateway.Sum(GatewayRefusals));
        Assert.All(recorder.Of(Refusals), m => Assert.Equal([ReasonCodeTag, RefusalReasonTag], m.Tags.Keys.Order(StringComparer.Ordinal)));

        // A refused connection was never open, and has no end.
        Assert.Empty(recorder.Of(Duration));
    }

    /// <summary>
    /// An authenticator that does not take its token answers after MqttWire has stopped waiting: the client left, or
    /// the 10 seconds MqttWire gives an authentication had passed. MqttWire has decided by then, a timeout it counts or
    /// a client that went, which is in no metric, so the gateway counts nothing for the late answer, whatever it is:
    /// the two meters would otherwise differ for good.
    /// </summary>
    [Theory]
    [InlineData(true, "deny-")]
    [InlineData(true, "throw-")]
    [InlineData(true, "accept-")]
    [InlineData(false, "deny-")]
    public async Task An_answer_the_authenticator_gives_after_MqttWire_stopped_waiting_is_not_a_refusal_of_the_gateways(bool clientLeaves, string answer)
    {
        TestNode node = fixture.Node;
        MetricsTestAuthenticator authenticator = Assert.IsType<MetricsTestAuthenticator>(node.App.Services.GetRequiredService<IConnectionAuthenticator>());
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        using MetricRecorder gateway = new(node.App.Services, GatewayMeter);
        string player = answer + NewPlayer();
        HeldAuthentication held = authenticator.Hold(player);
        try
        {
            // The client gives up after a second, or waits for longer than MqttWire does.
            TimeSpan patience = TimeSpan.FromSeconds(clientLeaves ? 1 : 40);
            Task connect = Assert.ThrowsAnyAsync<Exception>(() => TestClient.ConnectAsync(node.MqttUrl, player, configure: options => options.WithTimeout(patience)));
            await held.Cancelled.WaitAsync(s_deadline);
            await connect.WaitAsync(s_deadline);
            if (!clientLeaves)
            {
                await Until(() => recorder.Count(Refusals) >= 1, "MqttWire to count the authentication that timed out");
            }
        }
        finally
        {
            held.Release();
        }

        // The late answer is handled as the authenticator returns: give a count of it the time to arrive. A right
        // result does not depend on this wait.
        await held.Answered.WaitAsync(s_deadline);
        await Task.Delay(200);
        Assert.Empty(gateway.Of(GatewayRefusals));
        Assert.Equal(clientLeaves ? 0 : 1, recorder.Sum(Refusals, (RefusalReasonTag, "authentication_timed_out"), (ReasonCodeTag, "server_unavailable")));
        Assert.Equal(clientLeaves ? 0 : 1, recorder.Sum(Refusals));
        Assert.Equal(0, Now(recorder, Active));
    }

    [Fact]
    public async Task A_connect_with_a_token_that_has_expired_is_in_both_meters_as_a_refusal()
    {
        TestNode node = fixture.Expiring;
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        using MetricRecorder gateway = new(node.App.Services, GatewayMeter);
        string player = NewPlayer();

        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(
            node.MqttUrl, player, configure: options => options.WithCredentials(player, ExpiringAuthenticator.Token(-1000))));

        await Until(() => recorder.Count(Refusals) >= 1 && gateway.Count(GatewayRefusals) >= 1, "the refusal to be counted by both meters");
        Assert.Equal(1, gateway.Sum(GatewayRefusals, (GatewayReasonTag, "token_expired")));
        Assert.Equal(1, recorder.Sum(Refusals, (RefusalReasonTag, "refused_by_host"), (ReasonCodeTag, "bad_user_name_or_password")));
        Assert.Equal(1, recorder.Sum(Refusals));
    }

    [Fact]
    public async Task A_connection_the_gateway_closes_for_its_expired_token_ends_as_closed_by_the_host()
    {
        TestNode node = fixture.Expiring;
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        using MetricRecorder gateway = new(node.App.Services, GatewayMeter);
        string player = NewPlayer();

        await using TestClient client = await TestClient.ConnectAsync(
            node.MqttUrl, player, configure: options => options.WithCredentials(player, ExpiringAuthenticator.Token(300)));
        await Until(() => client.DisconnectReason is not null, "the token to expire");
        Assert.Equal(MqttClientDisconnectReason.MaximumConnectTime, client.DisconnectReason);

        await Until(() => recorder.Count(Duration) >= 1 && gateway.Sum(GatewayExpired) >= 1, "the end to be counted by both meters");
        Assert.Equal("closed_by_host", Assert.Single(recorder.Of(Duration)).Tags[CloseReasonTag]);
        Assert.Equal(1, gateway.Sum(GatewayExpired));
    }

    /// <summary>
    /// A message over <c>MaxOutgoingBytes</c> ends the connection it is for with 0x95 either way, and the reason says
    /// who refused it: the gateway closes the connection itself for an event, and never hands it to MqttWire; a reply
    /// it hands over, and MqttWire refuses it.
    /// </summary>
    [Theory]
    [InlineData("burst", """{"amount":1,"pad":1100000}""", "closed_by_host")]
    [InlineData("blob", """{"size":1100000}""", "message_too_large_to_send")]
    public async Task A_connection_that_is_sent_a_message_over_MaxOutgoingBytes_ends_with_the_reason_of_who_refused_it(string command, string data, string reason)
    {
        TestNode node = fixture.Burst;   // 1 MiB, the default
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        string room = $"gwmetrics/{Guid.NewGuid():N}";
        await using TestClient client = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        await client.Join(room);

        // An event, or a reply, of about 1.1 MB for the member who asked for it.
        string body = "{\"cmd\":\"big\"" + (command == "burst" ? ",\"noreply\":true" : "") + ",\"d\":" + data + "}";
        Assert.True((await client.Publish($"rooms/{room}/cmd/{command}", body)).IsSuccess);
        await Until(() => recorder.Count(Duration) >= 1, "the end of the connection to be recorded");

        Assert.Equal(reason, Assert.Single(recorder.Of(Duration)).Tags[CloseReasonTag]);
    }

    [Fact]
    public async Task The_messages_and_bytes_of_a_join_and_a_command_are_counted_in_both_directions()
    {
        TestNode node = fixture.Burst;
        using MetricRecorder recorder = await RecordOnceNoneOpen(node);
        (string, string) received = (DirectionTag, "receive");
        (string, string) sent = (DirectionTag, "transmit");
        double messagesIn = Now(recorder, Messages, received);
        double messagesOut = Now(recorder, Messages, sent);
        double bytesIn = Now(recorder, Bytes, received);
        double bytesOut = Now(recorder, Bytes, sent);

        string room = $"gwmetrics/{Guid.NewGuid():N}";
        await using TestClient client = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        await client.Join(room);
        Assert.Equal("ok", (await client.Command(room, "add", new { amount = 1 })).Status());
        await client.WaitForType(room, "changed");

        // Every message of the client's inbox is one PUBLISH the server sent, and its two requests are the two it received.
        await Until(() => Now(recorder, Messages, sent) - messagesOut == client.Inbox().Count, "every message the client received to be counted as sent");
        Assert.True(client.Inbox().Count >= 4, "a snapshot, two replies and an event");
        Assert.Equal(2, Now(recorder, Messages, received) - messagesIn);

        // The bytes are those of every MQTT packet, so more than the payloads the client was sent or sent itself.
        Assert.True(Now(recorder, Bytes, sent) - bytesOut > client.Inbox().Sum(message => message.GetRawText().Length));
        Assert.True(Now(recorder, Bytes, received) - bytesIn > 0);
        Assert.All(recorder.Of(Messages).Concat(recorder.Of(Bytes)), m => Assert.Equal([DirectionTag], m.Tags.Keys));
    }

    [Fact]
    public async Task What_waits_to_be_written_is_reported_once_MqttWires_sweep_has_found_the_listener()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);

        // The sweep adds the queues up every 2 seconds, and reports nothing before its first round with a listener.
        await Until(() => Now(recorder, QueueLength) >= 0 && recorder.Count(QueueLength) == 1 && recorder.Count(QueueSize) == 1,
            "the queues to be reported");
        Assert.Equal(0, recorder.Sum(QueueLength));
        Assert.Equal(0, recorder.Sum(QueueSize));
        Assert.All(recorder.Of(QueueLength).Concat(recorder.Of(QueueSize)), m => Assert.Empty(m.Tags));
    }
}
