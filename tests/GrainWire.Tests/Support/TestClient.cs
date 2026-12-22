using System.Buffers;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace GrainWire.Tests.Support;

/// <summary>A bare MQTT client that speaks the GrainWire protocol by hand, for testing the server without the TypeScript client.</summary>
public sealed class TestClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);
    private readonly IMqttClient _client;
    private readonly List<JsonElement> _inbox = [];
    private readonly List<byte[]> _unreadable = [];
    private readonly HashSet<int> _receivedQoS = [];
    private readonly MqttQualityOfServiceLevel _commandQoS;

    private TestClient(IMqttClient client, string clientId, string player, int commandQoS)
    {
        _client = client;
        ClientId = clientId;
        Player = player;
        _commandQoS = (MqttQualityOfServiceLevel)commandQoS;
    }

    public string ClientId { get; }
    public string Player { get; }
    public MqttClientConnectResult ConnectResult { get; private set; } = null!;
    public bool IsConnected => _client.IsConnected;

    /// <summary>
    /// True when the gateway's CONNACK says that the connection is in MessagePack. The inbox holds the same elements
    /// then as with JSON, <see cref="Publish"/> converts what it is given, and <see cref="PublishBytes"/> does not.
    /// </summary>
    public bool IsMessagePack { get; private set; }
    public string InboxTopic => $"clients/{ClientId}/inbox";

    /// <summary>The MQTT QoS (0, 1 or 2) the gateway granted the inbox subscription.</summary>
    public int GrantedInboxQoS { get; private set; }

    /// <summary>Why the connection ended, as MQTTnet reports it (the reason code of the server's DISCONNECT, if it sent one); null while it is open.</summary>
    public MqttClientDisconnectReason? DisconnectReason { get; private set; }

    /// <summary>The reason string of the server's DISCONNECT, if it sent one with a reason string.</summary>
    public string? DisconnectReasonString { get; private set; }

    /// <summary>
    /// Sees each message as it arrives, in order and one at a time, before it joins the inbox; a message it returns
    /// <see langword="true"/> for is not kept. For a test that receives more than it should keep, or scan on every wait.
    /// Set it before the messages it is for can arrive.
    /// </summary>
    public Func<JsonElement, bool>? Consume { get; set; }

    public static string NewClientId() => Guid.NewGuid().ToString("N");

    /// <param name="inboxQoS">The MQTT QoS (0, 1 or 2) to subscribe to the inbox with.</param>
    /// <param name="commandQoS">The MQTT QoS (0, 1 or 2) to publish requests with.</param>
    /// <param name="messagePack">Whether to ask for MessagePack, in the query of the URL. The gateway may not grant it.</param>
    public static async Task<TestClient> ConnectAsync(string url, string player, string? clientId = null, Action<MqttClientOptionsBuilder>? configure = null, bool subscribe = true, int inboxQoS = 0, int commandQoS = 1, bool messagePack = false)
    {
        clientId ??= NewClientId();
        IMqttClient mqtt = new MqttClientFactory().CreateMqttClient();
        TestClient client = new(mqtt, clientId, player, commandQoS);
        mqtt.ApplicationMessageReceivedAsync += e =>
        {
            byte[] payload = e.ApplicationMessage.Payload.ToArray();
            if (!client.TryRead(payload, out JsonElement element))
            {
                lock (client._inbox)
                {
                    client._unreadable.Add(payload);
                }

                return Task.CompletedTask;
            }

            bool consumed = client.Consume?.Invoke(element) == true;
            lock (client._inbox)
            {
                if (!consumed)
                {
                    client._inbox.Add(element);
                }

                client._receivedQoS.Add((int)e.ApplicationMessage.QualityOfServiceLevel);
            }

            return Task.CompletedTask;
        };
        mqtt.DisconnectedAsync += e =>
        {
            client.DisconnectReasonString = e.ReasonString;
            client.DisconnectReason = e.Reason;
            return Task.CompletedTask;
        };

        MqttClientOptionsBuilder options = new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(messagePack ? url + "?gw-format=msgpack" : url))
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId(clientId)
            .WithCredentials(player, "token")
            .WithCleanStart(true)
            .WithTimeout(TimeSpan.FromSeconds(10));
        configure?.Invoke(options);
        client.ConnectResult = await mqtt.ConnectAsync(options.Build());
        if (client.ConnectResult.ResultCode != MqttClientConnectResultCode.Success)
        {
            mqtt.Dispose();
            throw new ConnectRefusedException(client.ConnectResult.ResultCode, client.ConnectResult.ReasonString);
        }

        // Before the inbox is subscribed: nothing arrives earlier.
        client.IsMessagePack = client.ConnackProperties("gw-format") is ["msgpack"];
        if (subscribe)
        {
            MqttClientSubscribeResult result = await mqtt.SubscribeAsync(client.InboxTopic, (MqttQualityOfServiceLevel)inboxQoS);
            MqttClientSubscribeResultCode granted = result.Items.First().ResultCode;
            if (granted > MqttClientSubscribeResultCode.GrantedQoS2)
            {
                throw new InvalidOperationException("Inbox subscription refused: " + granted);
            }

            client.GrantedInboxQoS = (int)granted;
        }

        return client;
    }

    public Task<MqttClientSubscribeResult> Subscribe(string topic) => _client.SubscribeAsync(topic);

    public Task<MqttClientUnsubscribeResult> Unsubscribe(string topic) => _client.UnsubscribeAsync(topic);

    /// <summary>The values of every user property of the CONNACK with this name.</summary>
    public List<string> ConnackProperties(string name) =>
        [.. (ConnectResult.UserProperties ?? []).Where(p => p.Name == name).Select(p => Encoding.UTF8.GetString(p.ValueBuffer.Span))];

    /// <summary>Publishes JSON text, converted when the connection is in MessagePack.</summary>
    public Task<MqttClientPublishResult> Publish(string topic, string json, bool retain = false) =>
        PublishBytes(topic, IsMessagePack ? MessagePackSample.FromJson(json) : Encoding.UTF8.GetBytes(json), retain);

    /// <summary>Publishes bytes as they are, whatever the format of the connection.</summary>
    public Task<MqttClientPublishResult> PublishBytes(string topic, byte[] payload, bool retain = false) =>
        _client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(_commandQoS)
            .Build());

    /// <summary>Publishes a request and waits for its <c>$reply</c>.</summary>
    public async Task<JsonElement> Request(string room, string path, Dictionary<string, object?>? body = null, string? commandId = null, int timeoutMs = 10000)
    {
        commandId ??= Guid.NewGuid().ToString("N");
        body ??= [];
        body["cmd"] = commandId;
        MqttClientPublishResult published = await Publish($"rooms/{room}/{path}", JsonSerializer.Serialize(body, s_json));
        if (!published.IsSuccess)
        {
            throw new InvalidOperationException($"Publish refused: {published.ReasonCode} {published.ReasonString}");
        }

        List<JsonElement> messages = await WaitFor(all => all.Any(m => IsReply(m, commandId)), timeoutMs);
        return messages.First(m => IsReply(m, commandId));
    }

    public Task<JsonElement> Join(string room, bool create = true, object? options = null, object? data = null) =>
        Request(room, "sys/join", new() { ["create"] = create, ["options"] = options, ["data"] = data });

    public Task<JsonElement> Command(string room, string name, object? d = null, string? ri = null, string? commandId = null) =>
        Request(room, "cmd/" + name, new() { ["d"] = d, ["ri"] = ri }, commandId);

    public Task<JsonElement> Sync(string room, string? ri, string? se, long seq) =>
        Request(room, "sys/sync", new() { ["ri"] = ri, ["se"] = se, ["seq"] = seq });

    public List<JsonElement> Inbox()
    {
        lock (_inbox)
        {
            return [.. _inbox];
        }
    }

    /// <summary>The payloads that were not a message in the connection's format, as they arrived. They are not in the inbox.</summary>
    public List<byte[]> Unreadable()
    {
        lock (_inbox)
        {
            return [.. _unreadable];
        }
    }

    /// <summary>Every MQTT QoS (0, 1 or 2) a message arrived with so far.</summary>
    public List<int> ReceivedQoS()
    {
        lock (_inbox)
        {
            return [.. _receivedQoS];
        }
    }

    /// <summary>Messages for one room, optionally of one type.</summary>
    public List<JsonElement> Of(string room, string? type = null) =>
        [.. Inbox().Where(m => m.GetProperty("room").GetString() == room && (type is null || m.GetProperty("t").GetString() == type))];

    public async Task<List<JsonElement>> WaitFor(Func<List<JsonElement>, bool> condition, int timeoutMs = 10000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            List<JsonElement> inbox = Inbox();
            if (condition(inbox))
            {
                return inbox;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met. Inbox: " + string.Join(" | ", inbox.Select(m => m.GetRawText())));
            }

            await Task.Delay(20);
        }
    }

    public Task<List<JsonElement>> WaitForType(string room, string type, int count = 1, int timeoutMs = 10000) =>
        WaitFor(all => all.Count(m => m.GetProperty("room").GetString() == room && m.GetProperty("t").GetString() == type) >= count, timeoutMs)
            .ContinueWith(_ => Of(room, type), TaskScheduler.Default);

    /// <summary>Closes the connection without a DISCONNECT packet, like a browser tab losing its network.</summary>
    public void Abort() => _client.Dispose();

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync();
            }
        }
        catch
        {
            // Already gone.
        }

        _client.Dispose();
    }

    private bool TryRead(byte[] payload, out JsonElement element)
    {
        try
        {
            using JsonDocument document = IsMessagePack
                ? JsonDocument.Parse(MessagePackSample.ToJson(payload))
                : JsonDocument.Parse(payload.Length == 0 ? "null"u8.ToArray() : payload);
            element = document.RootElement.Clone();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or Xunit.Sdk.XunitException)
        {
            element = default;
            return false;
        }
    }

    private static bool IsReply(JsonElement message, string commandId) =>
        message.GetProperty("t").GetString() == "$reply" && message.TryGetProperty("cmd", out JsonElement cmd) && cmd.GetString() == commandId;
}

public sealed class ConnectRefusedException(MqttClientConnectResultCode code, string? reason) : Exception($"{code}: {reason}")
{
    public MqttClientConnectResultCode Code { get; } = code;
    public string? Reason { get; } = reason;
}

public static class JsonElementExtensions
{
    public static string? Str(this JsonElement element, string property) => element.TryGetProperty(property, out JsonElement value) ? value.GetString() : null;

    public static long Num(this JsonElement element, string property) => element.GetProperty(property).GetInt64();

    public static string Status(this JsonElement reply) => reply.GetProperty("status").GetString()!;

    public static string? Code(this JsonElement reply) => reply.Str("code");
}
