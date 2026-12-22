using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using GrainWire.Client;
using GrainWire.Client.Internal;
using GrainWire.Client.Protocol;
using GrainWire.Tests.Support;
using JoinOptions = GrainWire.Client.JoinOptions;
using WireFormat = GrainWire.Client.WireFormat;

namespace GrainWire.Tests.Client;

/// <summary>
/// How the .NET client asks for a format, what it does with the answer, and what it does with bytes it cannot read,
/// against a gateway played by hand.
/// </summary>
public sealed class ClientFormatTests : IAsyncLifetime
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private readonly List<GrainWireClient> _clients = [];
    private ScriptedGateway _gateway = null!;

    public async Task InitializeAsync()
    {
        _gateway = await ScriptedGateway.StartAsync();
        _gateway.GrantsMessagePack = true;
    }

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }

        await _gateway.DisposeAsync();
    }

    private sealed record Counter(int Value);

    private async Task<GrainWireClient> Connect(WireFormat format, Uri? url = null)
    {
        // Nothing happens on a timer, so every publish a test sees has a known cause.
        GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
        {
            Url = url ?? _gateway.Url,
            Username = "alice",
            Format = format,
            SyncInterval = TimeSpan.FromMinutes(5),
            RetryInterval = TimeSpan.FromMinutes(5),
            ReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        });
        _clients.Add(client);
        return client;
    }

    private async Task<Room<Counter>> Join(GrainWireClient client)
    {
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true });
        await AnswerJoin(client);
        return await joining.WaitAsync(s_patience);
    }

    private async Task<Published> AnswerJoin(GrainWireClient client)
    {
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        return join;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + s_patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(10);
        }
    }

    [Theory]
    [InlineData(WireFormat.Json, true, "", WireFormat.Json)]
    [InlineData(WireFormat.MessagePack, true, "gw-format=msgpack", WireFormat.MessagePack)]
    [InlineData(WireFormat.MessagePack, false, "gw-format=msgpack", WireFormat.Json)]
    public async Task The_client_uses_what_the_gateway_grants_and_not_what_it_asked_for(WireFormat asked, bool grants, string query, WireFormat granted)
    {
        _gateway.GrantsMessagePack = grants;
        GrainWireClient client = await Connect(asked);
        Assert.Equal(granted, client.Format);
        Assert.Equal([query], _gateway.Queries());

        Room<Counter> room = await Join(client);
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 2 });
        Published add = await _gateway.Next("cmd/add");
        Assert.Equal($$$"""{"cmd":"{{{add.CommandId}}}","ri":"i1","d":{"amount":2}}""", add.Body.GetRawText());
        await _gateway.Reply(client.ClientId, add.CommandId, d: "6");
        Assert.Equal(6, await adding.WaitAsync(s_patience));
        Assert.All(_gateway.All(), published => Assert.Equal(granted == WireFormat.MessagePack, published.MessagePack));

        await client.DisposeAsync();
        Assert.Equal(WireFormat.Json, client.Format);
    }

    /// <summary>A gateway is rolled out, or rolled back, while a request waits. Each connection has its own format.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_that_waits_across_a_change_of_format_is_sent_again_in_the_new_one(bool messagePackFirst)
    {
        _gateway.GrantsMessagePack = messagePackFirst;
        GrainWireClient client = await Connect(WireFormat.MessagePack);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<int> seen = new();
        room.On<Counter>("changed", data => seen.Enqueue(data.Value));

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 2 });
        Published first = await _gateway.Next("cmd/add");
        Assert.Equal(messagePackFirst, first.MessagePack);

        _gateway.GrantsMessagePack = !messagePackFirst;
        await _gateway.Disconnect(client.ClientId);
        Published join = await AnswerJoin(client);
        Assert.Equal(!messagePackFirst, join.MessagePack);
        Published again = await _gateway.Next("cmd/add");
        Assert.Equal(!messagePackFirst, again.MessagePack);
        Assert.Equal(first.Body.GetRawText(), again.Body.GetRawText());
        Assert.Equal(messagePackFirst ? WireFormat.Json : WireFormat.MessagePack, client.Format);

        await _gateway.Event(client.ClientId, seq: 1, value: 7);
        await _gateway.Reply(client.ClientId, again.CommandId, d: "7");
        Assert.Equal(7, await adding.WaitAsync(s_patience));
        await Until(() => seen.Count == 1, "the event of the new connection");
        Assert.Equal([7], seen);
    }

    /// <summary>What the connection carries that is no message in its format is dropped, and the next message is read.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("c1")]
    [InlineData("80")]
    [InlineData("93010203")]
    [InlineData("85a17487")]                                               // cut
    [InlineData("82a174a56e6f697365a4726f6f6dc40101")]                     // a room in binary
    [InlineData("7b2274223a226368616e676564222c22726f6f6d223a2278227d")]   // JSON
    [InlineData("dfffffffff")]
    public async Task Bytes_that_are_no_message_are_dropped_and_the_connection_goes_on(string hex)
    {
        GrainWireClient client = await Connect(WireFormat.MessagePack);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<int> seen = new();
        room.On<Counter>("changed", data => seen.Enqueue(data.Value));

        await _gateway.Send(client.ClientId, Convert.FromHexString(hex));
        await _gateway.Event(client.ClientId, seq: 1, value: 5);
        await Until(() => !seen.IsEmpty, "the event behind the bytes");

        Assert.Equal([5], seen);
        Assert.Equal(ConnectionState.Connected, client.State);
        Assert.Single(_gateway.Queries());
    }

    /// <summary>A number JSON can write and MessagePack has no room for. The app is told, and nothing is left waiting.</summary>
    [Fact]
    public async Task A_request_that_MessagePack_cannot_carry_fails_at_once_and_the_next_one_goes_out()
    {
        GrainWireClient client = await Connect(WireFormat.MessagePack);
        Room<Counter> room = await Join(client);
        using JsonDocument huge = JsonDocument.Parse("""{"amount":1e400}""");

        NotSentException failed = await Assert.ThrowsAsync<NotSentException>(() => room.RequestAsync("add", huge.RootElement).WaitAsync(s_patience));
        Assert.Contains("cannot be sent in MessagePack", failed.Message);
        Assert.Throws<NotSentException>(() => room.Send("add", huge.RootElement));

        Task adding = room.RequestAsync("add", new { Amount = 1 });
        Published add = await _gateway.Next("cmd/add");
        Assert.Equal(1, add.Body.GetProperty("d").GetProperty("amount").GetInt32());
        await _gateway.Reply(client.ClientId, add.CommandId);
        await adding.WaitAsync(s_patience);
        Assert.Equal(ConnectionState.Connected, client.State);
    }

    [Theory]
    [InlineData("ws://h/mqtt", "ws://h/mqtt?gw-format=msgpack")]
    [InlineData("wss://h:444/mqtt?", "wss://h:444/mqtt?gw-format=msgpack")]
    [InlineData("ws://h/mqtt?tenant=a%26b&x", "ws://h/mqtt?tenant=a%26b&x&gw-format=msgpack")]
    [InlineData("ws://h/mqtt?my-gw-format=1", "ws://h/mqtt?my-gw-format=1&gw-format=msgpack")]
    [InlineData("ws://h/mqtt?gw-format=json", "ws://h/mqtt?gw-format=json")]
    [InlineData("ws://h/mqtt?a=1&GW%2Dformat=msgpack", "ws://h/mqtt?a=1&GW%2Dformat=msgpack")]
    public void The_format_is_asked_for_in_the_query_beside_what_is_there(string url, string expected)
    {
        Uri given = new(url);
        Assert.Equal(new Uri(expected).AbsoluteUri, Wire.Endpoint(given, WireFormat.MessagePack).AbsoluteUri);
        Assert.Same(given, Wire.Endpoint(given, WireFormat.Json));
    }

    [Fact]
    public void A_message_that_grows_out_of_proportion_is_no_message()
    {
        // JSON takes six characters for a control character, the most a byte can become.
        byte[] Notice(int length) => MessagePackSample.FromJson(
            $$$"""{"t":"$closed","room":"counter/r1","ri":"i1","d":{"reason":"closed","message":"{{{string.Concat(Enumerable.Repeat("\\u0001", length))}}}"}}""");
        ConnectionInbox inbox = new(1024, _ => { }) { Format = WireFormat.MessagePack };

        Assert.True(inbox.TryRead(Notice(900), out InboxEnvelope? envelope));
        Assert.Equal(900, Assert.IsType<ClosedEnvelope>(envelope).Message!.Length);
        Assert.False(inbox.TryRead(Notice(1400), out _));

        // A client that accepts the largest packets there are has a limit too large for an int.
        inbox = new ConnectionInbox(int.MaxValue, _ => { }) { Format = WireFormat.MessagePack };
        Assert.True(inbox.TryRead(Notice(1400), out _));
    }

    [Fact]
    public void An_inbox_reads_only_its_own_format()
    {
        byte[] json = Encoding.UTF8.GetBytes("""{"t":"$closed","room":"counter/r1","ri":"i1","d":{"reason":"closed"}}""");
        byte[] messagePack = MessagePackSample.FromJson(Encoding.UTF8.GetString(json));
        ConnectionInbox inbox = new(1024, _ => { });

        Assert.True(inbox.TryRead(json, out _));
        Assert.False(inbox.TryRead(messagePack, out _));
        inbox.Format = WireFormat.MessagePack;
        Assert.True(inbox.TryRead(messagePack, out _));
        Assert.False(inbox.TryRead(json, out _));
        Assert.False(inbox.TryRead([.. messagePack, 0xc0], out _));
    }
}
