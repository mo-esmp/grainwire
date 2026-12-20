using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using GrainWire.Client;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MqttWire;

namespace GrainWire.Tests;

/// <summary>
/// The limits over all connections of one gateway: <c>MaxConnections</c> and <c>MaxTotalOutgoingBytes</c>, which
/// MqttWire enforces. Each test starts its own cluster, so that nothing else holds a connection or bytes there. The
/// events MqttWire logs (23 a client refused for the connection limit, 24 a connection evicted for the total) tell
/// these limits from a connection's own.
/// </summary>
public class GatewayWideLimitsTests
{
    private const int ConnectionLimitReached = 23;
    private const int ServerOutgoingLimitPassed = 24;

    private static bool IsPresence(JsonElement message, string player, string status) =>
        message.Str("t") == "$presence" && message.GetProperty("d").Str("player") == player && message.GetProperty("d").Str("status") == status;

    [Fact]
    public async Task A_full_gateway_refuses_a_new_client_with_0x97_and_lets_a_returning_one_take_its_place()
    {
        TestClusterInfo info = new();
        LogCapture log = new("MqttWire");
        await using TestNode node = await TestNode.StartSiloWithGateway(info, primary: true, options => options.MaxConnections = 2, log.AddTo);
        using MetricRecorder mqttWire = new(node.App.Services, "MqttWire.Server");
        using MetricRecorder gateway = new(node.App.Services, "GrainWire.Server");
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, "bob");

        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, "carol"));
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, refused.Code);
        Assert.Single(log.Messages(ConnectionLimitReached));

        // The .NET client's first connect is told why, with the reason code, and is not tried again: that is the app's.
        ConnectException clientRefused = await Assert.ThrowsAsync<ConnectException>(() =>
            GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = new Uri(node.MqttUrl), Username = "dave", AccessToken = "token" }));
        Assert.Equal(0x97, clientRefused.ReasonCode);

        // MqttWire refuses these itself. It checks the limit in its admission step, after the gateway's authenticator
        // has let the client in and before the gateway's own admission: so the gateway has authenticated both and
        // refused neither. MqttWire's meter counts both, with the limit as the reason, and the gateway's own counter
        // of refusals has none.
        const string MqttWireRefusals = "mqttwire.server.connection.refusals";
        await WaitUntil(() => mqttWire.Sum(MqttWireRefusals) >= 2, "MqttWire counted the two refusals");
        Assert.Equal(2, mqttWire.Sum(MqttWireRefusals, ("mqttwire.refusal.reason", "connection_limit_reached"), ("mqttwire.reason_code", "quota_exceeded")));
        Assert.Equal(2, mqttWire.Sum(MqttWireRefusals));
        Assert.Empty(gateway.Of("grainwire.gateway.connection.refusals"));

        // A client that comes back with a client id the gateway holds takes that connection's place: the count does
        // not grow, so it is not refused.
        await using TestClient aliceAgain = await TestClient.ConnectAsync(node.MqttUrl, "alice", clientId: alice.ClientId);
        Assert.True(aliceAgain.IsConnected);

        // Once a connection has ended, its place is free.
        await bob.DisposeAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                await using TestClient carol = await TestClient.ConnectAsync(node.MqttUrl, "carol");
                Assert.True(carol.IsConnected);
                break;
            }
            catch (ConnectRefusedException stillFull) when (stillFull.Code == MqttClientConnectResultCode.QuotaExceeded && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
        }
    }

    /// <summary>The example of docs/security.md: a rate limiter on the endpoint bounds how fast clients connect.</summary>
    [Fact]
    public async Task A_rate_limiter_on_the_gateways_endpoint_bounds_how_fast_clients_connect()
    {
        TestClusterInfo info = new();
        await using TestNode node = await TestNode.StartSiloWithGateway(
            info,
            primary: true,
            services: services => services.AddRateLimiter(limiter =>
            {
                limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                limiter.AddFixedWindowLimiter("mqtt-connects", window =>
                {
                    window.PermitLimit = 2;
                    window.Window = TimeSpan.FromMinutes(1);
                });
            }),
            app: app => app.UseRateLimiter(),
            endpoint: endpoint => endpoint.RequireRateLimiting("mqtt-connects"));

        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, "bob");

        // The third WebSocket request of the window is answered by the rate limiter, before MQTT is spoken, with the
        // status it was given; nothing else in the gateway answers a handshake with 429.
        using ClientWebSocket socket = new();
        socket.Options.AddSubProtocol("mqtt");
        socket.Options.CollectHttpResponseDetails = true;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri(node.MqttUrl), timeout.Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, socket.HttpStatusCode);
        Assert.True(alice.IsConnected);
        Assert.True(bob.IsConnected);
    }

    [Fact]
    public async Task Over_the_gateways_total_the_connection_that_holds_the_most_is_disconnected_and_the_readers_get_everything()
    {
        // Two clients stop reading. Each may hold 1 MiB, the default, but the gateway only 1 MiB for all: the two
        // reach the total together while each holds about half its own limit, so it is the total that ends one.
        const int BurstEvents = 100;   // about 200 KB a burst
        TestClusterInfo info = new();
        LogCapture log = new("MqttWire");
        await using TestNode node = await TestNode.StartSiloWithGateway(
            info,
            primary: true,
            options =>
            {
                options.MaxOutgoingQueue = 1_000_000;
                options.MaxTotalOutgoingBytes = options.MaxOutgoingBytes;
            },
            log.AddTo);
        using MetricRecorder mqttWire = new(node.App.Services, "MqttWire.Server");
        string room = $"counter/{Guid.NewGuid():N}";

        // The readers count what they are sent as it arrives and drop the noise, so that the test that makes the load
        // neither scans their inboxes over and over nor keeps every padded event.
        ReaderTally aliceTally = new(room);
        ReaderTally bobTally = new(room);
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        alice.Consume = aliceTally.Consume;
        await using TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, "bob");
        bob.Consume = bobTally.Consume;
        await alice.Join(room);
        await bob.Join(room, create: false);

        using ManualResetEventSlim readAgain = new(false);
        await using MqttWireClient slow1 = await JoinWithoutReading(node, room, "slow1", readAgain);
        await using MqttWireClient slow2 = await JoinWithoutReading(node, room, "slow2", readAgain);
        try
        {
            bool disconnected = false;
            for (int round = 1; round <= 200 && !disconnected; round++)
            {
                JsonElement reply = await alice.Command(room, "burst", new { amount = BurstEvents, pad = 2000 });
                Assert.Equal("ok", reply.Status());

                int expected = round * BurstEvents;
                await WaitUntil(() => aliceTally.Noise >= expected, $"alice was sent {expected} noise events");
                await WaitUntil(() => bobTally.Noise >= expected, $"bob was sent {expected} noise events");
                disconnected = aliceTally.SlowReconnecting;
            }

            Assert.True(disconnected, "neither client that stopped reading was disconnected");
            Assert.NotEmpty(log.Messages(ServerOutgoingLimitPassed));

            // In MqttWire's meter the end of a client that could not keep up has this reason, for the gateway's
            // total as for a connection's own limits; nothing else ended a connection here.
            const string Ends = "mqttwire.server.connection.duration";
            await WaitUntil(() => mqttWire.Count(Ends) >= 1, "MqttWire recorded the end of the disconnected client");
            Assert.All(mqttWire.Of(Ends), end => Assert.Equal("outgoing_limit_passed", end.Tags["mqttwire.close.reason"]));
            Assert.True(alice.IsConnected);
            Assert.True(bob.IsConnected);

            // No event was lost or reordered for the clients that read.
            Assert.Null(aliceTally.Gap);
            Assert.Null(bobTally.Gap);
        }
        finally
        {
            readAgain.Set();
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Not met in time: " + what);
            }

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// What a client that reads has been sent from one room, counted as it arrives (<see cref="TestClient.Consume"/>):
    /// the noise events, which are counted and not kept; the first break in the room's sequence numbers, which start
    /// at 1 and go up by one; and whether a member that stopped reading was reported reconnecting.
    /// </summary>
    private sealed class ReaderTally(string room)
    {
        private readonly Lock _gate = new();
        private long _nextSeq = 1;
        private int _noise;
        private string? _gap;
        private bool _slowReconnecting;

        public int Noise
        {
            get
            {
                lock (_gate)
                {
                    return _noise;
                }
            }
        }

        public string? Gap
        {
            get
            {
                lock (_gate)
                {
                    return _gap;
                }
            }
        }

        public bool SlowReconnecting
        {
            get
            {
                lock (_gate)
                {
                    return _slowReconnecting;
                }
            }
        }

        public bool Consume(JsonElement message)
        {
            if (message.ValueKind != JsonValueKind.Object || message.Str("room") != room)
            {
                return false;
            }

            lock (_gate)
            {
                if (message.TryGetProperty("seq", out JsonElement seq))
                {
                    long value = seq.GetInt64();
                    if (value != _nextSeq)
                    {
                        _gap ??= $"seq {value} came where {_nextSeq} was due";
                    }

                    _nextSeq = value + 1;
                }

                if (IsPresence(message, "slow1", "reconnecting") || IsPresence(message, "slow2", "reconnecting"))
                {
                    _slowReconnecting = true;
                }

                if (message.Str("t") == "noise")
                {
                    _noise++;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// A client that joins the room and then stops reading: its message handler does not return once the room's
    /// events come, and MqttWire's client reads nothing more from its socket until it does.
    /// </summary>
    private static async Task<MqttWireClient> JoinWithoutReading(TestNode node, string room, string player, ManualResetEventSlim readAgain)
    {
        string clientId = TestClient.NewClientId();
        TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MqttWireClient client = new(new MqttWireClientOptions
        {
            Uri = new Uri(node.MqttUrl),
            ClientId = clientId,
            UserName = player,
            Password = "token",
            KeepAlive = TimeSpan.FromMinutes(10),   // nothing but the outgoing limits may end this connection
            OnMessage = (in MqttPublish message) =>
            {
                if (message.Payload.IndexOf("\"t\":\"$reply\""u8) >= 0)
                {
                    joined.TrySetResult();
                }
                else if (message.Payload.IndexOf("\"t\":\"noise\""u8) >= 0)
                {
                    readAgain.Wait();
                }
            },
        });

        Assert.True((await client.ConnectAsync()).IsConnected);
        Assert.True((await client.SubscribeAsync($"clients/{clientId}/inbox", MqttQoS.AtMostOnce)).IsSuccess);
        Assert.True((await client.PublishAsync($"rooms/{room}/sys/join", """{"cmd":"join-1","create":false}"""u8.ToArray(), MqttQoS.AtLeastOnce)).IsSuccess);
        await joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return client;
    }
}
