using System.Text;
using System.Text.Json;
using GrainWire.Server;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;

namespace GrainWire.Tests;

/// <summary>End to end: real MQTT clients over WebSockets against two silos with gateways and one standalone gateway.</summary>
[Collection(GatewayCollection.Name)]
public class GatewayTests(GatewayClusterFixture cluster)
{
    private static string NewRoom(string type = "counter") => $"{type}/{Guid.NewGuid():N}";

    private static bool IsPresence(System.Text.Json.JsonElement message, string player, string status) =>
        message.GetProperty("t").GetString() == "$presence" && message.GetProperty("d").Str("player") == player && message.GetProperty("d").Str("status") == status;

    private static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Every_connection_is_told_the_version_of_the_protocol()
    {
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        Assert.Equal(["1"], alice.ConnackProperties("gw-protocol"));
    }

    // The room tests that carry a QoS run twice: as both GrainWire clients publish and subscribe by default
    // (commands at QoS 1, the inbox at QoS 0), and with both at QoS 2.

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    public async Task Two_players_on_different_servers_share_a_room(int commandQoS, int inboxQoS)
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", inboxQoS: inboxQoS, commandQoS: commandQoS);
        await using TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob", inboxQoS: inboxQoS, commandQoS: commandQoS);
        Assert.Equal(inboxQoS, alice.GrantedInboxQoS);
        Assert.Equal("alice", Encoding.UTF8.GetString(alice.ConnectResult.UserProperties.Single(p => p.Name == "gw-player").ValueBuffer.Span));

        JsonElement created = await alice.Join(room, options: new { start = 10 });
        Assert.Equal(("ok", "created"), (created.Status(), created.Code()));
        JsonElement snapshot = Assert.Single(alice.Of(room, "$snapshot"));
        Assert.Equal(0, snapshot.Num("at"));
        Assert.Equal(10, snapshot.GetProperty("d").Num("value"));
        Assert.Equal("owner", snapshot.GetProperty("you").Str("role"));
        Assert.Equal(created.Str("ri"), snapshot.Str("ri"));

        JsonElement joined = await bob.Join(room, create: false);
        Assert.Equal(("ok", "joined"), (joined.Status(), joined.Code()));
        Assert.Equal(2, Assert.Single(bob.Of(room, "$snapshot")).GetProperty("members").GetArrayLength());
        JsonElement presence = (await alice.WaitForType(room, "$presence")).Single();
        Assert.Equal(1, presence.Num("seq"));
        Assert.Equal("bob", presence.GetProperty("d").Str("player"));

        JsonElement reply = await alice.Command(room, "add", new { amount = 5 }, ri: created.Str("ri"));
        Assert.Equal("ok", reply.Status());
        Assert.Equal(15, reply.GetProperty("d").GetInt32());

        JsonElement seenByBob = (await bob.WaitForType(room, "changed")).Single();
        Assert.Equal(1, seenByBob.Num("seq"));
        Assert.Equal(15, seenByBob.GetProperty("d").Num("value"));
        Assert.Equal(snapshot.Str("se"), seenByBob.Str("se"));
        JsonElement seenByAlice = (await alice.WaitForType(room, "changed")).Single();
        Assert.Equal(2, seenByAlice.Num("seq"));

        // Every message came at the QoS the inbox was granted.
        Assert.Equal([inboxQoS], alice.ReceivedQoS());
        Assert.Equal([inboxQoS], bob.ReceivedQoS());
    }

    [Fact]
    public async Task Requests_are_refused_with_a_clear_code_when_they_cannot_be_routed()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");

        JsonElement notJoined = await alice.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (notJoined.Status(), notJoined.Code()));

        JsonElement noSuchRoom = await alice.Join(room, create: false);
        Assert.Equal(("error", "room-not-found"), (noSuchRoom.Status(), noSuchRoom.Code()));

        JsonElement noSuchType = await alice.Join("nonsense/abc");
        Assert.Equal(("error", "unknown-room-type"), (noSuchType.Status(), noSuchType.Code()));

        JsonElement noSuchSys = await alice.Request(room, "sys/explode");
        Assert.Equal(("error", "unknown-command"), (noSuchSys.Status(), noSuchSys.Code()));

        await alice.Join(room);
        JsonElement rejected = await alice.Command(room, "add-then-reject", new { amount = 1 });
        Assert.Equal(("rejected", "custom-code", "nope"), (rejected.Status(), rejected.Code(), rejected.Str("reason")));
    }

    [Fact]
    public async Task A_connection_can_only_subscribe_to_its_own_inbox()
    {
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient mallory = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "mallory");

        foreach (string? topic in new[] { alice.InboxTopic, "clients/+/inbox", "#", "rooms/#", $"$share/group/{mallory.InboxTopic}" })
        {
            MqttClientSubscribeResult result = await mallory.Subscribe(topic);
            Assert.True((int)result.Items.Single().ResultCode >= 0x80, $"{topic} was granted");
        }
    }

    [Fact]
    public async Task Clients_cannot_publish_to_each_other()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient mallory = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "mallory");
        await alice.Join(room);

        string fake = """{"t":"moved","room":"x/y","seq":1}""";
        Assert.False((await mallory.Publish(alice.InboxTopic, fake)).IsSuccess);
        Assert.False((await mallory.Publish("rooms/counter/abc/evt", fake)).IsSuccess);
        Assert.False((await mallory.Publish("some/other/topic", fake)).IsSuccess);
        Assert.False((await mallory.Publish($"rooms/{room}/cmd/add", """{"d":{"amount":1}}""", retain: true)).IsSuccess);

        // A command for a room mallory never joined is accepted by the broker but goes nowhere.
        Assert.True((await mallory.Publish($"rooms/{room}/cmd/add", """{"d":{"amount":1}}""")).IsSuccess);
        await Task.Delay(300);
        Assert.DoesNotContain(alice.Inbox(), m => m.Str("t") is "moved" or "changed");
    }

    [Fact]
    public async Task A_will_message_cannot_reach_another_client()
    {
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");

        // A CONNECT that carries a Will is refused, so there is no Will to send.
        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "mallory", configure: o => o
            .WithWillTopic(alice.InboxTopic)
            .WithWillPayload("""{"t":"$closed","room":"x/y","d":{"reason":"kicked"}}""")));
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, refused.Code);
        await Task.Delay(500);
        Assert.Empty(alice.Inbox());
    }

    [Fact]
    public async Task Connections_that_do_not_follow_the_session_rules_are_refused()
    {
        string url = cluster.NodeA.MqttUrl;
        ConnectRefusedException shortId = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "alice", clientId: "short"));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, shortId.Code);
        Assert.Contains("16 to 128", shortId.Reason);
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "alice", clientId: "$grainwire-0123456789"));
        await Assert.ThrowsAnyAsync<Exception>(() => TestClient.ConnectAsync(url, "alice", configure: o => o.WithProtocolVersion(MqttProtocolVersion.V311)));
        ConnectRefusedException noUser = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "", configure: o => o.WithCredentials("", "x")));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, noUser.Code);
    }

    [Fact]
    public async Task A_connection_authenticated_as_the_server_is_refused()
    {
        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(cluster.NodeA.MqttUrl, PlayerId.Server.Value));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, refused.Code);
        Assert.Contains("reserved", refused.Reason);
    }

    [Fact]
    public async Task Server_code_sends_rooms_commands_from_a_silo_and_from_a_host_that_is_only_an_Orleans_client()
    {
        string room = NewRoom();
        RoomAddress address = new("counter", room["counter/".Length..]);
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await alice.Join(room);

        IRoomCommands inSilo = cluster.NodeB.App.Services.GetRequiredService<IRoomCommands>();
        RoomCommandResult fromSilo = await inSilo.SendAsync(address, "server-add", new { amount = 2 }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, fromSilo.Data.As<int>());

        IRoomCommands inClient = cluster.Strict.App.Services.GetRequiredService<IRoomCommands>();
        RoomCommandResult fromClient = await inClient.SendAsync(address, "server-add", new { amount = 3 }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(5, fromClient.Data.As<int>());

        List<JsonElement> changed = await alice.WaitForType(room, "changed", count: 2);
        Assert.Equal([2, 5], changed.Select(m => m.GetProperty("d").GetProperty("value").GetInt32()));
        Assert.All(changed, m => Assert.Equal("$server", m.GetProperty("d").Str("by")));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    public async Task A_retried_command_is_applied_once(int commandQoS, int inboxQoS)
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", inboxQoS: inboxQoS, commandQoS: commandQoS);
        await alice.Join(room);
        JsonElement first = await alice.Command(room, "add", new { amount = 2 }, commandId: "same-id-1");
        JsonElement retry = await alice.Request(room, "cmd/add", new() { ["d"] = new { amount = 2 } }, commandId: "same-id-1");
        Assert.Equal(2, first.GetProperty("d").GetInt32());
        Assert.Equal(2, alice.Inbox().Last(m => m.Str("t") == "$reply").GetProperty("d").GetInt32());
        Assert.Equal("ok", retry.Status());
        await Task.Delay(200);
        Assert.Single(alice.Of(room, "changed"));
    }

    [Fact]
    public async Task Fire_and_forget_commands_get_no_reply()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await alice.Join(room);
        await alice.Publish($"rooms/{room}/cmd/add", """{"cmd":"quiet","noreply":true,"d":{"amount":1}}""");
        await alice.WaitForType(room, "changed");
        Assert.DoesNotContain(alice.Inbox(), m => m.Str("t") == "$reply" && m.Str("cmd") == "quiet");
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    public async Task A_player_who_drops_shows_as_reconnecting_and_gets_the_state_back_on_another_server(int commandQoS, int inboxQoS)
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice", inboxQoS: inboxQoS, commandQoS: commandQoS);
        TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob", inboxQoS: inboxQoS, commandQoS: commandQoS);
        await alice.Join(room);
        await bob.Join(room, create: false);
        await alice.Command(room, "add", new { amount = 3 });

        bob.Abort();
        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "reconnecting")));
        await alice.Command(room, "add", new { amount = 4 });   // bob misses this one

        await using TestClient bobAgain = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "bob", clientId: bob.ClientId, inboxQoS: inboxQoS, commandQoS: commandQoS);
        JsonElement rejoined = await bobAgain.Join(room, create: false);
        Assert.Equal(("ok", "joined"), (rejoined.Status(), rejoined.Code()));
        JsonElement snapshot = Assert.Single(bobAgain.Of(room, "$snapshot"));
        Assert.Equal(7, snapshot.GetProperty("d").Num("value"));
        Assert.Equal(2, snapshot.Num("at"));
        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "online")));

        await alice.Command(room, "add", new { amount = 1 });
        JsonElement next = (await bobAgain.WaitForType(room, "changed")).Single();
        Assert.Equal(3, next.Num("seq"));
    }

    [Fact]
    public async Task When_the_grace_period_runs_out_the_others_are_told_the_player_left()
    {
        string room = NewRoom("short-grace");
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);
        await bob.DisposeAsync();   // a clean disconnect counts the same

        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "reconnecting")));
        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "left")));
        Assert.Contains(alice.Of(room), m => m.Str("t") == "departed");
    }

    [Fact]
    public async Task A_kicked_connection_is_told_and_is_out_of_the_room()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
        JsonElement closed = (await bob.WaitForType(room, "$closed")).Single();
        Assert.Equal("kicked", closed.GetProperty("d").Str("reason"));
        Assert.Equal("bye", closed.GetProperty("d").Str("message"));

        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
    }

    [Fact]
    public async Task Two_tabs_of_one_player_both_follow_the_room()
    {
        string room = NewRoom();
        await using TestClient tab1 = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient tab2 = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "alice");
        await tab1.Join(room);
        await tab2.Join(room, create: false);
        await tab1.Command(room, "add", new { amount = 1 });
        JsonElement first = (await tab1.WaitForType(room, "changed")).Single();
        JsonElement second = (await tab2.WaitForType(room, "changed")).Single();
        Assert.Equal(first.Num("seq"), second.Num("seq"));
        Assert.DoesNotContain(tab1.Inbox(), m => m.Str("t") == "$presence");
    }

    [Fact]
    public async Task Leaving_detaches_only_that_connection()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        JsonElement left = await bob.Request(room, "sys/leave");
        Assert.Equal(("ok", "left"), (left.Status(), left.Code()));
        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "reconnecting")));
        await alice.Command(room, "add", new { amount = 1 });
        await Task.Delay(200);
        Assert.Empty(bob.Of(room, "changed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_standalone_gateway_enforces_its_limits(bool messagePack)
    {
        string url = cluster.Strict.MqttUrl;
        string room = NewRoom();
        string carolName = "carol-" + messagePack;
        await using TestClient carol = await TestClient.ConnectAsync(url, carolName, messagePack: messagePack);
        Assert.Equal("created", (await carol.Join(room)).Code());

        // Payload size.
        MqttClientPublishResult big = await carol.Publish($"rooms/{room}/cmd/add", "{\"d\":{\"amount\":1,\"pad\":\"" + new string('x', 600) + "\"}}");
        Assert.False(big.IsSuccess);

        // Rooms per connection (2).
        Assert.Equal("created", (await carol.Join(NewRoom())).Code());
        JsonElement third = await carol.Join(NewRoom());
        Assert.Equal(("rejected", "too-many-rooms"), (third.Status(), third.Code()));

        // Connections per player (2).
        await using TestClient second = await TestClient.ConnectAsync(url, carolName);
        ConnectRefusedException tooMany = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, carolName));
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, tooMany.Code);

        // Command rate: a burst of 5 (4 were used above), then refused, with a reply that says why.
        int refused = 0;
        for (int i = 0; i < 6; i++)
        {
            MqttClientPublishResult result = await carol.Publish($"rooms/{room}/cmd/add", "{\"cmd\":\"burst-" + i + "\",\"d\":{\"amount\":1}}");
            if (!result.IsSuccess)
            {
                refused++;
            }
        }

        Assert.True(refused >= 4, $"only {refused} publishes were refused");
        await carol.WaitFor(all => all.Any(m => m.Str("t") == "$reply" && m.Str("code") == "rate-limited"));
    }

    [Fact]
    public async Task A_player_can_only_create_so_many_rooms_per_minute_but_can_still_join()
    {
        string url = cluster.Strict.MqttUrl;
        string existing = NewRoom();
        await using TestClient owner = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "owner");
        await owner.Join(existing);

        int created = 0;
        for (int i = 0; i < 4; i++)
        {
            // A fresh connection each time, so the per-connection limits do not get in the way.
            await using TestClient dave = await TestClient.ConnectAsync(url, "dave");
            JsonElement reply = await dave.Join(NewRoom());
            if (reply.Code() == "created")
            {
                created++;
            }
            else
            {
                Assert.Equal(("rejected", "rate-limited"), (reply.Status(), reply.Code()));
            }
        }

        Assert.Equal(3, created);
        await using TestClient again = await TestClient.ConnectAsync(url, "dave");
        Assert.Equal("joined", (await again.Join(existing)).Code());
    }

    // Requests that arrive together must not all pass one check of the limit.
    [Fact]
    public async Task Room_creations_that_arrive_together_cannot_exceed_the_limit_per_minute()
    {
        string url = cluster.Strict.MqttUrl;   // 3 creations per minute, 2 connections per player, 2 rooms per connection
        await using TestClient one = await TestClient.ConnectAsync(url, "frank");
        await using TestClient two = await TestClient.ConnectAsync(url, "frank");
        JsonElement[] replies = await Task.WhenAll(one.Join(NewRoom()), two.Join(NewRoom()), one.Join(NewRoom()), two.Join(NewRoom()));

        Assert.Equal(3, replies.Count(r => r.Code() == "created"));
        JsonElement refused = Assert.Single(replies, r => r.Code() != "created");
        Assert.Equal(("rejected", "rate-limited"), (refused.Status(), refused.Code()));
    }

    [Fact]
    public async Task A_burst_of_connections_cannot_exceed_the_limit_per_player()
    {
        string url = cluster.Strict.MqttUrl;   // 2 connections per player
        TestClient?[] clients = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            try
            {
                return await TestClient.ConnectAsync(url, "erin");
            }
            catch (Exception)
            {
                // Refused at CONNECT, or disconnected again before it could subscribe.
                return null;
            }
        }));

        try
        {
            await Task.Delay(500);
            Assert.Equal(2, clients.Count(c => c is { IsConnected: true }));
        }
        finally
        {
            foreach (TestClient? client in clients)
            {
                if (client is not null)
                {
                    await client.DisposeAsync();
                }
            }
        }

        // The count did not drift: once they are gone, the player has exactly two slots again.
        TestClient? first = null;
        for (int attempt = 0; first is null; attempt++)
        {
            try
            {
                first = await TestClient.ConnectAsync(url, "erin");
            }
            catch (ConnectRefusedException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }

        await using TestClient firstAgain = first;
        await using TestClient second = await TestClient.ConnectAsync(url, "erin");
        ConnectRefusedException tooMany = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "erin"));
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, tooMany.Code);
    }

    [Fact]
    public async Task A_player_at_the_limit_can_reconnect_with_a_client_id_it_still_has_open()
    {
        string url = cluster.Strict.MqttUrl;   // 2 connections per player
        TestClient first = await TestClient.ConnectAsync(url, "gina");
        await using TestClient second = await TestClient.ConnectAsync(url, "gina");

        // The tab reconnects before the gateway has noticed that its old connection is gone. The new connection
        // takes the old one's place, and its slot with it: the player needs no third one.
        TestClient firstAgain = await TestClient.ConnectAsync(url, "gina", clientId: first.ClientId);
        await Until(() => !first.IsConnected, "the connection that was taken over to be closed");
        Assert.True(second.IsConnected);
        Assert.Equal("created", (await firstAgain.Join(NewRoom())).Code());

        // The takeover neither used a slot nor freed one: the player still has exactly two.
        ConnectRefusedException tooMany = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "gina"));
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, tooMany.Code);
        Assert.Equal("Too many connections for this player.", tooMany.Reason);

        // And the count did not drift: when the inherited slot is given back, exactly one connection fits again.
        await firstAgain.DisposeAsync();
        TestClient? third = null;
        for (int attempt = 0; third is null; attempt++)
        {
            try
            {
                third = await TestClient.ConnectAsync(url, "gina");
            }
            catch (ConnectRefusedException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }

        await using TestClient thirdAgain = third;
        tooMany = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(url, "gina"));
        Assert.Equal(MqttClientConnectResultCode.QuotaExceeded, tooMany.Code);
        first.Abort();
    }

    [Fact]
    public async Task A_client_id_that_is_open_for_another_player_is_refused()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await alice.Join(room);

        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "mallory", clientId: alice.ClientId));
        Assert.Equal(MqttClientConnectResultCode.ClientIdentifierNotValid, refused.Code);
        Assert.Equal("The client id is in use.", refused.Reason);

        // Alice was not cut off: her connection and her place in the room are as they were.
        Assert.True(alice.IsConnected);
        JsonElement reply = await alice.Command(room, "add", new { amount = 1 });
        Assert.Equal("ok", reply.Status());
        Assert.DoesNotContain(alice.Inbox(), m => m.Str("t") == "$closed");
    }

    /// <summary>
    /// A reply is addressed by client id, so that a tab that reconnects still gets the answer to what it asked
    /// before. A client id is kept from other players only while its connection is open: after that another player
    /// may connect with it, and must not get an answer that was made for the player who asked.
    /// </summary>
    [Theory]
    [InlineData("alice", false, false, true)]
    [InlineData("alice", true, true, true)]
    [InlineData("mallory", false, false, false)]
    // The answer is in the format of the connection that asked, which the next one of the same player may not use.
    [InlineData("alice", false, true, false)]
    [InlineData("alice", true, false, false)]
    public async Task A_reply_follows_its_client_id_to_the_same_players_next_connection_and_to_nobody_elses(string nextPlayer, bool askedInMessagePack, bool nextInMessagePack, bool getsTheReply)
    {
        string url = cluster.NodeA.MqttUrl;
        string roomId = Guid.NewGuid().ToString("N");
        string room = $"counter/{roomId}";
        await using TestClient bob = await TestClient.ConnectAsync(url, "bob");
        TestClient alice = await TestClient.ConnectAsync(url, "alice", messagePack: askedInMessagePack);
        TestClient? next = null;
        try
        {
            await alice.Join(room);
            await bob.Join(room, create: false);

            // The room has Alice's command and does not answer it yet.
            Assert.True((await alice.Publish($"rooms/{room}/cmd/hold", """{"cmd":"asked-by-alice"}""")).IsSuccess);
            await Until(() => CounterRoomBase.Held.ContainsKey(roomId), "the hold command to reach the room");

            // Alice's connection ends. Her client id is free once the gateway has noticed; until then it is refused.
            alice.Abort();
            for (int attempt = 0; next is null; attempt++)
            {
                try
                {
                    next = await TestClient.ConnectAsync(url, nextPlayer, clientId: alice.ClientId, messagePack: nextInMessagePack);
                }
                catch (ConnectRefusedException) when (attempt < 50)
                {
                    await Task.Delay(100);
                }
            }

            // The room answers. The gateway detaches Alice's old connection only after it has dealt with that answer,
            // so once Bob has seen her drop, the answer has gone wherever it was going.
            CounterRoomBase.Held[roomId].TrySetResult();
            await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "reconnecting")));

            // Messages to one connection arrive in the order they were sent: whatever was sent before this request's
            // reply is in the inbox when the reply is.
            await next.Join(NewRoom());
            Assert.Empty(next.Unreadable());
            Assert.Equal(getsTheReply, next.Inbox().Any(m => m.Str("cmd") == "asked-by-alice"));
        }
        finally
        {
            if (CounterRoomBase.Held.TryRemove(roomId, out TaskCompletionSource? held))
            {
                held.TrySetResult();
            }

            alice.Abort();
            if (next is not null)
            {
                await next.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_that_is_one_too_many_is_refused_with_a_reply_that_names_it(bool messagePack)
    {
        const int MaxPendingRequests = 32;   // the default
        string url = cluster.NodeA.MqttUrl;
        string roomId = Guid.NewGuid().ToString("N");
        string room = $"counter/{roomId}";
        await using TestClient alice = await TestClient.ConnectAsync(url, "alice", messagePack: messagePack);
        try
        {
            await alice.Join(room);

            // One request is with the room, which does not answer, and as many as may wait are behind it.
            Assert.True((await alice.Publish($"rooms/{room}/cmd/hold", """{"cmd":"held"}""")).IsSuccess);
            await Until(() => CounterRoomBase.Held.ContainsKey(roomId), "the hold command to reach the room");
            for (int i = 1; i <= MaxPendingRequests; i++)
            {
                Assert.True((await alice.Publish($"rooms/{room}/cmd/add", "{\"cmd\":\"waiting-" + i + "\",\"d\":{\"amount\":1}}")).IsSuccess);
            }

            // The next one is refused in the acknowledgement of its publish, and in a reply that carries its command id.
            MqttClientPublishResult refused = await alice.Publish($"rooms/{room}/cmd/add", """{"cmd":"one-too-many","d":{"amount":1}}""");
            Assert.False(refused.IsSuccess);
            Assert.Equal(MqttClientPublishReasonCode.QuotaExceeded, refused.ReasonCode);
            List<JsonElement> inbox = await alice.WaitFor(all => all.Any(m => m.Str("cmd") == "one-too-many"));
            JsonElement reply = inbox.Single(m => m.Str("cmd") == "one-too-many");
            Assert.Equal(("rejected", "too-many-requests"), (reply.Status(), reply.Code()));

            // The requests that were accepted are all handled, in order, once the room answers again.
            CounterRoomBase.Held[roomId].TrySetResult();
            inbox = await alice.WaitFor(all => all.Any(m => m.Str("cmd") == "waiting-" + MaxPendingRequests));
            Assert.Equal(MaxPendingRequests, inbox.Single(m => m.Str("cmd") == "waiting-" + MaxPendingRequests).GetProperty("d").GetInt32());
            // The last event may come after the last reply (docs/protocol.md, "Replies").
            Assert.Equal(MaxPendingRequests, (await alice.WaitForType(room, "changed", MaxPendingRequests)).Count);
        }
        finally
        {
            if (CounterRoomBase.Held.TryRemove(roomId, out TaskCompletionSource? held))
            {
                held.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task A_gateway_capped_at_QoS_1_grants_the_inbox_at_1_and_delivers_at_1()
    {
        await using TestClient ivan = await TestClient.ConnectAsync(cluster.Strict.MqttUrl, "ivan", inboxQoS: 2);   // the strict gateway's MaxQoS is 1
        Assert.Equal(1, ivan.GrantedInboxQoS);

        string room = NewRoom();
        Assert.Equal("created", (await ivan.Join(room)).Code());
        Assert.Equal([1], ivan.ReceivedQoS());
    }

    [Fact]
    public async Task A_connection_that_unsubscribes_from_its_inbox_gets_nothing_more()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);
        int before = bob.Inbox().Count;

        await bob.Unsubscribe(bob.InboxTopic);
        await alice.Command(room, "add", new { amount = 1 });
        await alice.WaitForType(room, "changed");
        await Task.Delay(300);

        Assert.Equal(before, bob.Inbox().Count);
    }

    [Fact]
    public void The_development_authenticator_refuses_to_run_in_production()
    {
        FakeEnvironment production = new(Environments.Production);
        Assert.Throws<InvalidOperationException>(() => new DevelopmentAuthenticator(production, new GrainWireGatewayOptions(), NullLogger<DevelopmentAuthenticator>.Instance));
        _ = new DevelopmentAuthenticator(production, new GrainWireGatewayOptions { AllowDevelopmentAuthenticatorInProduction = true }, NullLogger<DevelopmentAuthenticator>.Instance);
        _ = new DevelopmentAuthenticator(new FakeEnvironment(Environments.Development), new GrainWireGatewayOptions(), NullLogger<DevelopmentAuthenticator>.Instance);
    }

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    // ---------------------------------------------------------------- kept events (message retention)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_player_who_comes_back_gets_the_kept_events_they_missed_inside_the_snapshot_and_can_page_back(bool messagePack)
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        TestClient bob = await TestClient.ConnectAsync(cluster.NodeB.MqttUrl, "bob");
        string ri = (await alice.Join(room)).Str("ri")!;
        await bob.Join(room, create: false);
        Assert.False(Assert.Single(bob.Of(room, "$snapshot")).TryGetProperty("h", out _));   // nothing kept yet

        await alice.Command(room, "say", new { text = "one" });
        System.Text.Json.JsonElement live = (await bob.WaitForType(room, "said")).Single();
        Assert.Equal((1L, 1L, "one"), (live.Num("seq"), live.Num("h"), live.GetProperty("d").Str("text")));

        // An event that is not kept carries no position.
        await alice.Command(room, "typing");
        Assert.False((await bob.WaitForType(room, "typing")).Single().TryGetProperty("h", out _));

        bob.Abort();
        await alice.WaitFor(all => all.Any(m => IsPresence(m, "bob", "reconnecting")));
        await alice.Command(room, "say", new { text = "two" });
        await alice.Command(room, "typing");
        await alice.Command(room, "say", new { text = "three" });

        // Bob comes back on the other server and says where he is: the first kept event.
        await using TestClient bobAgain = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "bob", clientId: bob.ClientId, messagePack: messagePack);
        System.Text.Json.JsonElement rejoined = await bobAgain.Request(room, "sys/join", new() { ["create"] = false, ["ri"] = ri, ["h"] = 1 });
        Assert.Equal(("ok", "joined"), (rejoined.Status(), rejoined.Code()));
        System.Text.Json.JsonElement snapshot = Assert.Single(bobAgain.Of(room, "$snapshot"));
        Assert.Equal((3L, 1L), (snapshot.Num("h"), snapshot.Num("after")));
        Assert.False(snapshot.TryGetProperty("gap", out _));
        System.Text.Json.JsonElement[] missed = [.. snapshot.GetProperty("missed").EnumerateArray()];
        Assert.Equal(["two", "three"], missed.Select(m => m.GetProperty("d").Str("text")));
        Assert.Equal([2L, 3L], missed.Select(m => m.Num("h")));
        Assert.All(missed, m => Assert.Equal("said", m.Str("t")));

        // The live stream carries on after the snapshot.
        await alice.Command(room, "say", new { text = "four" });
        System.Text.Json.JsonElement next = (await bobAgain.WaitForType(room, "said")).Single();
        Assert.Equal((snapshot.Num("at") + 1, 4L), (next.Num("seq"), next.Num("h")));

        // A page of history, newest first unless told where to end; then the page before it.
        System.Text.Json.JsonElement page = await bobAgain.Request(room, "sys/history", new() { ["ri"] = ri, ["limit"] = 2 });
        Assert.Equal(("ok", "history"), (page.Status(), page.Code()));
        Assert.Equal(["three", "four"], page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("d").Str("text")));
        Assert.Equal(3, page.Num("next"));
        System.Text.Json.JsonElement first = await bobAgain.Request(room, "sys/history", new() { ["before"] = 3 });
        Assert.Equal(["one", "two"], first.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("d").Str("text")));
        Assert.False(first.TryGetProperty("next", out _));
    }

    [Fact]
    public async Task History_requests_are_refused_with_a_clear_code()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        await using TestClient mallory = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "mallory");
        await alice.Join(room);
        await alice.Command(room, "say", new { text = "one" });

        // A connection that has not joined is stopped at the gateway, as for a command.
        Assert.Equal("not-joined", (await mallory.Request(room, "sys/history")).Code());

        System.Text.Json.JsonElement bad = await alice.Request(room, "sys/history", new() { ["limit"] = 1000 });
        Assert.Equal(("rejected", "bad-payload"), (bad.Status(), bad.Code()));
        Assert.Equal("bad-payload", (await alice.Request(room, "sys/history", new() { ["before"] = "yesterday" })).Code());
        Assert.Equal("bad-payload", (await alice.Request(room, "sys/sync", new() { ["h"] = -1 })).Code());
        Assert.Equal("stale-room", (await alice.Request(room, "sys/history", new() { ["ri"] = "another" })).Code());
    }

    // A snapshot and a kept event can each fit a connection while the two together do not.
    [Fact]
    public async Task A_catch_up_too_large_for_the_connection_is_cut_and_the_connection_stays_open()
    {
        // A gateway at the smallest limit it supports: 64 KiB for one message.
        await using TestNode small = await TestNode.StartGatewayOnly(cluster.Info, options =>
        {
            options.MaxOutgoingBytes = 64 * 1024;
            options.RoomCreationsPerMinute = 1000;
        });
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(cluster.NodeA.MqttUrl, "alice");
        string ri = (await alice.Join(room)).Str("ri")!;

        // The view is 40 KiB and fits; the kept event is 30 KiB and fits; a snapshot with both is over 70 KiB.
        Assert.Equal("ok", (await alice.Command(room, "remember", new { text = "big", pad = 40_000 })).Status());
        await using TestClient bob = await TestClient.ConnectAsync(small.MqttUrl, "bob");
        await bob.Join(room, create: false);
        Assert.True(Assert.Single(bob.Of(room, "$snapshot")).GetRawText().Length > 40_000);
        Assert.Equal("ok", (await alice.Command(room, "say", new { text = "large", pad = 30_000 })).Status());
        System.Text.Json.JsonElement live = (await bob.WaitForType(room, "said")).Single();
        Assert.Equal(1, live.Num("h"));

        // Bob asks again from the start of the history. The gateway leaves the event out and says there is a gap.
        System.Text.Json.JsonElement synced = await bob.Request(room, "sys/sync", new() { ["ri"] = ri, ["seq"] = -1, ["h"] = 0 });
        Assert.Equal(("ok", "resynced"), (synced.Status(), synced.Code()));
        System.Text.Json.JsonElement snapshot = bob.Of(room, "$snapshot")[^1];
        Assert.Equal((1L, 0L), (snapshot.Num("h"), snapshot.Num("after")));
        Assert.True(snapshot.GetProperty("gap").GetBoolean());
        Assert.False(snapshot.TryGetProperty("missed", out _));
        Assert.True(bob.IsConnected);

        // The event is one page back, and a page fits.
        System.Text.Json.JsonElement page = await bob.Request(room, "sys/history", new() { ["ri"] = ri });
        Assert.Equal("large", page.GetProperty("events").EnumerateArray().Single().GetProperty("d").Str("text"));
        Assert.True(bob.IsConnected);
    }
}
