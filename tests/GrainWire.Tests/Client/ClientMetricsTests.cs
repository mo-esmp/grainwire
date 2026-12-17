using System.Diagnostics.Metrics;
using System.Reflection;
using GrainWire.Client;
using MqttWire;
using JoinOptions = GrainWire.Client.JoinOptions;

namespace GrainWire.Tests.Client;

/// <summary>
/// The meter of the .NET client is static, so the clients of every other test class add to it. This is a collection
/// of its own that never runs beside another one, and each test counts from its own listener, so what it reads is a
/// difference and never a total.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClientMetricsCollection
{
    public const string Name = "client-metrics";
}

[Collection(ClientMetricsCollection.Name)]
public sealed class ClientMetricsTests : IAsyncLifetime
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private readonly List<GrainWireClient> _clients = [];
    private ScriptedGateway _gateway = null!;

    public async Task InitializeAsync() => _gateway = await ScriptedGateway.StartAsync();

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }

        await _gateway.DisposeAsync();
    }

    private sealed record Counter(int Value);

    /// <summary>Listens to the client's meter from its creation on; it throws for every measurement when asked to.</summary>
    private sealed class Listener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _reconnects;
        private long _resent;
        private long _syncs;

        public Listener(bool throws = false)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "GrainWire.Client")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            {
                switch (instrument.Name)
                {
                    case "grainwire.client.reconnects":
                        Interlocked.Add(ref _reconnects, measurement);
                        break;
                    case "grainwire.client.commands.resent":
                        Interlocked.Add(ref _resent, measurement);
                        break;
                    case "grainwire.client.syncs":
                        Interlocked.Add(ref _syncs, measurement);
                        break;
                }

                if (throws)
                {
                    throw new InvalidOperationException("A listener that fails.");
                }
            });
            _listener.Start();
        }

        public long Reconnects => Interlocked.Read(ref _reconnects);

        public long Resent => Interlocked.Read(ref _resent);

        public long Syncs => Interlocked.Read(ref _syncs);

        public void Dispose() => _listener.Dispose();
    }

    private async Task<GrainWireClient> Connect(Action<GrainWireClientOptions>? configure = null)
    {
        GrainWireClientOptions options = new()
        {
            Url = _gateway.Url,
            Username = "alice",

            // Nothing happens on a timer unless a test asks for it, so every publish a test sees has a known cause.
            SyncInterval = TimeSpan.FromMinutes(5),
            RetryInterval = TimeSpan.FromMinutes(5),
            ReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        };
        configure?.Invoke(options);
        GrainWireClient client = await GrainWireClient.ConnectAsync(options);
        _clients.Add(client);
        return client;
    }

    private async Task<Room<Counter>> Join(GrainWireClient client)
    {
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true });
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "created");
        return await joining.WaitAsync(s_patience);
    }

    /// <summary>Answers the join that follows a reconnect, so that the room is attached again.</summary>
    private async Task Rejoin(GrainWireClient client)
    {
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 1, value: 1);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
    }

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_reconnect_and_the_command_sent_again_after_it_count_once_each()
    {
        using Listener listener = new();
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);

        // The first connect and the first sending of the command are not counted.
        Assert.Equal(0, listener.Reconnects);
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published first = await _gateway.Next("cmd/add");
        Assert.Equal(0, listener.Resent);

        await _gateway.Disconnect(client.ClientId);
        await Rejoin(client);
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));

        await Until(() => listener.Reconnects == 1, "the reconnect to be counted");
        Assert.Equal(1, listener.Resent);
    }

    [Fact]
    public async Task A_failed_attempt_to_reconnect_is_not_counted()
    {
        using Listener listener = new();
        GrainWireClient client = await Connect();
        await Join(client);

        // Nothing listens at the gateway's port for a while, so the attempts of the client fail.
        int port = _gateway.Port;
        await _gateway.DisposeAsync();
        await Until(() => client.State == ConnectionState.Reconnecting, "the client to notice the drop");
        await Task.Delay(300);
        Assert.Equal(0, listener.Reconnects);

        // The attempt that succeeds is the only one that counts.
        _gateway = await ScriptedGateway.StartAsync(port);
        await Rejoin(client);
        await Until(() => listener.Reconnects == 1, "the reconnect to be counted");
        Assert.Equal(ConnectionState.Connected, client.State);
    }

    [Fact]
    public async Task A_sync_is_counted_when_it_is_sent()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        using Listener listener = new();

        // The second call joins the sync that is running.
        Task first = room.SyncAsync();
        Task second = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "in-sync");
        await Task.WhenAll(first, second).WaitAsync(s_patience);
        Assert.Equal(1, listener.Syncs);
        Assert.Single(_gateway.All(), published => published.Topic.EndsWith("/sys/sync", StringComparison.Ordinal));

        // One after the first is over is another sync.
        Task third = room.SyncAsync();
        Published again = await _gateway.Next("sys/sync");
        await _gateway.Reply(client.ClientId, again.CommandId, code: "in-sync");
        await third.WaitAsync(s_patience);
        Assert.Equal(2, listener.Syncs);
    }

    [Fact]
    public async Task A_command_that_the_retry_timer_sends_again_is_counted()
    {
        using Listener listener = new();
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(150));
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published first = await _gateway.Next("cmd/add");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);

        // The count comes after the publish, so the test waits for it.
        await Until(() => listener.Resent >= 1, "the sending again to be counted");
        await _gateway.Reply(client.ClientId, first.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));
        Assert.Equal(0, listener.Reconnects);
    }

    [Fact]
    public async Task A_command_written_while_the_client_was_away_and_sent_for_the_first_time_after_the_reconnect_is_not_counted()
    {
        using Listener listener = new();
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        FieldInfo mqttField = typeof(GrainWireClient).GetField("_mqtt", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // The connection is cut with the lock held, so the client cannot be told before the command is written: it
        // still counts as connected, but the connection takes nothing, so the command is written and not sent.
        Task<int> adding;
        Task disconnecting;
        lock (client.Gate)
        {
            disconnecting = _gateway.Disconnect(client.ClientId);
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (((MqttWireClient)mqttField.GetValue(client)!).IsConnected)
            {
                Assert.True(DateTime.UtcNow < deadline, "The connection did not end.");
                Thread.Sleep(5);
            }

            Assert.Equal(ConnectionState.Connected, client.State);
            adding = room.RequestAsync<int>("add", new { Amount = 1 });
        }

        await disconnecting.WaitAsync(s_patience);

        // After the reconnect and the join it goes out for the first time: nothing was sent before, so nothing is sent again.
        await Rejoin(client);
        Published sent = await _gateway.Next("cmd/add");
        Assert.Single(_gateway.All(), published => published.Topic.EndsWith("/cmd/add", StringComparison.Ordinal));
        await _gateway.Reply(client.ClientId, sent.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));
        await Until(() => listener.Reconnects == 1, "the reconnect to be counted");
        Assert.Equal(0, listener.Resent);
    }

    [Fact]
    public async Task A_listener_that_throws_for_every_measurement_changes_nothing()
    {
        using Listener listener = new(throws: true);
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        await Rejoin(client);
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));
        Assert.Equal(ConnectionState.Connected, client.State);

        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "in-sync");
        await syncing.WaitAsync(s_patience);

        // The listener did see the measurements: it threw for them.
        await Until(() => listener.Reconnects == 1, "the reconnect to be counted");
        Assert.Equal(1, listener.Resent);
        Assert.Equal(1, listener.Syncs);
    }
}
