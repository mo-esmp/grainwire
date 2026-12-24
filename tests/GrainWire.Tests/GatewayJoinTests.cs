using System.Text.Json;
using GrainWire.Protocol;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests;

/// <summary>
/// What a member gets of its room between the moment the room has let it in and the moment the gateway has the
/// room's answer. The room may send to the member in between: another join, with its presence event, can overtake
/// the answer. A filter on the gateway's calls holds a join where the test wants it, so nothing here is a race.
/// </summary>
public sealed class GatewayJoinTests(JoinGateFixture fixture) : IClassFixture<JoinGateFixture>
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    private static string NewRoom(string type = "counter") => $"{type}/{Guid.NewGuid():N}";

    private static bool IsReply(JsonElement message, string commandId) => message.Str("t") == "$reply" && message.Str("cmd") == commandId;

    private static Task SendJoin(TestClient client, string room, string commandId, bool deny = false) =>
        client.Publish($"rooms/{room}/sys/join", JsonSerializer.Serialize(new { cmd = commandId, create = false, data = new { deny } }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_room_sends_a_member_before_its_join_is_answered_arrives_after_the_snapshot(bool messagePack)
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob", messagePack: messagePack);
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "carol");
        await alice.Join(room);

        // The room lets bob in, and its answer stays on the way to the gateway.
        HeldRoomCall held = fixture.Gate.HoldAnswer(bob.Player);
        await SendJoin(bob, room, "bob-joins");
        await held.Reached.WaitAsync(s_limit);

        // Both of these are bob's events too: the room counts him a member.
        await carol.Join(room, create: false);
        Assert.Equal("ok", (await carol.Command(room, "add", new { amount = 1 })).Status());

        // A room's batches are published in order, one at a time: once alice has the second event, the gateway is
        // done with the first for every member, bob included.
        await alice.WaitForType(room, "changed");
        Assert.Empty(bob.Of(room));

        held.Release();
        await bob.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")) && bob.Of(room, "changed").Count > 0);

        List<JsonElement> got = bob.Of(room);
        string?[] types = ["$snapshot", "$reply", "$presence", "changed"];
        Assert.Equal(types, got.Select(m => m.Str("t")));
        Assert.Equal("ok", got[1].Status());
        long at = got[0].Num("at");
        Assert.Equal(("carol", "online"), (got[2].GetProperty("d").Str("player"), got[2].GetProperty("d").Str("status")));
        Assert.Equal(at + 1, got[2].Num("seq"));
        Assert.Equal(at + 2, got[3].Num("seq"));

        // The join is over: the next event comes as it is sent.
        Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
        Assert.Equal(at + 3, (await bob.WaitForType(room, "changed", count: 2))[1].Num("seq"));
    }

    /// <summary>
    /// A tab reconnects while its join is answered. The join's snapshot and reply are for the client id, and go to
    /// the same player's new connection. The events held for the join are not: they continue a stream the new
    /// connection has not joined, and it gets its own when it joins.
    /// </summary>
    [Fact]
    public async Task What_was_held_for_a_join_does_not_go_to_the_connection_that_took_its_place()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "carol");
        await alice.Join(room);

        HeldRoomCall held = fixture.Gate.HoldAnswer(bob.Player);
        await SendJoin(bob, room, "bob-joins");
        await held.Reached.WaitAsync(s_limit);

        // The same tab again, before the answer is back: the first connection is closed, with its join under way.
        await using TestClient bobAgain = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob", clientId: bob.ClientId);
        await carol.Join(room, create: false);
        Assert.Equal("ok", (await carol.Command(room, "add", new { amount = 1 })).Status());
        await alice.WaitForType(room, "changed");

        held.Release();
        await bobAgain.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")));

        // What the gateway sent before this answer has arrived before it: the held events would be here by now.
        JsonElement notJoined = await bobAgain.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (notJoined.Status(), notJoined.Code()));
        string?[] types = ["$snapshot", "$reply", "$reply"];
        Assert.Equal(types, bobAgain.Of(room).Select(m => m.Str("t")));
        Assert.Empty(bob.Of(room));
    }

    [Fact]
    public async Task A_lease_renewal_while_a_join_is_on_its_way_to_the_room_leaves_the_connection_alone()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);

        // The gateway has asked, and the room has not heard: bob is in the gateway's table, and no member yet.
        HeldRoomCall held = fixture.Gate.HoldRequest(bob.Player);
        await SendJoin(bob, room, "bob-joins");
        await held.Reached.WaitAsync(s_limit);

        // Two renewals of this room's lease start and end meanwhile. The first may have been made before the join.
        int before = fixture.Gate.Renewals(room);
        await fixture.Gate.WaitForRenewals(room, before + 2).WaitAsync(s_limit);
        Assert.Empty(bob.Of(room));

        held.Release();
        await bob.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")));
        string?[] types = ["$snapshot", "$reply"];
        Assert.Equal(types, bob.Of(room).Select(m => m.Str("t")));
        Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
        await bob.WaitForType(room, "changed");
        Assert.Empty(bob.Of(room, "$closed"));
    }

    [Fact]
    public async Task A_join_the_room_refuses_leaves_the_connection_out_of_the_room()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);

        // The refusal stays on the way while the room goes on: nothing of it is bob's.
        HeldRoomCall held = fixture.Gate.HoldAnswer(bob.Player);
        await SendJoin(bob, room, "bob-joins", deny: true);
        await held.Reached.WaitAsync(s_limit);
        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());
        await alice.WaitForType(room, "changed");

        held.Release();
        await bob.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")));
        JsonElement refused = Assert.Single(bob.Of(room));
        Assert.Equal(("rejected", "join-rejected"), (refused.Status(), refused.Code()));

        JsonElement command = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (command.Status(), command.Code()));

        // A second try is a join like any other.
        JsonElement joined = await bob.Join(room, create: false);
        Assert.Equal(("ok", "joined"), (joined.Status(), joined.Code()));
        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());
        long at = bob.Of(room, "$snapshot").Single().Num("at");
        Assert.Equal(at + 1, (await bob.WaitForType(room, "changed")).Single().Num("seq"));
    }

    /// <summary>
    /// A client id is its player's only while the player's connection is open. Alice's tab goes, and Bob connects
    /// with the same client id and asks to join the room she was in, before the room has heard that she went. From
    /// that moment Bob's connection is the one the gateway finds under the client id. What the room still sends to
    /// Alice's connection, a private event among it, is not his: the room names the connection it means by its
    /// generation, and the gateway delivers to no other.
    /// </summary>
    [Fact]
    public async Task What_the_room_sends_the_connection_that_had_a_client_id_before_does_not_reach_the_one_that_has_it_now()
    {
        string room = NewRoom();
        string clientId = TestClient.NewClientId();
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "carol");
        TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice", clientId: clientId);
        await carol.Join(room);
        await alice.Join(room, create: false);

        // Alice's connection ends, and the gateway's word of it stays on the way: the room still has her attached.
        HeldRoomCall detach = fixture.Gate.HoldDetach(clientId);
        alice.Abort();
        await detach.Reached.WaitAsync(s_limit);

        // Bob is in the gateway's table under the client id, and the room has not heard of him.
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob", clientId: clientId);
        HeldRoomCall join = fixture.Gate.HoldRequest(bob.Player);
        await SendJoin(bob, room, "bob-joins");
        await join.Reached.WaitAsync(s_limit);

        // One batch with three events for Alice's connection, the second for her alone. Its events are published
        // in order: once Carol has the third, the gateway is done with the second.
        Assert.Equal("ok", (await carol.Command(room, "whisper", new { to = "alice", text = "for alice only" })).Status());
        await carol.WaitForType(room, "after");

        join.Release();
        await bob.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")));
        detach.Release();

        // What the gateway held for Bob's join has arrived before the answer to this.
        Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
        await bob.WaitForType(room, "changed");
        List<JsonElement> got = bob.Of(room);
        Assert.Equal("$snapshot", got[0].Str("t"));
        Assert.DoesNotContain(got, m => m.Str("t") is "before" or "whispered" or "after");
    }

    /// <summary>
    /// A join puts the connection in a table of the room before the room is asked, and for a room the gateway held
    /// nobody in, that table is made for the join. When the room refuses, the table goes with the connection: a
    /// client that asks for one room id after another must not leave a table for each behind until the next lease
    /// renewal, which here never comes.
    /// </summary>
    [Fact]
    public async Task A_refused_join_leaves_no_table_behind_for_a_room_the_gateway_holds_nobody_in()
    {
        await using TestNode node = await TestNode.StartSiloWithGateway(new TestClusterInfo(), primary: true, options =>
        {
            options.LeaseRenewInterval = TimeSpan.FromHours(1);
            options.RoomCreationsPerMinute = 1000;
        });
        Gateway gateway = node.App.Services.GetRequiredService<Gateway>();
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(node.MqttUrl, "bob");

        string missing = NewRoom();
        JsonElement notFound = await bob.Join(missing, create: false);
        Assert.Equal(("error", "room-not-found"), (notFound.Status(), notFound.Code()));
        Assert.False(gateway.HoldsRoom(missing));

        // A refusal in a room that someone else is in leaves their table, and what it delivers, alone.
        string room = NewRoom();
        await alice.Join(room);
        JsonElement refused = await bob.Join(room, create: false, data: new { deny = true });
        Assert.Equal(("rejected", "join-rejected"), (refused.Status(), refused.Code()));
        Assert.True(gateway.HoldsRoom(room));
        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());
        await alice.WaitForType(room, "changed");
    }

    /// <summary>
    /// An event over the gateway's limit closes the connection of a member it is sent to. A member whose join is
    /// still being answered is not sent it: the event is over what a join holds, so it is dropped with the rest of
    /// the join, and the connection, which is in another room as well, stays open and gets its snapshot.
    /// </summary>
    [Fact]
    public async Task An_event_over_the_gateways_limit_that_comes_while_a_join_is_answered_is_dropped_and_the_connection_stays()
    {
        TestClusterInfo info = new();
        JoinGate gate = new();
        await using TestNode small = await TestNode.StartSiloWithGateway(info, primary: true, options =>
        {
            options.MaxOutgoingBytes = 64 * 1024;
            options.RoomCreationsPerMinute = 1000;
        }, services => services.AddSingleton<IOutgoingGrainCallFilter>(gate));
        await using TestNode large = await TestNode.StartGatewayOnly(info);   // 1 MiB, the default
        string room = NewRoom();
        string other = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(large.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(small.MqttUrl, "bob");
        await using TestClient dave = await TestClient.ConnectAsync(small.MqttUrl, "dave");
        await alice.Join(room);
        await dave.Join(room, create: false);
        await bob.Join(other);

        HeldRoomCall held = gate.HoldAnswer(bob.Player);
        await SendJoin(bob, room, "bob-joins");
        await held.Reached.WaitAsync(s_limit);

        // One event of about 70 KB. Dave is a member on the same gateway and is sent it, which closes his
        // connection: that is how the test knows the gateway has had the event.
        Assert.True((await alice.Publish($"rooms/{room}/cmd/burst", """{"cmd":"big","noreply":true,"d":{"amount":1,"pad":70000}}""")).IsSuccess);
        await alice.WaitForType(room, "noise");
        await dave.WaitFor(_ => dave.DisconnectReason is not null);
        Assert.Equal(MQTTnet.MqttClientDisconnectReason.PacketTooLarge, dave.DisconnectReason);

        held.Release();
        await bob.WaitFor(all => all.Any(m => IsReply(m, "bob-joins")));
        long at = bob.Of(room, "$snapshot").Single().Num("at");

        // Still connected, in both rooms. The event that was dropped shows as a gap, which a client repairs with a sync.
        Assert.Equal("ok", (await bob.Command(other, "add", new { amount = 1 })).Status());
        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());
        JsonElement next = (await bob.WaitForType(room, "changed")).Single();
        Assert.True(next.Num("seq") > at + 1, $"seq {next.Num("seq")} after a snapshot at {at}");
        Assert.True(bob.IsConnected);
        Assert.Empty(bob.Of(room, "noise"));
    }
}

/// <summary>One silo with a gateway, and a <see cref="JoinGate"/> on every call the gateway makes to a room.</summary>
public sealed class JoinGateFixture : IAsyncLifetime
{
    // Set in InitializeAsync, which xUnit awaits before any test of the class runs.
    public TestNode Node { get; private set; } = null!;

    public JoinGate Gate { get; } = new();

    public async Task InitializeAsync() =>
        Node = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            options => options.RoomCreationsPerMinute = 1000,
            services => services.AddSingleton<IOutgoingGrainCallFilter>(Gate));

    public async Task DisposeAsync() => await Node.DisposeAsync();
}

/// <summary>
/// Holds a call of the gateway on its way to the room, or the room's answer on its way back, until the test lets it
/// go; and counts the lease renewals each room has answered. Every other call passes untouched.
/// </summary>
public sealed class JoinGate : IOutgoingGrainCallFilter
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _renewals = new(StringComparer.Ordinal);
    private readonly List<(string Room, int Count, TaskCompletionSource Reached)> _waiting = [];
    private readonly List<HeldRoomCall> _holds = [];

    /// <summary>Holds the next join of <paramref name="player"/> before the room is asked.</summary>
    public HeldRoomCall HoldRequest(string player) =>
        Hold(new HeldRoomCall(argument => argument is JoinRequest join && join.Player.Value == player, beforeTheRoom: true));

    /// <summary>Holds the room's answer to the next join of <paramref name="player"/>: the room has handled the join, and the gateway does not know.</summary>
    public HeldRoomCall HoldAnswer(string player) =>
        Hold(new HeldRoomCall(argument => argument is JoinRequest join && join.Player.Value == player, beforeTheRoom: false));

    /// <summary>Holds the gateway's next word to a room that a connection with <paramref name="clientId"/> has ended, before the room hears it.</summary>
    public HeldRoomCall HoldDetach(string clientId) =>
        Hold(new HeldRoomCall(argument => argument is DetachRequest detach && detach.Connections.Exists(connection => connection.ClientId == clientId), beforeTheRoom: true));

    /// <summary>Holds the next command of <paramref name="player"/> before the room is asked.</summary>
    public HeldRoomCall HoldCommand(string player) =>
        Hold(new HeldRoomCall(argument => argument is CommandRequest command && command.Player.Value == player, beforeTheRoom: true));

    /// <summary>Holds the next batch of <paramref name="room"/> that tells a connection it is out of the room, before the gateway gets it.</summary>
    public HeldRoomCall HoldCloseNotice(string room) =>
        Hold(new HeldRoomCall(argument => argument is DeliveryBatch batch && batch.Room == room && batch.Items.Exists(item => item.Type == Wire.Types.Closed), beforeTheRoom: true));

    /// <summary>How many lease renewals the room has answered.</summary>
    public int Renewals(string room)
    {
        lock (_gate)
        {
            return _renewals.GetValueOrDefault(room);
        }
    }

    /// <summary>Completes when the room has answered <paramref name="count"/> lease renewals in all.</summary>
    public Task WaitForRenewals(string room, int count)
    {
        lock (_gate)
        {
            if (_renewals.GetValueOrDefault(room) >= count)
            {
                return Task.CompletedTask;
            }

            TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((room, count, reached));
            return reached.Task;
        }
    }

    public async Task Invoke(IOutgoingGrainCallContext context)
    {
        object? argument = context.Request.GetArgumentCount() == 1 ? context.Request.GetArgument(0) : null;
        HeldRoomCall? held = Take(argument);
        if (held is { BeforeTheRoom: true })
        {
            await held.WaitAsync();
        }

        await context.Invoke();
        if (argument is RenewRequest)
        {
            Renewed(RoomOf(context.TargetId));
        }

        if (held is { BeforeTheRoom: false })
        {
            await held.WaitAsync();
        }
    }

    /// <summary>The room's address as <c>type/id</c>, from its grain id (see <see cref="RoomAddress.ToGrainId"/>).</summary>
    private static string RoomOf(GrainId grain) => $"{grain.Type.ToString()!["gw-room-".Length..]}/{grain.Key}";

    private HeldRoomCall Hold(HeldRoomCall call)
    {
        lock (_gate)
        {
            _holds.Add(call);
        }

        return call;
    }

    /// <summary>The hold this call is the one for, if any: a hold is for one call.</summary>
    private HeldRoomCall? Take(object? argument)
    {
        lock (_gate)
        {
            int index = _holds.FindIndex(hold => hold.IsFor(argument));
            if (index < 0)
            {
                return null;
            }

            HeldRoomCall held = _holds[index];
            _holds.RemoveAt(index);
            return held;
        }
    }

    private void Renewed(string room)
    {
        lock (_gate)
        {
            int count = _renewals.GetValueOrDefault(room) + 1;
            _renewals[room] = count;
            _waiting.RemoveAll(waiting =>
            {
                if (waiting.Room != room || waiting.Count > count)
                {
                    return false;
                }

                waiting.Reached.TrySetResult();
                return true;
            });
        }
    }
}

/// <summary>A call that a <see cref="JoinGate"/> holds.</summary>
/// <param name="isFor">Whether a call with this argument is the one to hold.</param>
/// <param name="beforeTheRoom">True to hold the call before the room is asked; false to hold the room's answer.</param>
public sealed class HeldRoomCall(Func<object?, bool> isFor, bool beforeTheRoom)
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool BeforeTheRoom { get; } = beforeTheRoom;

    /// <summary>Completes when the call is at the gate and held.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    internal bool IsFor(object? argument) => isFor(argument);

    /// <summary>Waits to be let go. Bounded, so that a test that fails before it releases does not keep the gateway's call for ever.</summary>
    internal Task WaitAsync()
    {
        _reached.TrySetResult();
        return _released.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
