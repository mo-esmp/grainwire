using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using GrainWire.Server;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MqttWire.Server;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>A room type of its own, so that no other test of the assembly adds to the numbers of these tests.</summary>
[RoomType("gwmetrics")]
public sealed class GatewayMetricsRoom : CounterRoomBase;

/// <summary>
/// An authenticator that refuses a player whose name starts with <c>deny-</c> and throws for one whose name starts
/// with <c>throw-</c>. A player a test holds (<see cref="Hold"/>) gets no answer until the test lets the call go,
/// whatever happens to the call's token meanwhile, as with an authenticator that awaits work it cannot cancel.
/// </summary>
public sealed class MetricsTestAuthenticator : IConnectionAuthenticator
{
    private readonly ConcurrentDictionary<string, HeldAuthentication> _held = new(StringComparer.Ordinal);

    /// <summary>Makes the authenticator hold the connect of this player until the test lets it go, and then answer as the name says.</summary>
    public HeldAuthentication Hold(string player)
    {
        HeldAuthentication held = new();
        _held[player] = held;
        return held;
    }

    public ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken)
    {
        string name = context.UserName ?? string.Empty;
        return _held.TryGetValue(name, out HeldAuthentication? held)
            ? held.RunAsync(() => Answer(name), cancellationToken)
            : ValueTask.FromResult(Answer(name));
    }

    private static AuthenticationResult Answer(string name)
    {
        if (name.Contains("throw-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Simulated authenticator failure.");
        }

        return name.Contains("deny-", StringComparison.Ordinal)
            ? AuthenticationResult.Fail("denied")
            : AuthenticationResult.Success(new PlayerId(name));
    }
}

/// <summary>One call of the <see cref="MetricsTestAuthenticator"/> that waits for the test and not for its token.</summary>
public sealed class HeldAuthentication
{
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the call's token is cancelled: MqttWire no longer waits for the answer.</summary>
    public Task Cancelled => _cancelled.Task;

    /// <summary>Completes when the authenticator has gone on after <see cref="Release"/> and is about to answer.</summary>
    public Task Answered => _answered.Task;

    /// <summary>Lets the authenticator go on.</summary>
    public void Release() => _released.TrySetResult();

    internal async ValueTask<AuthenticationResult> RunAsync(Func<AuthenticationResult> answer, CancellationToken cancellationToken)
    {
        // Not bounded here: the test that holds the call lets it go in a finally.
        using CancellationTokenRegistration registration = cancellationToken.Register(() => _cancelled.TrySetResult());
        await _released.Task;
        _answered.TrySetResult();
        return answer();
    }
}

/// <summary>
/// Two silos of their own, each with a gateway. <see cref="Node"/> has tight limits (one connection per player, one
/// room per connection, one request that waits, one room creation a minute); <see cref="Burst"/> lets a connection
/// send two requests and no more; <see cref="Expiring"/> takes tokens that expire (<see cref="ExpiringAuthenticator"/>)
/// and closes a connection exactly at its expiry, with no spread.
/// </summary>
public sealed class GatewayMetricsFixture : IAsyncLifetime
{
    public TestNode Node { get; private set; } = null!;

    public TestNode Burst { get; private set; } = null!;

    public TestNode Expiring { get; private set; } = null!;

    public JoinGate Gate { get; } = new();

    public async Task InitializeAsync()
    {
        Node = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            options =>
            {
                options.MaxPendingRequests = 1;
                options.MaxRoomsPerConnection = 1;
                options.MaxConnectionsPerPlayer = 1;
                options.RoomCreationsPerMinute = 1;
            },
            services =>
            {
                services.AddSingleton<IConnectionAuthenticator, MetricsTestAuthenticator>();
                services.AddSingleton<IOutgoingGrainCallFilter>(Gate);
            });
        Burst = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            options =>
            {
                options.CommandBurst = 2;
                options.CommandsPerSecond = 0.001;
            });
        Expiring = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            options => options.ExpirySpread = TimeSpan.Zero,
            services => services.AddSingleton<IConnectionAuthenticator, ExpiringAuthenticator>());
    }

    public async Task DisposeAsync()
    {
        await Expiring.DisposeAsync();
        await Burst.DisposeAsync();
        await Node.DisposeAsync();
    }
}

/// <summary>What the gateway reports through the meter <c>GrainWire.Server</c>, as clients make it happen.</summary>
public sealed class GatewayMetricsTests(GatewayMetricsFixture fixture) : IClassFixture<GatewayMetricsFixture>
{
    private const string Meter = "GrainWire.Server";
    private const string Duration = "grainwire.gateway.request.duration";
    private const string Wait = "grainwire.gateway.request.wait";
    private const string Refusals = "grainwire.gateway.request.refusals";
    private const string ConnectionRefusals = "grainwire.gateway.connection.refusals";
    private const string Deliveries = "grainwire.gateway.deliveries";
    private const string Expired = "grainwire.gateway.connections.expired";
    private const string TypeTag = "grainwire.room.type";
    private const string KindTag = "grainwire.request.kind";
    private const string OutcomeTag = "grainwire.outcome";
    private const string ReasonTag = "grainwire.refusal.reason";
    private const string RoomType = "gwmetrics";

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private static string NewRoom() => $"{RoomType}/{Guid.NewGuid():N}";

    private static string NewPlayer() => "p" + Guid.NewGuid().ToString("N");

    private static string Body(bool noReply, string extra = "") =>
        "{\"cmd\":\"" + Guid.NewGuid().ToString("N") + "\"" + (noReply ? ",\"noreply\":true" : "") + extra + "}";

    /// <summary>One row for each reason of the table of refusals, with and without <c>noreply</c>.</summary>
    public static TheoryData<string, string, bool, bool> RefusalRows()
    {
        TheoryData<string, string, bool, bool> rows = [];
        foreach ((string scenario, string reason, bool letIn) in new (string, string, bool)[]
        {
            ("retained", "retained", false),
            ("bad_topic", "bad_topic", false),
            ("rate_limited", "rate_limited", false),
            ("too_many_requests", "too_many_requests", false),
            ("not_a_json_object", "bad_payload", false),
            ("bad_history_number", "bad_payload", true),
            ("unknown_room_type", "unknown_room_type", true),
            ("unknown_system_command", "unknown_command", true),
            ("command_not_joined", "not_joined", true),
            ("sync_not_joined", "not_joined", true),
            ("history_not_joined", "not_joined", true),
            ("too_many_rooms", "too_many_rooms", true),
            ("creation_limited", "creation_limited", true),
        })
        {
            rows.Add(scenario, reason, letIn, false);
            rows.Add(scenario, reason, letIn, true);
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(RefusalRows))]
    public async Task Every_refusal_has_its_reason_and_a_duration_only_where_the_request_was_let_in(string scenario, string reason, bool letIn, bool noReply)
    {
        TestNode node = scenario == "rate_limited" ? fixture.Burst : fixture.Node;
        using MetricRecorder recorder = new(node.App.Services, Meter);
        await using TestClient client = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        string room = NewRoom();

        // The requests the scenario lets in, the refused one included when it is let in, and the last one's tags.
        int expectedDurations;
        (string Type, string Kind)? last = null;
        switch (scenario)
        {
            case "retained":
                expectedDurations = 0;
                await client.Publish($"rooms/{room}/cmd/add", Body(noReply), retain: true);
                break;
            case "bad_topic":
                expectedDurations = 0;
                await client.Publish("rooms/not-a-room-topic", Body(noReply));
                break;
            case "rate_limited":
                // Two requests fit the bucket and are refused by the room's turn (the connection is in no room).
                expectedDurations = 2;
                for (int i = 0; i < 3; i++)
                {
                    await client.Publish($"rooms/{room}/cmd/add", Body(noReply));
                }

                break;
            case "too_many_requests":
                // One request is running and one waits behind it: the third is one too many.
                expectedDurations = 3;
                await client.Join(room);
                await client.Publish($"rooms/{room}/cmd/slow", Body(noReply, ",\"d\":{\"ms\":500}"));
                await client.Publish($"rooms/{room}/cmd/add", Body(noReply, ",\"d\":{\"amount\":1}"));
                await client.Publish($"rooms/{room}/cmd/add", Body(noReply, ",\"d\":{\"amount\":1}"));
                break;
            case "not_a_json_object":
                expectedDurations = 0;
                await client.Publish($"rooms/{room}/cmd/add", noReply ? "\"noreply\"" : "[1,2]");
                break;
            case "bad_history_number":
                expectedDurations = 1;
                last = (RoomType, "history");
                await client.Publish($"rooms/{room}/sys/history", Body(noReply, ",\"before\":\"x\""));
                break;
            case "unknown_room_type":
                expectedDurations = 1;
                last = ("_OTHER", "command");
                await client.Publish($"rooms/nosuchtype/{Guid.NewGuid():N}/cmd/add", Body(noReply));
                break;
            case "unknown_system_command":
                expectedDurations = 1;
                last = (RoomType, "_OTHER");
                await client.Publish($"rooms/{room}/sys/bogus", Body(noReply));
                break;
            case "command_not_joined":
                expectedDurations = 1;
                last = (RoomType, "command");
                await client.Publish($"rooms/{room}/cmd/add", Body(noReply));
                break;
            case "sync_not_joined":
                expectedDurations = 1;
                last = (RoomType, "sync");
                await client.Publish($"rooms/{room}/sys/sync", Body(noReply));
                break;
            case "history_not_joined":
                expectedDurations = 1;
                last = (RoomType, "history");
                await client.Publish($"rooms/{room}/sys/history", Body(noReply));
                break;
            case "too_many_rooms":
                expectedDurations = 2;
                last = (RoomType, "join");
                await client.Join(room);
                await client.Publish($"rooms/{NewRoom()}/sys/join", Body(noReply, ",\"create\":true"));
                break;
            case "creation_limited":
                // The player's one creation of the minute goes to the first room; the second does not exist.
                expectedDurations = 3;
                last = (RoomType, "join");
                await client.Join(room);
                await client.Request(room, "sys/leave");
                await client.Publish($"rooms/{NewRoom()}/sys/join", Body(noReply, ",\"create\":true"));
                break;
            default:
                throw new InvalidOperationException(scenario);
        }

        await Until(() => recorder.Count(Refusals, (ReasonTag, reason)) >= 1, "the refusal");
        await Until(() => recorder.Count(Duration) >= expectedDurations && recorder.Count(Wait) >= expectedDurations, "the requests that were let in to be measured");

        // The refused request counted once, whether or not it asked for a reply.
        Assert.Equal(1, recorder.Count(Refusals, (ReasonTag, reason)));
        Assert.Equal(expectedDurations, recorder.Count(Duration));
        Assert.Equal(expectedDurations, recorder.Count(Wait));
        Assert.Equal(letIn, last is not null);
        if (last is { } tags)
        {
            Assert.Equal(1, recorder.Count(Duration, (TypeTag, tags.Type), (KindTag, tags.Kind), (OutcomeTag, "rejected")));
        }

        // The reasons carry no other tag.
        Assert.All(recorder.Of(Refusals), m => Assert.Equal([ReasonTag], m.Tags.Keys));
    }

    [Fact]
    public async Task A_request_is_timed_once_with_its_kind_and_outcome()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);
        await using TestClient client = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        string room = NewRoom();

        Assert.Equal("ok", (await client.Join(room)).Status());
        Assert.Equal("ok", (await client.Command(room, "add", new { amount = 1 })).Status());
        Assert.Equal("rejected", (await client.Command(room, "add-then-reject", new { amount = 1 })).Status());
        Assert.Equal("error", (await client.Command(room, "add-then-throw", new { amount = 1 })).Status());
        Assert.Equal("ok", (await client.Request(room, "sys/sync", new() { ["seq"] = 0 })).Status());
        Assert.Equal("ok", (await client.Request(room, "sys/history")).Status());
        Assert.Equal("ok", (await client.Request(room, "sys/leave")).Status());

        await Until(() => recorder.Count(Duration) >= 7 && recorder.Count(Wait) >= 7, "seven requests to be measured");

        // A moment for a request that was measured twice, which would show as an eighth.
        await Task.Delay(100);
        Assert.Equal(7, recorder.Count(Duration));
        Assert.Equal(7, recorder.Count(Wait));
        foreach ((string kind, string outcome) in new[]
        {
            ("join", "ok"), ("command", "ok"), ("command", "rejected"), ("command", "error"),
            ("sync", "ok"), ("history", "ok"), ("leave", "ok"),
        })
        {
            Assert.Equal(1, recorder.Count(Duration, (TypeTag, RoomType), (KindTag, kind), (OutcomeTag, outcome)));
        }

        Assert.Equal(7, recorder.Count(Wait, (TypeTag, RoomType)));
        Assert.All(recorder.Of(Duration), m => Assert.True(m.Value >= 0));
        Assert.All(recorder.Of(Wait), m => Assert.True(m.Value >= 0));
    }

    [Fact]
    public async Task An_unknown_room_type_and_an_unknown_system_command_are_reported_as_OTHER()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);
        await using TestClient client = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        string room = NewRoom();
        string unknownType = "nosuchtype" + Guid.NewGuid().ToString("N")[..8];

        Assert.Equal("unknown-room-type", (await client.Command($"{unknownType}/{Guid.NewGuid():N}", "add")).Code());
        Assert.Equal("unknown-command", (await client.Request(room, "sys/bogus")).Code());
        await Until(() => recorder.Count(Duration) >= 2 && recorder.Count(Wait) >= 2, "two requests to be measured");

        Assert.Equal(1, recorder.Count(Duration, (TypeTag, "_OTHER"), (KindTag, "command"), (OutcomeTag, "rejected")));
        Assert.Equal(1, recorder.Count(Duration, (TypeTag, RoomType), (KindTag, "_OTHER"), (OutcomeTag, "rejected")));
        Assert.Equal(1, recorder.Count(Wait, (TypeTag, "_OTHER")));

        // What the client chose is in no tag, and neither is the id of the room.
        string[] roomId = [room[(RoomType.Length + 1)..]];
        foreach (string instrument in recorder.Published)
        {
            foreach (Measured measured in recorder.Of(instrument))
            {
                Assert.DoesNotContain(measured.Tags.Values, value => value is not null && (value.Contains(unknownType, StringComparison.Ordinal)
                    || value.Contains(roomId[0], StringComparison.Ordinal) || value.Contains(client.Player, StringComparison.Ordinal)
                    || value.Contains(client.ClientId, StringComparison.Ordinal)));
            }
        }
    }

    [Fact]
    public async Task A_request_behind_a_slow_one_of_its_connection_shows_in_the_wait()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);
        await using TestClient client = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        string room = NewRoom();
        await client.Join(room);

        await client.Publish($"rooms/{room}/cmd/slow", Body(noReply: true, ",\"d\":{\"ms\":500}"));
        Assert.Equal("ok", (await client.Command(room, "add", new { amount = 1 })).Status());
        await Until(() => recorder.Count(Wait) >= 3 && recorder.Count(Duration) >= 3, "the join, the slow command and the add to be measured");

        // The add was sent right behind the slow one: it waited for it. The others did not wait for anything of note.
        double[] waits = [.. recorder.Of(Wait).Select(m => m.Value).Order()];
        Assert.True(waits[^1] >= 0.4, $"the longest wait was {waits[^1]} s");
        Assert.Equal(1, waits.Count(wait => wait >= 0.4));

        // The wait is a part of the time the request took: the slow command and the add behind it both took 0.4 s or more.
        Assert.Equal(2, recorder.Of(Duration).Count(m => m.Value >= 0.4 && m.Tags[KindTag] == "command"));
    }

    [Fact]
    public async Task Each_refused_connection_has_its_reason()
    {
        TestNode node = fixture.Node;
        using MetricRecorder recorder = new(node.App.Services, Meter);

        // The client id is not one the gateway accepts.
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, NewPlayer(), clientId: "short"));

        // The authenticator says no, and throws.
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, "deny-" + NewPlayer()));
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, "throw-" + NewPlayer()));

        // Another player asks for a client id that is in use, and the same player opens a second connection.
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, NewPlayer(), clientId: alice.ClientId));
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(node.MqttUrl, alice.Player));

        foreach (string reason in new[] { "bad_client_id", "authentication_failed", "authenticator_error", "client_id_in_use", "too_many_connections" })
        {
            await Until(() => recorder.Count(ConnectionRefusals, (ReasonTag, reason)) >= 1, reason);
            Assert.Equal(1, recorder.Count(ConnectionRefusals, (ReasonTag, reason)));
        }

        // Nothing else: the connection that was accepted is not a refusal.
        Assert.Equal(5, recorder.Count(ConnectionRefusals));
        Assert.All(recorder.Of(ConnectionRefusals), m => Assert.Equal([ReasonTag], m.Tags.Keys));
    }

    [Theory]
    [InlineData("too_many_connections")]
    [InlineData("client_id_in_use")]
    public async Task A_listener_that_is_slow_with_one_players_refusal_does_not_hold_up_other_connections(string refusedFor)
    {
        TestNode node = fixture.Node;
        IMeterFactory factory = node.App.Services.GetRequiredService<IMeterFactory>();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        int refusals = 0;
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == ConnectionRefusals && ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            // Only the first: bob may be refused too while his old connection is being closed.
            if (Interlocked.Increment(ref refusals) == 1)
            {
                reached.TrySetResult();
                release.Wait(s_limit * 2);
            }
        });
        listener.Start();

        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, NewPlayer());
        Task<ConnectRefusedException> refused = Assert.ThrowsAsync<ConnectRefusedException>(
            () => TestClient.ConnectAsync(node.MqttUrl, refusedFor == "client_id_in_use" ? NewPlayer() : alice.Player,
                clientId: refusedFor == "client_id_in_use" ? alice.ClientId : null));
        try
        {
            await reached.Task.WaitAsync(s_limit);

            // The listener still has that refusal. Alice's client is told all the same, and bob's only slot is given
            // back and taken again, which needs the gateway's lock and MqttWire's.
            await refused.WaitAsync(s_limit);
            await bob.DisposeAsync();
            await using TestClient again = await ConnectOnceFree(node, bob.Player).WaitAsync(s_limit);
            Assert.True(again.IsConnected);
        }
        finally
        {
            release.Set();
        }
    }

    private static Action<MqttClientOptionsBuilder> WithToken(string player, string token) => options => options.WithCredentials(player, token);

    /// <summary>
    /// A listener runs inside the call that measures. The gateway's own count of expired connections is made after
    /// the close, on another thread; MqttWire records the end of a connection inside the close itself, so the gateway
    /// does not close on its one expiry timer.
    /// </summary>
    [Theory]
    [InlineData(Meter, Expired)]
    [InlineData("MqttWire.Server", "mqttwire.server.connection.duration")]
    public async Task A_listener_that_is_slow_with_one_expired_connection_does_not_hold_up_the_close_of_the_next(string meter, string instrument)
    {
        TestNode node = fixture.Expiring;
        IMeterFactory factory = node.App.Services.GetRequiredService<IMeterFactory>();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        int measurements = 0;
        void Hold()
        {
            // Only the first: the second connection's end is measured too, on a thread of its own.
            if (Interlocked.Increment(ref measurements) == 1)
            {
                reached.TrySetResult();
                release.Wait(s_limit * 2);
            }
        }

        using MeterListener listener = new();
        listener.InstrumentPublished = (published, l) =>
        {
            if (published.Meter.Name == meter && published.Name == instrument && ReferenceEquals(published.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(published);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Hold());
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            // MqttWire's histogram has every end: only those the gateway caused, not a client of an earlier test that
            // is still leaving.
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Value is "closed_by_host")
                {
                    Hold();
                }
            }
        });
        listener.Start();

        // One deadline for both, and no spread: the gateway's one timer takes them in the same round, one after the other.
        string token = ExpiringAuthenticator.TokenUntil(DateTimeOffset.UtcNow.AddSeconds(1));
        string alicePlayer = NewPlayer();
        string bobPlayer = NewPlayer();
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, alicePlayer, configure: WithToken(alicePlayer, token));
        await using TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, bobPlayer, configure: WithToken(bobPlayer, token));
        try
        {
            // The listener holds the first measurement, and a connection is closed for its expiry all the same: both,
            // when the gateway's own count is held, which is made after the close; the other one, when MqttWire's
            // measurement is held, which is made inside the close of the first.
            await reached.Task.WaitAsync(s_limit);
            await Until(() => alice.DisconnectReason is not null || bob.DisconnectReason is not null, "a connection is closed while the listener holds the first measurement");
            Assert.False(release.IsSet);
            Assert.Equal(MqttClientDisconnectReason.MaximumConnectTime, alice.DisconnectReason ?? bob.DisconnectReason);

            // The connection whose end is being measured is told once the listener returns, or its socket is closed
            // without the reason if MqttWire stops waiting first: it ends either way.
            release.Set();
            await Until(() => alice.DisconnectReason is not null && bob.DisconnectReason is not null, "both connections end");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Only_a_connection_the_expiry_timer_actually_closes_is_counted_as_expired()
    {
        TestNode node = fixture.Expiring;
        Gateway gateway = node.App.Services.GetRequiredService<Gateway>();
        MqttWireServer server = node.App.Services.GetRequiredService<MqttWireServer>();
        using MetricRecorder recorder = new(node.App.Services, Meter);
        string token = ExpiringAuthenticator.Token(60_000);
        Dictionary<string, (TestClient Client, GatewayConnection Connection)> clients = [];
        foreach (string name in new[] { "alice", "bob", "carol" })
        {
            string player = NewPlayer();
            TestClient client = await TestClient.ConnectAsync(node.MqttUrl, player, configure: WithToken(player, token));
            Assert.True(server.TryGetConnection(client.ClientId, out MqttWireConnection? transport));
            clients[name] = (client, Assert.IsType<GatewayConnection>(transport.State));
        }

        try
        {
            // Bob leaves the ordinary way after the timer's round took him and before his turn.
            GatewayConnection bob = clients["bob"].Connection;
            await clients["bob"].Client.DisposeAsync();
            await Until(() => bob.IsClosed, "bob's connection ends");
            gateway.CloseExpired(bob);

            // Carol's DISCONNECT is on its way when her turn comes: the timer's Close finds her connection ending
            // already, and changes nothing.
            GatewayConnection carol = clients["carol"].Connection;
            carol.ClosingForExpiry = true;
            await clients["carol"].Client.DisposeAsync();
            await Until(() => carol.IsClosed, "carol's connection ends");

            // Alice's turn closes her connection: she alone is counted.
            gateway.CloseExpired(clients["alice"].Connection);
            await Until(() => clients["alice"].Client.DisconnectReason is not null, "alice's connection is closed for its expiry");
            Assert.Equal(MqttClientDisconnectReason.MaximumConnectTime, clients["alice"].Client.DisconnectReason);
            await Until(() => clients["alice"].Connection.IsClosed, "the gateway sees alice's connection end");
            await Until(() => recorder.Sum(Expired) >= 1, "alice's connection is counted");

            // A count is reported a moment after the close, on the thread pool: give a wrong one for bob or carol the
            // time to arrive. A right result does not depend on this wait.
            await Task.Delay(200);
            Assert.Equal(1, recorder.Sum(Expired));
            Assert.NotEqual(MqttClientDisconnectReason.MaximumConnectTime, clients["bob"].Client.DisconnectReason);
        }
        finally
        {
            foreach ((TestClient client, GatewayConnection _) in clients.Values)
            {
                await client.DisposeAsync();
            }
        }
    }

    /// <summary>Connects a player as soon as the slot of the connection they had is free.</summary>
    private static async Task<TestClient> ConnectOnceFree(TestNode node, string player)
    {
        while (true)
        {
            try
            {
                return await TestClient.ConnectAsync(node.MqttUrl, player);
            }
            catch (ConnectRefusedException)
            {
                await Task.Delay(20);
            }
        }
    }

    private static int Events(TestClient client) =>
        client.Inbox().Count(m => m.Str("t") is not ("$reply" or "$snapshot"));

    /// <summary>Whether the client has been told that the player is online in the room.</summary>
    private static bool IsOnline(TestClient client, string room, string player) =>
        client.Of(room, "$presence").Any(m => m.GetProperty("d").Str("player") == player && m.GetProperty("d").Str("status") == "online");

    /// <summary>
    /// Waits until every copy the clients have received has been counted. That alone does not say that nothing is
    /// still on its way: a batch the gateway has not had yet is neither received nor counted.
    /// </summary>
    private static Task UntilCounted(MetricRecorder recorder, params TestClient[] clients) =>
        Until(() => recorder.Sum(Deliveries) == clients.Sum(Events), "every event the clients received to be counted");

    [Fact]
    public async Task A_broadcast_to_three_connections_counts_three_deliveries_in_one_measurement()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await alice.Join(room);
        await bob.Join(room, create: false);
        await carol.Join(room, create: false);

        // A join is answered before the room's notice of it reaches the other members. Carol's is the room's last
        // batch: once alice and bob both have it, nothing of the joins is still on its way to be counted after
        // "before" is read.
        await alice.WaitFor(_ => IsOnline(alice, room, bob.Player) && IsOnline(alice, room, carol.Player));
        await bob.WaitFor(_ => IsOnline(bob, room, carol.Player));
        await UntilCounted(recorder, alice, bob, carol);
        double before = recorder.Sum(Deliveries);
        int measurementsBefore = recorder.Count(Deliveries);

        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());
        foreach (TestClient member in new[] { alice, bob, carol })
        {
            await member.WaitForType(room, "changed");
        }

        await Until(() => recorder.Sum(Deliveries) == before + 3, "the three copies to be counted");
        Assert.Equal(measurementsBefore + 1, recorder.Count(Deliveries));
        Assert.Equal(3, recorder.Of(Deliveries).Last().Value);
        Assert.Equal(RoomType, recorder.Of(Deliveries).Last().Tags[TypeTag]);
        Assert.All(recorder.Of(Deliveries), m => Assert.Equal([TypeTag], m.Tags.Keys));
    }

    [Fact]
    public async Task Events_held_for_a_join_are_counted_when_they_are_sent()
    {
        using MetricRecorder recorder = new(fixture.Node.App.Services, Meter);
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, NewPlayer());
        await alice.Join(room);

        // The room lets bob in, and its answer stays on the way to the gateway.
        HeldRoomCall held = fixture.Gate.HoldAnswer(bob.Player);
        await bob.Publish($"rooms/{room}/sys/join", JsonSerializer.Serialize(new { cmd = "bob-joins", create = false }));
        await held.Reached.WaitAsync(s_limit);

        // Both of these are bob's events too, and the gateway holds them for him.
        await carol.Join(room, create: false);
        Assert.Equal("ok", (await carol.Command(room, "add", new { amount = 1 })).Status());
        await alice.WaitForType(room, "changed");
        Assert.Empty(bob.Of(room));
        await UntilCounted(recorder, alice, bob, carol);
        int measurementsBefore = recorder.Count(Deliveries);
        double before = recorder.Sum(Deliveries);

        held.Release();
        await bob.WaitFor(all => all.Any(m => m.Str("t") == "$reply" && m.Str("cmd") == "bob-joins") && bob.Of(room, "changed").Count > 0);
        Assert.Equal(2, Events(bob));

        // Both events, in the one measurement of the round that sent them.
        await UntilCounted(recorder, alice, bob, carol);
        Assert.Equal(before + 2, recorder.Sum(Deliveries));
        Assert.Equal(measurementsBefore + 1, recorder.Count(Deliveries));
    }
}
