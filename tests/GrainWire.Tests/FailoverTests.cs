using System.Text.Json;
using GrainWire.Tests.Support;
using MqttWire;

namespace GrainWire.Tests;

/// <summary>
/// What happens when a server goes away. Each test starts its own cluster because it stops nodes.
/// Covers failure test #4 of the design in both hosting modes.
/// </summary>
public class FailoverTests
{
    private static bool IsPresence(JsonElement message, string player, string status) =>
        message.Str("t") == "$presence" && message.GetProperty("d").Str("player") == player && message.GetProperty("d").Str("status") == status;

    /// <summary>Creates rooms until one is hosted on <paramref name="target"/>, and returns its address ("type/id").</summary>
    private static async Task<string> CreateRoomOn(TestNode target, TestClient creator, string type)
    {
        for (int attempt = 0; attempt < 60; attempt++)
        {
            string room = $"{type}/{Guid.NewGuid():N}";
            JsonElement created = await creator.Join(room);
            Assert.Equal("created", created.Code());
            JsonElement where = await creator.Command(room, "where");
            if (target.Hosts(where.GetProperty("d").GetString()))
            {
                return room;
            }

            await creator.Request(room, "sys/leave");

            // Orleans often places every new room on the same silo for a second or more, until the silos' load figures
            // change. A try is three requests, so at the gateway's 20 a second this pause keeps the client within its
            // rate limit for as long as that takes.
            await Task.Delay(TimeSpan.FromMilliseconds(150));
        }

        throw new InvalidOperationException("No room was placed on the target silo.");
    }

    [Theory]
    [InlineData(false)]   // mode A: the gateway runs inside the surviving silo
    [InlineData(true)]    // mode B: a standalone gateway
    public async Task A_persistent_room_recovers_on_another_silo_while_the_browsers_stay_connected(bool standaloneGateway)
    {
        TestClusterInfo info = new();
        await using TestNode survivor = standaloneGateway ? await TestNode.StartSiloOnly(info, primary: true) : await TestNode.StartSiloWithGateway(info, primary: true, o => o.RoomCreationsPerMinute = 1000);
        await using TestNode doomed = await TestNode.StartSiloOnly(info, primary: false);
        await using TestNode? standalone = standaloneGateway ? await TestNode.StartGatewayOnly(info, o => o.RoomCreationsPerMinute = 1000) : null;
        string url = (standalone ?? survivor).MqttUrl;

        await using TestClient alice = await TestClient.ConnectAsync(url, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(url, "bob");
        string room = await CreateRoomOn(doomed, alice, "pcounter");
        await bob.Join(room, create: false);
        await alice.Command(room, "add", new { amount = 5 });
        await bob.WaitForType(room, "changed");
        string? firstEpoch = alice.Of(room, "$snapshot").Single().Str("se");
        string? incarnation = alice.Of(room, "$snapshot").Single().Str("ri");

        await doomed.StopAsync();

        // No WebSocket drops. The gateway's next lease renewal re-activates the room on the surviving silo,
        // and both connections get a snapshot in a new stream epoch.
        foreach (TestClient? client in new[] { alice, bob })
        {
            List<JsonElement> snapshots = await client.WaitFor(all => all.Any(m => m.Str("t") == "$snapshot" && m.Str("room") == room && m.Str("se") != firstEpoch), timeoutMs: 30000);
            JsonElement recovered = snapshots.Last(m => m.Str("t") == "$snapshot" && m.Str("room") == room);
            Assert.Equal(incarnation, recovered.Str("ri"));
            Assert.Equal(5, recovered.GetProperty("d").Num("value"));
            Assert.True(client.IsConnected);
        }

        JsonElement reply = await alice.Command(room, "add", new { amount = 1 }, ri: incarnation);
        Assert.Equal("ok", reply.Status());
        Assert.Equal(6, reply.GetProperty("d").GetInt32());
        string? newEpoch = alice.Of(room, "$snapshot").Last().Str("se");
        await bob.WaitFor(all => all.Any(m => m.Str("t") == "changed" && m.Str("se") == newEpoch && m.GetProperty("d").Num("value") == 6));

        // Nobody was removed because a server failed.
        JsonElement members = await alice.Command(room, "members");
        Assert.Equal(2, members.GetProperty("d").GetArrayLength());
        Assert.DoesNotContain(alice.Inbox().Concat(bob.Inbox()), m => m.Str("t") == "$presence" && m.GetProperty("d").Str("status") == "left");
    }

    [Fact]
    public async Task An_in_memory_room_on_a_stopped_silo_is_reported_as_lost()
    {
        TestClusterInfo info = new();
        await using TestNode survivor = await TestNode.StartSiloWithGateway(info, primary: true, o => o.RoomCreationsPerMinute = 1000);
        await using TestNode doomed = await TestNode.StartSiloOnly(info, primary: false);
        await using TestClient alice = await TestClient.ConnectAsync(survivor.MqttUrl, "alice");
        string room = await CreateRoomOn(doomed, alice, "counter");

        await doomed.StopAsync();

        JsonElement closed = (await alice.WaitForType(room, "$closed", timeoutMs: 30000)).Single();
        Assert.Equal("lost", closed.GetProperty("d").Str("reason"));
        JsonElement after = await alice.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
    }

    [Fact]
    public async Task When_a_gateway_goes_away_its_players_show_as_reconnecting_and_then_leave()
    {
        TestClusterInfo info = new();
        await using TestNode silo = await TestNode.StartSiloOnly(info, primary: true);
        await using TestNode stays = await TestNode.StartGatewayOnly(info);
        await using TestNode goes = await TestNode.StartGatewayOnly(info);

        await using TestClient bob = await TestClient.ConnectAsync(stays.MqttUrl, "bob");
        TestClient alice = await TestClient.ConnectAsync(goes.MqttUrl, "alice");
        string room = $"quick/{Guid.NewGuid():N}";
        await bob.Join(room);
        await alice.Join(room, create: false);

        await goes.StopAsync();

        await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "reconnecting")), timeoutMs: 15000);
        await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "left")), timeoutMs: 15000);
    }

    [Fact]
    public async Task A_client_that_cannot_keep_up_is_disconnected_and_cleaned_up_and_can_come_back()
    {
        // Each burst below is 100 events of about 2 KB: it fits what may wait for one connection (200 messages,
        // 1 MiB), so a client that reads is never near the limit, however many bursts follow each other.
        const int BurstEvents = 100;
        TestClusterInfo info = new();
        await using TestNode node = await TestNode.StartSiloWithGateway(info, primary: true, options => options.MaxOutgoingQueue = 200);
        string room = $"counter/{Guid.NewGuid():N}";
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        // The slow client is one that has stopped reading: its message handler does not return, and MqttWire's
        // client reads nothing more from its socket until it does.
        string slowId = TestClient.NewClientId();
        using ManualResetEventSlim readAgain = new(false);
        TaskCompletionSource slowJoined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using MqttWireClient slow = new(new MqttWireClientOptions
        {
            Uri = new Uri(node.MqttUrl),
            ClientId = slowId,
            UserName = "slow",
            Password = "token",
            KeepAlive = TimeSpan.FromMinutes(10),   // nothing but the outgoing limit may end this connection
            OnMessage = (in MqttPublish message) =>
            {
                if (message.Payload.IndexOf("\"t\":\"$reply\""u8) >= 0)
                {
                    slowJoined.TrySetResult();
                }
                else if (message.Payload.IndexOf("\"t\":\"noise\""u8) >= 0)
                {
                    readAgain.Wait();
                }
            },
        });

        try
        {
            Assert.True((await slow.ConnectAsync()).IsConnected);
            Assert.True((await slow.SubscribeAsync($"clients/{slowId}/inbox", MqttQoS.AtMostOnce)).IsSuccess);
            Assert.True((await slow.PublishAsync($"rooms/{room}/sys/join", """{"cmd":"join-1","create":false}"""u8.ToArray(), MqttQoS.AtLeastOnce)).IsSuccess);
            await slowJoined.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Burst after burst. What the slow client does not read fills its socket, then what may wait for it at
            // the gateway, and then it is disconnected; the room hears of it and tells the others.
            bool disconnected = false;
            for (int round = 1; round <= 400 && !disconnected; round++)
            {
                JsonElement reply = await alice.Command(room, "burst", new { amount = BurstEvents, pad = 2000 });
                Assert.Equal("ok", reply.Status());

                // The clients that read get every event of every burst, in time, whatever the slow one does.
                int expected = round * BurstEvents;
                await alice.WaitFor(all => all.Count(m => m.Str("t") == "noise") >= expected);
                await bob.WaitFor(all => all.Count(m => m.Str("t") == "noise") >= expected);
                disconnected = alice.Inbox().Any(m => IsPresence(m, "slow", "reconnecting"));
            }

            Assert.True(disconnected, "the client that stopped reading was never disconnected");
            Assert.True(alice.IsConnected);
            Assert.True(bob.IsConnected);

            // No event was lost or reordered for the clients that read.
            foreach (TestClient reader in new[] { alice, bob })
            {
                List<long> seqs = [.. reader.Of(room).Where(m => m.TryGetProperty("seq", out _)).Select(m => m.Num("seq"))];
                Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (long)i), seqs);
            }
        }
        finally
        {
            readAgain.Set();
        }

        // The gateway forgot the slow client and told the room. A new member sees it as reconnecting: either
        // already in its snapshot, or in a presence event shortly after.
        await using TestClient carol = await TestClient.ConnectAsync(node.MqttUrl, "carol");
        await carol.Join(room, create: false);
        Dictionary<string, string?> snapshot = carol.Of(room, "$snapshot").Single().GetProperty("members").EnumerateArray().ToDictionary(m => m.Str("player")!, m => m.Str("status"));
        Assert.Equal("online", snapshot["alice"]);
        Assert.Equal("online", snapshot["bob"]);
        if (snapshot["slow"] != "reconnecting")
        {
            await carol.WaitFor(all => all.Any(m => IsPresence(m, "slow", "reconnecting")));
        }

        await slow.DisposeAsync();
        await using TestClient slowAgain = await TestClient.ConnectAsync(node.MqttUrl, "slow", clientId: slowId);
        Assert.Equal("joined", (await slowAgain.Join(room, create: false)).Code());
        await carol.WaitFor(all => all.Any(m => IsPresence(m, "slow", "online")));
    }

    /// <summary>
    /// A room sends an event that is over one gateway's <c>MaxOutgoingBytes</c> and within another's. The members
    /// on the first are disconnected with 0x95 and get nothing of it; the member on the second gets it.
    /// </summary>
    [Fact]
    public async Task An_event_over_a_gateways_limit_disconnects_its_members_there_and_reaches_the_others()
    {
        TestClusterInfo info = new();
        await using TestNode small = await TestNode.StartSiloWithGateway(info, primary: true, options => options.MaxOutgoingBytes = 64 * 1024);
        await using TestNode large = await TestNode.StartGatewayOnly(info);   // 1 MiB, the default
        string room = $"counter/{Guid.NewGuid():N}";
        await using TestClient alice = await TestClient.ConnectAsync(small.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(small.MqttUrl, "bob");
        await using TestClient carol = await TestClient.ConnectAsync(large.MqttUrl, "carol");
        await alice.Join(room);
        await bob.Join(room, create: false);
        await carol.Join(room, create: false);

        // One event of about 70 KB. No reply is asked for, so that the event is all the gateway has for Alice.
        Assert.True((await alice.Publish($"rooms/{room}/cmd/burst", """{"cmd":"big","noreply":true,"d":{"amount":1,"pad":70000}}""")).IsSuccess);

        List<JsonElement> seenByCarol = await carol.WaitForType(room, "noise");
        Assert.True(seenByCarol.Single().GetRawText().Length > 70_000);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        // The client says that it is not connected a moment before it says why.
        while (alice.DisconnectReason is null || bob.DisconnectReason is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "the members on the gateway with the small limit were not disconnected");
            await Task.Delay(20);
        }

        Assert.Equal(MQTTnet.MqttClientDisconnectReason.PacketTooLarge, alice.DisconnectReason);
        Assert.Equal(MQTTnet.MqttClientDisconnectReason.PacketTooLarge, bob.DisconnectReason);
        Assert.Empty(alice.Of(room, "noise"));
        Assert.Empty(bob.Of(room, "noise"));
        Assert.True(carol.IsConnected);
    }

    [Fact]
    public async Task A_gateway_stops_within_its_bound_while_a_room_handler_does_not_return()
    {
        TestClusterInfo info = new();
        await using TestNode silo = await TestNode.StartSiloOnly(info, primary: true);
        TestNode gateway = await TestNode.StartGatewayOnly(info);
        string roomId = Guid.NewGuid().ToString("N");
        string room = $"counter/{roomId}";
        TestClient alice = await TestClient.ConnectAsync(gateway.MqttUrl, "alice");
        try
        {
            await alice.Join(room);

            // The gateway accepts the request, and the room's handler does not return.
            Assert.True((await alice.Publish($"rooms/{room}/cmd/hold", """{"cmd":"held"}""")).IsSuccess);
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!CounterRoomBase.Held.ContainsKey(roomId))
            {
                Assert.True(DateTime.UtcNow < deadline, "the hold command never reached the room");
                await Task.Delay(20);
            }

            // The stop gives accepted requests 5 s in total, then goes on without them. The handler is still held
            // when the stop completes, so nothing but that bound can have ended the wait.
            await gateway.App.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(CounterRoomBase.Held[roomId].Task.IsCompleted);

            // Every connection was closed by the stop.
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (alice.IsConnected)
            {
                Assert.True(DateTime.UtcNow < deadline, "the connection was not closed by the stop");
                await Task.Delay(20);
            }
        }
        finally
        {
            if (CounterRoomBase.Held.TryRemove(roomId, out TaskCompletionSource? held))
            {
                held.TrySetResult();
            }

            alice.Abort();
            await gateway.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_player_can_move_to_another_gateway_after_theirs_went_away()
    {
        TestClusterInfo info = new();
        await using TestNode silo = await TestNode.StartSiloOnly(info, primary: true);
        await using TestNode stays = await TestNode.StartGatewayOnly(info);
        await using TestNode goes = await TestNode.StartGatewayOnly(info);

        await using TestClient bob = await TestClient.ConnectAsync(stays.MqttUrl, "bob");
        TestClient alice = await TestClient.ConnectAsync(goes.MqttUrl, "alice");
        string room = $"counter/{Guid.NewGuid():N}";
        await bob.Join(room);
        await alice.Join(room, create: false);
        await bob.Command(room, "add", new { amount = 2 });

        await goes.StopAsync();

        await using TestClient aliceAgain = await TestClient.ConnectAsync(stays.MqttUrl, "alice", clientId: alice.ClientId);
        Assert.Equal("joined", (await aliceAgain.Join(room, create: false)).Code());
        Assert.Equal(2, aliceAgain.Of(room, "$snapshot").Single().GetProperty("d").Num("value"));
        await bob.WaitFor(all => all.Any(m => IsPresence(m, "alice", "online") && m.Num("seq") > 1));
    }
}
