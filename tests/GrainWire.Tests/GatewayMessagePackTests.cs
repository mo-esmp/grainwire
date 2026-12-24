using System.Text;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;

namespace GrainWire.Tests;

/// <summary>
/// MessagePack through real gateways: who gets it, that members of one room in different formats are told the same,
/// and what the gateway answers to bytes it cannot use.
/// </summary>
[Collection(GatewayCollection.Name)]
public sealed class GatewayMessagePackTests(GatewayClusterFixture cluster, MessagePackGatewayFixture own) : IClassFixture<MessagePackGatewayFixture>
{
    private const string Refusals = "grainwire.gateway.request.refusals";
    private const string ReasonTag = "grainwire.refusal.reason";

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    private static string NewRoom() => $"counter/{Guid.NewGuid():N}";

    private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    private static Task<TestClient> Connect(TestNode node, string player, bool messagePack) =>
        TestClient.ConnectAsync(node.MqttUrl, player, messagePack: messagePack);

    /// <summary>Asserts that the two were told the same, message for message, whatever the format.</summary>
    private static void AssertSame(IReadOnlyList<JsonElement> expected, IReadOnlyList<JsonElement> actual)
    {
        Assert.Equal(expected.Select(m => m.Str("t")), actual.Select(m => m.Str("t")));
        foreach ((JsonElement left, JsonElement right) in expected.Zip(actual))
        {
            MessagePackSample.AssertSame(left.GetRawText(), right.GetRawText());
        }
    }

    // ---------------------------------------------------------------- who gets it

    [Theory]
    [InlineData("?gw-format=msgpack", true)]
    [InlineData("?tenant=a&gw-format=msgpack&x=", true)]
    [InlineData("", false)]
    [InlineData("?gw-format=", false)]
    [InlineData("?gw-format=json", false)]
    [InlineData("?gw-format=cbor", false)]
    [InlineData("?gw-format=MSGPACK", false)]
    [InlineData("?gw-format=msgpack&gw-format=msgpack", false)]
    [InlineData("?gw-format=msgpack&gw-format=json", false)]
    [InlineData("?format=msgpack", false)]
    public async Task A_connection_is_in_MessagePack_when_it_asks_for_exactly_that_and_is_told_so(string query, bool granted)
    {
        await using TestClient client = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl + query, "alice");

        // Told once, or not at all: a client that is told nothing goes on in JSON.
        string[] told = granted ? ["msgpack"] : [];
        Assert.Equal(told, client.ConnackProperties("gw-format"));
        Assert.Equal("created", (await client.Join(NewRoom())).Code());
        Assert.Empty(client.Unreadable());
    }

    [Fact]
    public async Task A_gateway_that_does_not_offer_MessagePack_says_nothing_and_goes_on_in_JSON()
    {
        await using TestNode off = await TestNode.StartGatewayOnly(cluster.Info, options => options.MessagePack = false);
        await using TestClient client = await Connect(off, "alice", messagePack: true);

        Assert.False(client.IsMessagePack);
        Assert.Empty(client.ConnackProperties("gw-format"));
        Assert.Equal("created", (await client.Join(NewRoom())).Code());
        Assert.Empty(client.Unreadable());
    }

    [Fact]
    public async Task The_format_and_the_user_channel_are_told_side_by_side()
    {
        await using TestClient both = await Connect(own.Node, "alice", messagePack: true);
        await using TestClient channelOnly = await Connect(own.Node, "alice", messagePack: false);

        Assert.Equal(["msgpack"], both.ConnackProperties("gw-format"));
        Assert.Equal(["1"], both.ConnackProperties("gw-user-channel"));
        Assert.Equal(["1"], both.ConnackProperties("gw-protocol"));
        Assert.Empty(channelOnly.ConnackProperties("gw-format"));
        Assert.Equal(["1"], channelOnly.ConnackProperties("gw-user-channel"));
    }

    // ---------------------------------------------------------------- one room, two formats

    [Fact]
    public async Task Members_of_one_room_are_told_the_same_whatever_their_format()
    {
        string room = NewRoom();
        await using TestClient alice = await Connect(cluster.NodeA, "alice", messagePack: false);
        string ri = (await alice.Join(room)).Str("ri")!;
        await alice.Command(room, "say", new { text = "漢字 \"\\ 😀" });
        await alice.Command(room, "say-many", new { amount = 3, pad = 300 });

        // The same player four times, in both formats on both gateways, so that even the snapshots are equal.
        List<TestClient> tabs = [];
        try
        {
            foreach (TestNode node in new[] { cluster.NodeA, cluster.NodeB })
            {
                tabs.Add(await Connect(node, "bob", messagePack: false));
                tabs.Add(await Connect(node, "bob", messagePack: true));
            }

            foreach (TestClient tab in tabs)
            {
                Assert.Equal("ok", (await tab.Request(room, "sys/join", new() { ["create"] = false, ["ri"] = ri, ["h"] = 1 })).Status());
            }

            JsonElement[] snapshots = [.. tabs.Select(tab => Assert.Single(tab.Of(room, "$snapshot")))];
            Assert.Equal(3, snapshots[0].GetProperty("missed").GetArrayLength());
            Assert.All(snapshots, snapshot => AssertSame([snapshots[0]], [snapshot]));

            // Replies, one of each kind.
            Dictionary<string, List<JsonElement>> replies = [];
            foreach (TestClient tab in tabs)
            {
                replies[tab.ClientId] =
                [
                    await tab.Request(room, "sys/history", new() { ["limit"] = 2 }, commandId: "page"),
                    await tab.Request(room, "cmd/members", commandId: "result"),
                    await tab.Request(room, "cmd/kick", new() { ["d"] = new { player = "alice" } }, commandId: "forbidden"),
                    await tab.Request(room, "cmd/add", new() { ["ri"] = "another", ["d"] = new { amount = 1 } }, commandId: "stale"),
                    await tab.Request(room, "cmd/nothing", commandId: "unknown"),
                ];
            }

            List<JsonElement> expected = replies[tabs[0].ClientId];
            Assert.Equal(2, expected[0].GetProperty("events").GetArrayLength());
            Assert.Equal("ok", expected[1].Status());
            Assert.Contains(expected, reply => reply.Status() == "rejected");
            Assert.Contains(expected, reply => reply.Status() == "error");
            Assert.All(replies.Values, actual => AssertSame(expected, actual));

            // Events, from requests in either format: of the room, kept, for one member, presence, and the close.
            await using TestClient carol = await Connect(cluster.NodeB, "carol", messagePack: true);
            await carol.Join(room, create: false);
            Assert.Equal(5, (await carol.Command(room, "add", new { amount = 5 })).GetProperty("d").GetInt32());
            await alice.Command(room, "whisper", new { to = "bob", text = "psst" });
            await carol.Command(room, "say", new { text = "kept" });
            await carol.Request(room, "sys/leave");
            await alice.Command(room, "close");
            foreach (TestClient tab in tabs)
            {
                await tab.WaitForType(room, "$closed");
            }

            static List<JsonElement> After(TestClient tab, string room) => [.. tab.Of(room).SkipWhile(m => m.Str("t") != "$presence" || m.GetProperty("d").Str("player") != "carol")];
            List<JsonElement> events = After(tabs[0], room);
            Assert.Superset(
                new HashSet<string?> { "$presence", "changed", "before", "whispered", "after", "said", "$closed" },
                events.Select(m => m.Str("t")).ToHashSet());
            Assert.All(tabs, tab => AssertSame(events, After(tab, room)));
            Assert.All(tabs, tab => Assert.Empty(tab.Unreadable()));
        }
        finally
        {
            foreach (TestClient tab in tabs)
            {
                await tab.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_notice_on_the_user_channel_reaches_the_tabs_of_a_user_in_the_format_of_each()
    {
        const string Channel = "$user/me";
        string player = "user-" + Guid.NewGuid().ToString("N");
        await using TestClient json = await Connect(own.Node, player, messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, player, messagePack: true);
        Assert.Equal("ok", (await json.Join(Channel)).Status());
        Assert.Equal("ok", (await messagePack.Join(Channel)).Status());

        IRoomCommands commands = own.Node.App.Services.GetRequiredService<IRoomCommands>();
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(player), "invite", new { game = "g1" }));

        JsonElement expected = Assert.Single(await json.WaitForType(Channel, "invite"));
        AssertSame([expected], await messagePack.WaitForType(Channel, "invite"));
        Assert.Equal("g1", expected.GetProperty("d").Str("game"));
    }

    // ---------------------------------------------------------------- what cannot be used

    [Theory]
    [InlineData("82 a3636d64 a3626164 a164 c40101", "binary")]
    [InlineData("82 a3636d64 a3626164 a164 d6ff00000000", "binary")]
    [InlineData("82 a164 cb7ff8000000000000 a3636d64 a3626164", "NaN")]
    [InlineData("82 a164 81 01 02 a3636d64 a3626164", "a key that is not a string")]
    [InlineData("82 01 02 a3636d64 a3626164", "Every key")]
    public async Task A_request_that_JSON_has_no_form_for_is_rejected_and_the_connection_goes_on(string hex, string says)
    {
        string room = NewRoom();
        using MetricRecorder recorder = new(cluster.NodeA.App.Services, "GrainWire.Server");
        await using TestClient client = await Connect(cluster.NodeA, "alice", messagePack: true);
        await client.Join(room);

        // A command and a request of the framework's own.
        foreach (string path in new[] { "cmd/add", "sys/leave" })
        {
            int before = client.Of(room, "$reply").Count;
            Assert.True((await client.PublishBytes($"rooms/{room}/{path}", Hex(hex))).IsSuccess);
            JsonElement reply = (await client.WaitForType(room, "$reply", before + 1))[^1];
            Assert.Equal(("bad", "rejected", "bad-payload"), (reply.Str("cmd"), reply.Status(), reply.Code()));
            Assert.Contains(says, reply.Str("reason"));
        }

        Assert.Equal(2, recorder.Count(Refusals, (ReasonTag, "bad_payload")));

        // The room was not asked, so she is still in it and nothing was added.
        Assert.Equal(1, (await client.Command(room, "add", new { amount = 1 })).GetProperty("d").GetInt32());
    }

    /// <summary>Payloads that are no message in the connection's format. Nothing can be said about which request it was.</summary>
    [Theory]
    [InlineData(true, "c1")]
    [InlineData(true, "82 a3636d64 a3626164")]                     // cut
    [InlineData(true, "81 a3636d64 a3626164 c0")]                  // something behind it
    [InlineData(true, "81 a3636d64 a3ffffff")]                     // not UTF-8
    [InlineData(true, "93 01 02 03")]                              // no map
    [InlineData(true, "7b22636d64223a22626164227d")]               // {"cmd":"bad"}
    [InlineData(false, "81 a3636d64 a3626164")]                    // the same in MessagePack
    [InlineData(false, "7b22636d64223a22ff227d")]                  // {"cmd":"\xff"}
    [InlineData(false, "7b22636d64223a22626164222c2264223a22ff227d")] // {"cmd":"bad","d":"\xff"}
    [InlineData(false, "7b22636d64223a225c7564383030227d")]        // {"cmd":"\ud800"}
    public async Task A_malformed_payload_is_dropped_and_counted_and_the_connection_goes_on(bool messagePack, string hex)
    {
        string room = NewRoom();
        using MetricRecorder recorder = new(cluster.NodeA.App.Services, "GrainWire.Server");
        await using TestClient client = await Connect(cluster.NodeA, "alice", messagePack);
        await client.Join(room);

        Assert.True((await client.PublishBytes($"rooms/{room}/cmd/add", Hex(hex))).IsSuccess);

        // Requests are handled in order: an answer to the malformed one would be here before this one's.
        Assert.Equal(1, (await client.Command(room, "add", new { amount = 1 })).GetProperty("d").GetInt32());
        Assert.Equal(2, client.Of(room, "$reply").Count);
        Assert.Equal(1, recorder.Count(Refusals, (ReasonTag, "bad_payload")));
        Assert.True(client.IsConnected);
    }

    /// <summary>
    /// Over the rate limit the gateway looks only for the command to answer, on the path that reads from the
    /// connection. Bytes with nothing to answer must not end it.
    /// </summary>
    [Theory]
    [InlineData(false, "7b22636d64223a22ff227d")]
    [InlineData(false, "7b22636d64223a225c7564383030227d")]
    [InlineData(true, "81 a3636d64 a3ffffff")]
    [InlineData(true, "c1")]
    public async Task A_malformed_payload_over_the_rate_limit_is_refused_and_the_connection_goes_on(bool messagePack, string hex)
    {
        string room = NewRoom();
        await using TestClient client = await Connect(cluster.Strict, "flood-" + Guid.NewGuid().ToString("N"), messagePack);
        for (int i = 0; i < 5; i++)
        {
            await client.PublishBytes($"rooms/{room}/cmd/add", Hex(hex));
        }

        Assert.Equal(MqttClientPublishReasonCode.QuotaExceeded, (await client.PublishBytes($"rooms/{room}/cmd/add", Hex(hex))).ReasonCode);
        await client.Publish($"rooms/{room}/cmd/add", """{"cmd":"named"}""");
        await client.WaitFor(all => all.Any(m => m.Str("cmd") == "named" && m.Code() == "rate-limited"));
        Assert.Single(client.Inbox());
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task A_payload_is_held_to_MaxPayloadBytes_by_its_size_as_JSON()
    {
        string room = NewRoom();
        await using TestClient client = await Connect(own.Node, "alice", messagePack: true);
        await client.Join(room);

        // {"text":"…","pad":0} is 19 bytes around the text. A line break is two bytes in JSON and one in MessagePack,
        // which leaves room for the envelope: the message as a whole is held to the limit by its bytes as they are.
        string fits = new string('\n', 200) + new string('x', MessagePackGatewayFixture.MaxPayloadBytes - 19 - 400);
        Assert.Equal(MessagePackGatewayFixture.MaxPayloadBytes, JsonSerializer.Serialize(new { text = fits, pad = 0 }).Length);
        Assert.Equal("ok", (await client.Command(room, "remember", new { text = fits, pad = 0 })).Status());

        JsonElement over = await client.Command(room, "remember", new { text = fits + "x", pad = 0 });
        Assert.Equal(("rejected", "bad-payload"), (over.Status(), over.Code()));
        Assert.Contains("larger than the gateway accepts once it is JSON", over.Str("reason"));

        // Small on the wire and large as JSON: 1000 bytes, and 6000.
        JsonElement grows = await client.Command(room, "remember", Enumerable.Repeat(false, 1000));
        Assert.Equal(("rejected", "bad-payload"), (grows.Status(), grows.Code()));
    }

    // ---------------------------------------------------------------- limits by the bytes of the format

    [Theory]
    [InlineData(MessagePackGatewayFixture.Falses, true)]    // 72 KB as JSON, 12 KB as MessagePack
    [InlineData(MessagePackGatewayFixture.Halves, false)]   // 48 KB as JSON, 108 KB as MessagePack
    public async Task An_event_is_held_to_the_limit_by_its_bytes_in_the_format_of_each_connection(string text, bool messagePackGetsIt)
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, "bob", messagePack: true);
        await json.Join(room);
        await messagePack.Join(room, create: false);
        (TestClient gets, TestClient loses) = messagePackGetsIt ? (messagePack, json) : (json, messagePack);

        Assert.True((await gets.Publish($"rooms/{room}/cmd/say", JsonSerializer.Serialize(new { d = new { text } }))).IsSuccess);

        Assert.Equal(12_000, Assert.Single(await gets.WaitForType(room, "said")).GetProperty("d").GetProperty("text").GetArrayLength());
        DateTime deadline = DateTime.UtcNow + s_limit;
        while (loses.IsConnected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // As for any message over the limit: that connection ends, and nobody else's.
        Assert.False(loses.IsConnected);
        Assert.Empty(loses.Of(room, "said"));
        Assert.True(gets.IsConnected);
    }

    [Fact]
    public async Task A_catch_up_and_a_page_are_cut_by_their_bytes_in_the_format_of_the_connection()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        string ri = (await json.Join(room)).Str("ri")!;
        for (int i = 0; i < 2; i++)
        {
            // 16 KB as JSON and 35 KB as MessagePack: one message of 64 KB holds two of them as JSON, and one as MessagePack.
            Assert.Equal("ok", (await json.Command(room, "say", new { text = MessagePackGatewayFixture.FewerHalves })).Status());
        }

        await using TestClient messagePack = await Connect(own.Node, "alice", messagePack: true);
        Dictionary<string, object?> back() => new() { ["create"] = false, ["ri"] = ri, ["h"] = 0 };
        await json.Request(room, "sys/join", back());
        await messagePack.Request(room, "sys/join", back());

        JsonElement whole = json.Of(room, "$snapshot")[^1];
        Assert.Equal(2, whole.GetProperty("missed").GetArrayLength());
        Assert.False(whole.TryGetProperty("gap", out _));
        JsonElement cut = Assert.Single(messagePack.Of(room, "$snapshot"));
        Assert.Equal(2, Assert.Single(cut.GetProperty("missed").EnumerateArray()).Num("h"));
        Assert.True(cut.GetProperty("gap").GetBoolean());

        // What was left out is one page back.
        JsonElement page = await messagePack.Request(room, "sys/history", new() { ["before"] = cut.GetProperty("missed")[0].Num("h") });
        Assert.Equal(1, Assert.Single(page.GetProperty("events").EnumerateArray()).Num("h"));
        Assert.False(page.TryGetProperty("next", out _));

        // A page with both is cut as well, and says where to go on.
        page = await messagePack.Request(room, "sys/history");
        Assert.Equal((2L, 2L), (Assert.Single(page.GetProperty("events").EnumerateArray()).Num("h"), page.Num("next")));
        Assert.True(messagePack.IsConnected);
    }

    // ---------------------------------------------------------------- a serializer that does not write JSON

    [Fact]
    public async Task An_event_that_MessagePack_cannot_carry_is_kept_from_those_connections_only_and_logged_once()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient first = await Connect(own.Node, "bob", messagePack: true);
        await using TestClient second = await Connect(own.Node, "carol", messagePack: true);
        await json.Join(room);
        await first.Join(room, create: false);
        await second.Join(room, create: false);

        Assert.Equal("ok", (await json.Command(room, "say", new { text = MessagePackGatewayFixture.Nonsense })).Status());
        Assert.Equal("ok", (await first.Command(room, "add", new { amount = 1 })).Status());

        // The next event arrives for everyone. A member's events are numbered from its own join, so the number that is
        // missing tells the client that it missed one.
        await json.WaitForType(room, "changed");
        foreach ((TestClient member, long lost) in new[] { (first, 2L), (second, 1L) })
        {
            Assert.Equal(lost + 1, Assert.Single(await member.WaitForType(room, "changed")).Num("seq"));
            Assert.DoesNotContain(member.Of(room), m => m.TryGetProperty("seq", out JsonElement number) && number.GetInt64() == lost);
            Assert.Empty(member.Of(room, "said"));
            Assert.Empty(member.Unreadable());
        }

        // In JSON it goes out as it always did, for the client to find out.
        Assert.Contains("\"text\":nonsense", Encoding.UTF8.GetString(Assert.Single(json.Unreadable())));
        LogEntry logged = Assert.Single(ErrorsOf(room));
        Assert.Contains("type said", logged.Message);
        Assert.Matches(@"^System\.Text\.Json\.Json\w*Exception$", logged.ExceptionType);
    }

    [Fact]
    public async Task A_reply_or_a_snapshot_that_MessagePack_cannot_carry_is_not_sent_there_and_the_connection_goes_on()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, "bob", messagePack: true);
        await json.Join(room);
        await messagePack.Join(room, create: false);

        // The result of the command. The command was carried out.
        await messagePack.Publish($"rooms/{room}/cmd/blob", """{"cmd":"lost","d":{"size":4}}""");
        Assert.Equal(2, (await messagePack.Command(room, "add", new { amount = 1 })).GetProperty("d").GetInt32());
        Assert.DoesNotContain(messagePack.Inbox(), m => m.Str("cmd") == "lost");
        Assert.Contains("type $reply", Assert.Single(ErrorsOf(room)).Message);

        // The view of the room, which the reply does not carry: that one arrives.
        Assert.Equal("ok", (await json.Command(room, "remember", new { text = MessagePackGatewayFixture.Nonsense })).Status());
        int before = messagePack.Of(room, "$snapshot").Count;
        JsonElement synced = await messagePack.Sync(room, null, null, -1);
        Assert.Equal(("ok", "resynced"), (synced.Status(), synced.Code()));
        Assert.Equal(before, messagePack.Of(room, "$snapshot").Count);
        Assert.Contains("type $snapshot", ErrorsOf(room)[^1].Message);
        Assert.Equal(2, ErrorsOf(room).Count);
        Assert.Empty(messagePack.Unreadable());
        Assert.True(messagePack.IsConnected);
    }

    /// <summary>Joins a new room over JSON and keeps the texts in it, one event each, at the history positions from 1.</summary>
    private static async Task<string> Keep(TestClient json, string room, params string[] texts)
    {
        string ri = (await json.Join(room)).Str("ri")!;
        foreach (string text in texts)
        {
            Assert.Equal("ok", (await json.Command(room, "say", new { text })).Status());
        }

        return ri;
    }

    private static List<long> Positions(JsonElement message, string name) =>
        [.. message.GetProperty(name).EnumerateArray().Select(kept => kept.Num("h"))];

    [Fact]
    public async Task A_kept_event_that_MessagePack_cannot_carry_does_not_keep_a_client_from_the_snapshot_and_the_newer_ones()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, "alice", messagePack: true);
        string ri = await Keep(json, room, "one", MessagePackGatewayFixture.TooLarge, "three");
        Dictionary<string, object?> back() => new() { ["create"] = false, ["ri"] = ri, ["h"] = 1 };
        Assert.Equal("ok", (await json.Request(room, "sys/join", back())).Status());
        Assert.Equal("ok", (await messagePack.Request(room, "sys/join", back())).Status());

        // JSON carries both, and nothing is missing.
        JsonElement whole = json.Of(room, "$snapshot")[^1];
        Assert.Equal([2, 3], Positions(whole, "missed"));
        Assert.Contains("1e400", whole.GetProperty("missed")[0].GetRawText());
        Assert.False(whole.TryGetProperty("gap", out _));

        // The reply comes after the snapshot it names, so that one is here. What it has is what the other one has.
        JsonElement cut = Assert.Single(messagePack.Of(room, "$snapshot"));
        Assert.Equal([3], Positions(cut, "missed"));
        Assert.Equal("three", cut.GetProperty("missed")[0].GetProperty("d").Str("text"));
        Assert.True(cut.GetProperty("gap").GetBoolean());
        Assert.Equal((3L, 1L), (cut.Num("h"), cut.Num("after")));
        MessagePackSample.AssertSame(whole.GetProperty("d").GetRawText(), cut.GetProperty("d").GetRawText());
        MessagePackSample.AssertSame(whole.GetProperty("members").GetRawText(), cut.GetProperty("members").GetRawText());

        // The operator is told which event it is, once for the one message.
        LogEntry logged = Assert.Single(ErrorsOf(room));
        Assert.Contains("$snapshot", logged.Message);
        Assert.Contains("without 1 of its kept events", logged.Message);
        Assert.Contains("said at history position 2", logged.Message);
        Assert.Matches(@"^System\.Text\.Json\.Json\w*Exception$", logged.ExceptionType);

        // The same for a sync from a client that is behind.
        JsonElement synced = await messagePack.Request(room, "sys/sync", new() { ["ri"] = ri, ["se"] = cut.Str("se"), ["seq"] = -1, ["h"] = 0 });
        Assert.Equal("resynced", synced.Code());
        Assert.Equal([3], Positions(messagePack.Of(room, "$snapshot")[1], "missed"));
        Assert.Contains("without 2 of its kept events", ErrorsOf(room)[^1].Message);
        Assert.Empty(messagePack.Unreadable());
    }

    [Fact]
    public async Task A_snapshot_has_no_catch_up_and_tells_of_a_gap_when_MessagePack_cannot_carry_the_newest_kept_event()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, "alice", messagePack: true);
        string ri = await Keep(json, room, "one", "two", MessagePackGatewayFixture.TooLarge);

        Assert.Equal("ok", (await messagePack.Request(room, "sys/join", new() { ["create"] = false, ["ri"] = ri, ["h"] = 1 })).Status());

        JsonElement cut = Assert.Single(messagePack.Of(room, "$snapshot"));
        Assert.False(cut.TryGetProperty("missed", out _));
        Assert.True(cut.GetProperty("gap").GetBoolean());
        Assert.Equal(3, cut.Num("h"));
        Assert.Equal("alice", cut.GetProperty("d").Str("viewer"));

        // A client then pages back from the snapshot's place, and finds what it was not given.
        JsonElement page = await messagePack.Request(room, "sys/history", new() { ["ri"] = ri, ["before"] = 4 });
        Assert.Equal([1, 2], Positions(page, "events"));
        Assert.False(page.TryGetProperty("next", out _));
    }

    [Fact]
    public async Task A_page_of_history_leaves_out_only_the_event_that_MessagePack_cannot_carry_and_paging_goes_past_it()
    {
        string room = NewRoom();
        await using TestClient json = await Connect(own.Node, "alice", messagePack: false);
        await using TestClient messagePack = await Connect(own.Node, "alice", messagePack: true);
        string ri = await Keep(json, room, "one", MessagePackGatewayFixture.TooLarge, "three");
        await messagePack.Join(room, create: false);

        JsonElement page = await messagePack.Request(room, "sys/history");
        Assert.Equal("history", page.Code());
        Assert.Equal([1, 3], Positions(page, "events"));
        Assert.False(page.TryGetProperty("next", out _));
        LogEntry logged = Assert.Single(ErrorsOf(room));
        Assert.Contains("$reply", logged.Message);
        Assert.Contains("without 1 of its kept events", logged.Message);
        Assert.Contains("said at history position 2", logged.Message);

        // One at a time: the page that would hold the event is empty and says where to go on.
        Assert.Equal(["3 next 3", " next 2", "1 end"], await PageThrough(messagePack));
        Assert.Equal(["3 next 3", "2 next 2", "1 end"], await PageThrough(json));
        Assert.Equal([1, 2, 3], Positions(await json.Request(room, "sys/history"), "events"));
        Assert.Equal(2, ErrorsOf(room).Count);

        async Task<List<string>> PageThrough(TestClient client)
        {
            List<string> pages = [];
            long? before = null;
            do
            {
                Dictionary<string, object?> body = new() { ["ri"] = ri, ["limit"] = 1 };
                if (before is { } position)
                {
                    body["before"] = position;
                }

                JsonElement one = await client.Request(room, "sys/history", body);
                before = one.TryGetProperty("next", out JsonElement next) ? next.GetInt64() : null;
                pages.Add($"{string.Join(',', Positions(one, "events"))} {(before is null ? "end" : "next " + before)}");
            }
            while (before is not null && pages.Count < 10);

            return pages;
        }
    }

    [Fact]
    public async Task A_kept_notice_that_MessagePack_cannot_carry_does_not_keep_a_user_from_the_other_notices()
    {
        const string Channel = "$user/me";
        string player = "user-" + Guid.NewGuid().ToString("N");
        await using TestClient json = await Connect(own.Node, player, messagePack: false);
        await json.Join(Channel);
        IRoomCommands commands = own.Node.App.Services.GetRequiredService<IRoomCommands>();
        foreach (string game in new[] { "g1", MessagePackGatewayFixture.TooLarge, "g3" })
        {
            Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(player), "invite", new { game }, keep: true));
        }

        await using TestClient messagePack = await Connect(own.Node, player, messagePack: true);
        Assert.Equal("ok", (await messagePack.Request(Channel, "sys/join", new() { ["h"] = 0 })).Status());

        JsonElement cut = Assert.Single(messagePack.Of(Channel, "$snapshot"));
        Assert.Equal([3], Positions(cut, "missed"));
        Assert.True(cut.GetProperty("gap").GetBoolean());
        Assert.Equal([1, 3], Positions(await messagePack.Request(Channel, "sys/history"), "events"));
    }

    // ---------------------------------------------------------------- numbers of the browser client

    /// <summary>
    /// The bytes that clients/ts writes for this command: its test "writes a nanosecond timestamp as the integer a
    /// room reads as a long" has the same ones.
    /// </summary>
    [Fact]
    public async Task A_whole_number_beyond_2_to_the_53_from_the_browser_client_reaches_a_handler_that_takes_a_long()
    {
        string room = NewRoom();
        await using TestClient client = await Connect(cluster.NodeA, "alice", messagePack: true);
        await client.Join(room);

        await client.PublishBytes($"rooms/{room}/cmd/stamp", Hex("82 a3636d64 a27473 a164 81 a26174 cf17979cfe362a0000"));

        JsonElement reply = (await client.WaitFor(all => all.Any(m => m.Str("cmd") == "ts"))).Single(m => m.Str("cmd") == "ts");
        Assert.Equal("ok", reply.Status());
        Assert.Equal(1_700_000_000_000_000_000, reply.Num("d"));
    }

    private List<LogEntry> ErrorsOf(string room) =>
        [.. own.Log.Entries().Where(e => e.Level == LogLevel.Error && e.Names(LogIds.Address(room), LogIds.For(own.Node.App.Services)))];
}

/// <summary>
/// A silo with a gateway that has user channels and small limits, and a serializer that writes for a few texts what a
/// test wants on the wire: payloads of very different size in the two formats, one that is no JSON, and one that only
/// JSON can carry.
/// </summary>
public sealed class MessagePackGatewayFixture : IAsyncLifetime
{
    public const int MaxPayloadBytes = 4096;
    public const string Falses = "write-falses";
    public const string Halves = "write-halves";
    public const string FewerHalves = "write-fewer-halves";
    public const string Nonsense = "write-nonsense";

    /// <summary>Written as <c>1e400</c>: valid JSON, and a number no double holds.</summary>
    public const string TooLarge = "write-too-large";

    public TestNode Node { get; private set; } = null!;

    public LogCapture Log { get; } = new("GrainWire.Server");

    public async Task InitializeAsync() => Node = await TestNode.StartSiloWithGateway(
        new TestClusterInfo(),
        primary: true,
        options =>
        {
            options.UserChannels = true;
            options.MaxPayloadBytes = MaxPayloadBytes;
            options.MaxOutgoingBytes = 64 * 1024;
            options.RoomCreationsPerMinute = 1000;
        },
        services =>
        {
            Log.AddTo(services);
            services.AddSingleton<IRoomSerializer, WritingSerializer>();
        });

    public async Task DisposeAsync() => await Node.DisposeAsync();

    private sealed class WritingSerializer : IRoomSerializer
    {
        private readonly JsonRoomSerializer _json = new();

        public byte[]? Serialize(object? value) => _json.Serialize(value) is { } json
            ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(json)
                .Replace($"\"{Falses}\"", Repeated("false", 12_000), StringComparison.Ordinal)
                .Replace($"\"{Halves}\"", Repeated("0.5", 12_000), StringComparison.Ordinal)
                .Replace($"\"{FewerHalves}\"", Repeated("0.5", 3_900), StringComparison.Ordinal)
                .Replace($"\"{Nonsense}\"", "nonsense", StringComparison.Ordinal)
                .Replace($"\"{TooLarge}\"", "1e400", StringComparison.Ordinal)
                .Replace("\"xxxx\"", "nonsense", StringComparison.Ordinal))
            : null;

        public object? Deserialize(byte[] data, Type type) => _json.Deserialize(data, type);

        private static string Repeated(string element, int count) => "[" + string.Join(',', Enumerable.Repeat(element, count)) + "]";
    }
}
