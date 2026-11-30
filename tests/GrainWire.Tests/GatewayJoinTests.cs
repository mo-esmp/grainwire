using System.Text.Json;
using GrainWire.Protocol;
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

    [Fact]
    public async Task What_the_room_sends_a_member_before_its_join_is_answered_arrives_after_the_snapshot()
    {
        string room = NewRoom();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await using TestClient carol = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "carol");
        await alice.Join(room);

        // The room lets bob in, and its answer stays on the way to the gateway.
        HeldJoin held = fixture.Gate.HoldAnswer(bob.Player);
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

        HeldJoin held = fixture.Gate.HoldAnswer(bob.Player);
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
        HeldJoin held = fixture.Gate.HoldRequest(bob.Player);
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
        HeldJoin held = fixture.Gate.HoldAnswer(bob.Player);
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
/// Holds one player's join on its way to the room, or the room's answer on its way back, until the test lets it
/// go; and counts the lease renewals each room has answered. Every other call passes untouched.
/// </summary>
public sealed class JoinGate : IOutgoingGrainCallFilter
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _renewals = new(StringComparer.Ordinal);
    private readonly List<(string Room, int Count, TaskCompletionSource Reached)> _waiting = [];
    private volatile HeldJoin? _held;

    /// <summary>Holds the next join of <paramref name="player"/> before the room is asked.</summary>
    public HeldJoin HoldRequest(string player) => _held = new HeldJoin(player, beforeTheRoom: true);

    /// <summary>Holds the room's answer to the next join of <paramref name="player"/>: the room has handled the join, and the gateway does not know.</summary>
    public HeldJoin HoldAnswer(string player) => _held = new HeldJoin(player, beforeTheRoom: false);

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
        HeldJoin? held = argument is JoinRequest join && _held is { } current && current.Player == join.Player.Value ? current : null;
        if (held is { BeforeTheRoom: true })
        {
            _held = null;
            await held.WaitAsync();
        }

        await context.Invoke();
        if (argument is RenewRequest)
        {
            Renewed(RoomOf(context.TargetId));
        }

        if (held is { BeforeTheRoom: false })
        {
            _held = null;
            await held.WaitAsync();
        }
    }

    /// <summary>The room's address as <c>type/id</c>, from its grain id (see <see cref="RoomAddress.ToGrainId"/>).</summary>
    private static string RoomOf(GrainId grain) => $"{grain.Type.ToString()!["gw-room-".Length..]}/{grain.Key}";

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

/// <summary>A join that a <see cref="JoinGate"/> holds.</summary>
public sealed class HeldJoin(string player, bool beforeTheRoom)
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Player { get; } = player;

    public bool BeforeTheRoom { get; } = beforeTheRoom;

    /// <summary>Completes when the join is at the gate and held.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    /// <summary>Waits to be let go. Bounded, so that a test that fails before it releases does not keep the gateway's call for ever.</summary>
    internal Task WaitAsync()
    {
        _reached.TrySetResult();
        return _released.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
