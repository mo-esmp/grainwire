using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MqttWire;
using MqttWire.Server;

namespace GrainWire.Tests.Client;

/// <summary>
/// What a client published: the topic, the JSON object, the MQTT QoS (0, 1 or 2) it was published with, and when it
/// arrived (a <see cref="Stopwatch"/> timestamp). <paramref name="MessagePack"/> says whether the object came as
/// MessagePack, from a connection that has it.
/// </summary>
public sealed record Published(string Topic, JsonElement Body, int QoS, long At, bool MessagePack = false)
{
    public string CommandId => Body.GetProperty("cmd").GetString()!;
}

/// <summary>A subscription a client asked for: the topic filter and the MQTT QoS (0, 1 or 2) it asked for.</summary>
public sealed record Subscribed(string TopicFilter, int QoS);

/// <summary>
/// A bare MQTT server (MqttWire's, over WebSockets) that plays the gateway by hand: it records what the client
/// publishes and sends to the client's inbox exactly what a test tells it to, in exactly that order. That makes the
/// orderings a real server produces only now and then (a reply before its events, a closure notice before the reply)
/// repeatable.
/// </summary>
public sealed class ScriptedGateway : IAsyncDisposable
{
    public const string Room = "counter/r1";
    private readonly WebApplication _app;
    private readonly MqttWireServer _server;
    private readonly Script _script;
    private int _consumed;

    private ScriptedGateway(WebApplication app, int port)
    {
        _app = app;
        _server = app.Services.GetRequiredService<MqttWireServer>();
        _script = (Script)app.Services.GetRequiredService<IMqttWireHandler>();
        Port = port;
        Url = new Uri($"ws://127.0.0.1:{port}/mqtt");
    }

    /// <summary>The port the gateway listens on. Another gateway can take it once this one is disposed.</summary>
    public int Port { get; }

    /// <summary>The address a client connects to.</summary>
    public Uri Url { get; }

    /// <summary>Whether the CONNACK of the next connection offers a user channel. Changes nothing for one already made.</summary>
    public bool OffersUserChannel
    {
        get => _script.OffersUserChannel;
        set => _script.OffersUserChannel = value;
    }

    /// <summary>
    /// Whether a connection that asks for MessagePack gets it. Changes nothing for one already made, which goes on in
    /// the format it has; what a test sends and reads here is JSON in either case.
    /// </summary>
    public bool GrantsMessagePack
    {
        get => _script.GrantsMessagePack;
        set => _script.GrantsMessagePack = value;
    }

    /// <summary>
    /// The versions of the protocol the CONNACK of the next connection names, each in a property of its own; none, as at
    /// the start, for a gateway from before the property.
    /// </summary>
    public string[] ProtocolVersions
    {
        get => _script.ProtocolVersions;
        set => _script.ProtocolVersions = value;
    }

    /// <summary>The query of each connection a client asked for so far, without the question mark.</summary>
    public List<string> Queries()
    {
        lock (_script.Queries)
        {
            return [.. _script.Queries];
        }
    }

    /// <param name="port">The port to listen on; a free one by default.</param>
    /// <param name="maxQoS">The highest MQTT QoS the gateway announces and accepts: 1 or 2.</param>
    /// <param name="userChannel">Whether CONNACK tells the client it has a user channel, as a gateway with
    /// <c>UserChannels</c> on does.</param>
    public static async Task<ScriptedGateway> StartAsync(int? port = null, int maxQoS = 2, bool userChannel = false)
    {
        port ??= Ports.Next();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddMqttWireServer<Script>(options => options.MaxQoS = (MqttQoS)maxQoS);
        WebApplication app = builder.Build();
        app.UseWebSockets();
        app.MapMqttWire("/mqtt");
        ((Script)app.Services.GetRequiredService<IMqttWireHandler>()).OffersUserChannel = userChannel;
        await app.StartAsync();
        return new ScriptedGateway(app, port.Value);
    }

    /// <summary>
    /// The next message the client published to <c>rooms/{Room}/{path}</c> that no earlier call returned. Messages
    /// to other paths that came before it are skipped for good.
    /// </summary>
    public async Task<Published> Next(string path, int timeoutMs = 5000)
    {
        string topic = $"rooms/{Room}/{path}";
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            lock (_script.Received)
            {
                while (_consumed < _script.Received.Count)
                {
                    Published next = _script.Received[_consumed++];
                    if (next.Topic == topic)
                    {
                        return next;
                    }
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The client did not publish to {topic}. It published: {string.Join(" | ", All().Select(p => p.Topic + " " + p.Body.GetRawText()))}");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>Everything the client published so far.</summary>
    public List<Published> All()
    {
        lock (_script.Received)
        {
            return [.. _script.Received];
        }
    }

    /// <summary>Every subscription a client asked for so far. All are granted as asked.</summary>
    public List<Subscribed> Subscriptions()
    {
        lock (_script.Subscriptions)
        {
            return [.. _script.Subscriptions];
        }
    }

    public Task Send(string clientId, JsonObject message) => Send(clientId, message.ToJsonString());

    /// <summary>
    /// Sends a message to a client's inbox, at the QoS its subscription was granted. Like a broker, it sends nothing
    /// to a client that is not connected or has not subscribed to its inbox.
    /// </summary>
    public Task Send(string clientId, string json) =>
        SendBytes(clientId, messagePack => messagePack ? MessagePackSample.FromJson(json) : Encoding.UTF8.GetBytes(json));

    /// <summary>Sends bytes as they are, whatever the format of the client's connection.</summary>
    public Task Send(string clientId, byte[] payload) => SendBytes(clientId, _ => payload);

    private Task SendBytes(string clientId, Func<bool, byte[]> payload)
    {
        if (_server.TryGetConnection(clientId, out MqttWireConnection? connection) && connection.State is Session { Inbox: { } inbox } session)
        {
            connection.TrySend(inbox, payload(session.MessagePack), session.Granted);
        }

        return Task.CompletedTask;
    }

    public Task Snapshot(string clientId, long at, int value, string se = "e1", string ri = "i1")
    {
        JsonObject you = new() { ["player"] = "alice", ["role"] = "owner", ["status"] = "online" };
        return Send(clientId, new JsonObject
        {
            ["t"] = "$snapshot",
            ["room"] = Room,
            ["ri"] = ri,
            ["se"] = se,
            ["at"] = at,
            ["d"] = new JsonObject { ["value"] = value },
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        });
    }

    public Task Event(string clientId, long seq, int value, string se = "e1", string ri = "i1") => Send(clientId, new JsonObject
    {
        ["t"] = "changed",
        ["room"] = Room,
        ["ri"] = ri,
        ["se"] = se,
        ["seq"] = seq,
        ["d"] = new JsonObject { ["value"] = value },
    });

    /// <param name="d">The handler's return value, as JSON text.</param>
    /// <param name="se">With <paramref name="at"/>: the snapshot the server sent just before the reply, as a join and a
    /// "resynced" name it.</param>
    /// <param name="at">See <paramref name="se"/>.</param>
    public Task Reply(string clientId, string commandId, string status = "ok", string? code = null, string? d = null, string? se = null, long? at = null)
    {
        JsonObject reply = new() { ["t"] = "$reply", ["room"] = Room, ["cmd"] = commandId, ["status"] = status };
        if (code is not null)
        {
            reply["code"] = code;
        }

        reply["ri"] = "i1";
        if (se is not null)
        {
            reply["se"] = se;
        }

        if (at is not null)
        {
            reply["at"] = at;
        }

        if (d is not null)
        {
            reply["d"] = JsonNode.Parse(d);
        }

        return Send(clientId, reply);
    }

    public Task Closed(string clientId, string reason, string message) => Send(clientId, new JsonObject
    {
        ["t"] = "$closed",
        ["room"] = Room,
        ["ri"] = "i1",
        ["d"] = new JsonObject { ["reason"] = reason, ["message"] = message },
    });

    /// <summary>
    /// Closes a client's connection from the server side: by default like a network failure, or with
    /// <paramref name="reason"/> in the DISCONNECT, as the gateway closes a connection whose token expired with
    /// <see cref="MqttReasonCode.MaximumConnectTime"/>.
    /// </summary>
    public Task Disconnect(string clientId, MqttReasonCode reason = MqttReasonCode.UnspecifiedError)
    {
        if (_server.TryGetConnection(clientId, out MqttWireConnection? connection))
        {
            connection.Close(reason);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await _app.StopAsync(timeout.Token);
        await _app.DisposeAsync();
    }

    /// <summary>What the script keeps for a connection: its inbox, once the client has subscribed to it.</summary>
    private sealed class Session(bool messagePack)
    {
        // Written on the connection's read path and read by the test's thread.
        private volatile bool _subscribed;
        private MqttTopic _inbox;
        private MqttQoS _granted;

        public bool MessagePack => messagePack;

        /// <summary>The inbox topic, or null while the client has not subscribed to it.</summary>
        public MqttTopic? Inbox => _subscribed ? _inbox : null;

        public MqttQoS Granted => _granted;

        public void Subscribe(MqttTopic inbox, MqttQoS granted)
        {
            _inbox = inbox;
            _granted = granted;
            _subscribed = true;
        }
    }

    /// <summary>The server's handler: every client may connect, subscribe and publish, and all of it is recorded.</summary>
    private sealed class Script : IMqttWireHandler
    {
        public List<Published> Received { get; } = [];

        public List<Subscribed> Subscriptions { get; } = [];

        public List<string> Queries { get; } = [];

        public bool OffersUserChannel { get; set; }

        public bool GrantsMessagePack { get; set; }

        public string[] ProtocolVersions { get; set; } = [];

        public ValueTask<MqttConnectResult> OnConnectAsync(MqttConnectRequest request, CancellationToken cancellationToken)
        {
            string query = request.HttpContext.Request.QueryString.Value ?? "";
            lock (Queries)
            {
                Queries.Add(query.TrimStart('?'));
            }

            bool messagePack = GrantsMessagePack && request.HttpContext.Request.Query["gw-format"] == "msgpack";
            List<MqttWireUserProperty> properties = [];
            foreach (string version in ProtocolVersions)
            {
                properties.Add(new MqttWireUserProperty("gw-protocol", version));
            }

            if (OffersUserChannel)
            {
                properties.Add(new MqttWireUserProperty("gw-user-channel", "1"));
            }

            if (messagePack)
            {
                properties.Add(new MqttWireUserProperty("gw-format", "msgpack"));
            }

            return ValueTask.FromResult(MqttConnectResult.Accept(new Session(messagePack), [.. properties]));
        }

        // A client that reconnects with the client id of a connection the server has not noticed is gone takes it over.
        public MqttAdmitResult OnAdmit(MqttWireConnection connection, MqttWireConnection? replaces) => MqttAdmitResult.Accepted;

        public MqttSubscribeResult OnSubscribe(MqttWireConnection connection, string topicFilter, MqttSubscribeOptions options)
        {
            MqttQoS requested = options.QoS;
            lock (Subscriptions)
            {
                Subscriptions.Add(new Subscribed(topicFilter, (int)requested));
            }

            if (topicFilter == $"clients/{connection.ClientId}/inbox" && connection.State is Session session)
            {
                session.Subscribe(MqttTopic.Create(topicFilter), requested);
            }

            return MqttSubscribeResult.Granted(requested);
        }

        public void OnUnsubscribe(MqttWireConnection connection, string topicFilter)
        {
        }

        public MqttPublishResult OnPublish(MqttWireConnection connection, in MqttPublish publish)
        {
            // Like the real gateway: nothing a client publishes is routed to anyone. The payload is valid only during
            // this call, and the parsed element owns a copy of it.
            bool messagePack = connection.State is Session { MessagePack: true };
            Utf8JsonReader reader = messagePack
                ? new(Encoding.UTF8.GetBytes(MessagePackSample.ToJson(publish.Payload)))
                : new(publish.Payload);
            Published published = new(publish.GetTopic(), JsonElement.ParseValue(ref reader), (int)publish.QoS, Stopwatch.GetTimestamp(), messagePack);
            lock (Received)
            {
                Received.Add(published);
            }

            return MqttPublishResult.Accepted;
        }

        public void OnClosed(MqttWireConnection connection, MqttCloseReason reason)
        {
        }
    }
}
