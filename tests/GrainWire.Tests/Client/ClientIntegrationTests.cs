using System.Collections.Concurrent;
using GrainWire.Client;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using JoinOptions = GrainWire.Client.JoinOptions;

namespace GrainWire.Tests.Client;

/// <summary>
/// The real .NET client against a real GrainWire server (a silo with its gateway, in this process), with messages
/// lost and connections cut on purpose. Mirrors clients/ts/test/integration.test.ts.
/// </summary>
public class ClientIntegrationTests(ClientServerFixture server) : IClassFixture<ClientServerFixture>, IAsyncLifetime
{
    private readonly List<GrainWireClient> _clients = [];

    /// <summary>What every client here asks for, and gets.</summary>
    protected virtual WireFormat Format => WireFormat.Json;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private async Task<GrainWireClient> Open(string player, Action<GrainWireClientOptions>? configure = null)
    {
        GrainWireClientOptions options = new()
        {
            Url = new Uri(server.Node.MqttUrl),
            Username = player,
            Format = Format,
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(500),
        };
        configure?.Invoke(options);
        GrainWireClient client = await GrainWireClient.ConnectAsync(options);
        _clients.Add(client);
        Assert.Equal(Format, client.Format);
        return client;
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

            await Task.Delay(20);
        }
    }

    /// <summary>Records what a room shows the app, to check ordering.</summary>
    private sealed class Seen
    {
        /// <summary>The counter's value after every snapshot and every "changed" event, in the order the app saw them.</summary>
        public ConcurrentQueue<int> Values { get; } = new();

        public ConcurrentQueue<long> Seqs { get; } = new();

        public ConcurrentQueue<int> Snapshots { get; } = new();

        public ConcurrentQueue<PresenceChange> Presence { get; } = new();

        public static Seen Watch(Room<CounterView> room)
        {
            Seen seen = new();
            room.OnSnapshot((view, _) =>
            {
                seen.Snapshots.Enqueue(view!.Value);
                seen.Values.Enqueue(view.Value);
            });
            room.On<Changed>("changed", (data, meta) =>
            {
                seen.Values.Enqueue(data.Value);
                seen.Seqs.Enqueue(meta.Seq);
            });
            room.OnPresence(seen.Presence.Enqueue);
            return seen;
        }
    }

    private sealed record Changed(int Value, string By);

    // Three of these tests run twice: with the client's defaults (commands at QoS 1, the inbox at QoS 0), and with
    // both at QoS 2, which the gateway now honours in both directions.
    private static Action<GrainWireClientOptions> WithQoS(QosLevel commandQoS, QosLevel inboxQoS) => options =>
    {
        options.CommandQoS = commandQoS;
        options.InboxQoS = inboxQoS;
    };

    // Conformance: C01
    [Theory]
    [InlineData(QosLevel.AtLeastOnce, QosLevel.AtMostOnce)]
    [InlineData(QosLevel.ExactlyOnce, QosLevel.ExactlyOnce)]
    public async Task Joins_sends_commands_and_receives_events_in_order(QosLevel commandQoS, QosLevel inboxQoS)
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice", WithQoS(commandQoS, inboxQoS));
        GrainWireClient bob = await Open("bob", WithQoS(commandQoS, inboxQoS));
        Assert.Equal("alice", alice.PlayerId);
        Assert.Equal(ConnectionState.Connected, alice.State);

        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true, Options = new { Start = 10 } });
        Assert.Equal((10, "alice"), (aliceRoom.View!.Value, aliceRoom.View.Viewer));
        Assert.Equal(new Member("alice", "owner", MemberStatus.Online), aliceRoom.You);
        Assert.Equal(("counter", id, $"counter/{id}"), (aliceRoom.Type, aliceRoom.Id, aliceRoom.Key));

        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id, new JoinOptions { Data = new { Role = "spectator" } });
        Assert.Equal("spectator", bobRoom.You!.Role);
        Assert.Equal(["alice", "bob"], bobRoom.Members.Select(member => member.Player).Order());
        await Until(() => aliceRoom.Members.Count == 2, "alice sees bob join");

        Seen seen = Seen.Watch(bobRoom);
        for (int i = 1; i <= 20; i++)
        {
            Assert.Equal(10 + i, await aliceRoom.RequestAsync<int>("add", new { Amount = 1 }));
        }

        await Until(() => seen.Seqs.Count == 20, "bob receives 20 events");
        Assert.Equal(Enumerable.Range(1, 20).Select(seq => (long)seq), seen.Seqs);
        Assert.Equal(Enumerable.Range(10, 21), seen.Values);

        // Joining again returns the same room object.
        Assert.Same(bobRoom, await bob.JoinAsync<CounterView>("counter", id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bob.JoinAsync<int>("counter", id));
    }

    // Conformance: C02
    [Fact]
    public async Task Join_completes_only_once_the_room_has_its_first_snapshot_even_when_that_snapshot_is_lost()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        server.Drop(alice.ClientId, "$snapshot", 1);

        // Two callers at once share the join and get the same, ready room.
        JoinOptions create = new() { Create = true, Options = new { Start = 4 } };
        Room<CounterView>[] rooms = await Task.WhenAll(alice.JoinAsync<CounterView>("counter", id, create), alice.JoinAsync<CounterView>("counter", id, create));
        Assert.Same(rooms[0], rooms[1]);
        Assert.Equal((4, "alice"), (rooms[0].View!.Value, rooms[0].View!.Viewer));
        Assert.Equal("owner", rooms[0].You!.Role);
        Assert.Equal(5, await rooms[0].RequestAsync<int>("add", new { Amount = 1 }));
    }

    // Conformance: C03
    [Fact]
    public async Task Refusals_and_failures_are_reported_as_different_exceptions()
    {
        GrainWireClient alice = await Open("alice");
        RoomException notFound = await Assert.ThrowsAsync<RoomException>(() => alice.JoinAsync("counter", NewId()));
        Assert.Equal("room-not-found", notFound.Code);
        RoomException unknownType = await Assert.ThrowsAsync<RoomException>(() => alice.JoinAsync("no-such-type", NewId(), new JoinOptions { Create = true }));
        Assert.Equal("unknown-room-type", unknownType.Code);
        RejectedException denied = await Assert.ThrowsAsync<RejectedException>(() => alice.JoinAsync("counter", NewId(), new JoinOptions { Create = true, Options = new { Deny = true } }));
        Assert.Equal("create-denied", denied.Code);

        Room<CounterView> room = await alice.JoinAsync<CounterView>("counter", NewId(), new JoinOptions { Create = true });
        RejectedException rejected = await Assert.ThrowsAsync<RejectedException>(() => room.RequestAsync("add-then-reject", new { Amount = 5 }));
        Assert.Equal(("custom-code", "nope"), (rejected.Code, rejected.Reason));
        RoomException failed = await Assert.ThrowsAsync<RoomException>(() => room.RequestAsync("add-then-throw", new { Amount = 5 }));
        Assert.Equal("handler-error", failed.Code);
        RoomException unknownCommand = await Assert.ThrowsAsync<RoomException>(() => room.RequestAsync("no-such-command"));
        Assert.Equal("unknown-command", unknownCommand.Code);
        Assert.Equal(1, await room.RequestAsync<int>("add", new { Amount = 1 })); // none of the above changed anything

        // The development authenticator refuses a blank user name.
        ConnectException refused = await Assert.ThrowsAsync<ConnectException>(() => Open(" "));
        Assert.NotNull(refused.ReasonCode);
        Assert.Equal("A user name is required.", refused.Message);
    }

    // Conformance: C04
    [Fact]
    public async Task Follows_presence_reconnecting_back_online_and_leaving()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("short-grace", id, new JoinOptions { Create = true });
        Seen seen = Seen.Watch(aliceRoom);
        await bob.JoinAsync("short-grace", id);
        await Until(() => seen.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Online }), "bob online");

        await bob.DisposeAsync();
        await Until(() => seen.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Reconnecting }), "bob reconnecting");
        await Until(() => seen.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Left }), "bob left");
        Assert.Equal(["alice"], aliceRoom.Members.Select(member => member.Player));
        Assert.Equal(
            [MemberStatus.Online, MemberStatus.Reconnecting, MemberStatus.Left],
            seen.Presence.Where(p => p.Player == "bob").Select(p => p.Status));
    }

    // Conformance: C05
    [Theory]
    [InlineData(QosLevel.AtLeastOnce, QosLevel.AtMostOnce)]
    [InlineData(QosLevel.ExactlyOnce, QosLevel.ExactlyOnce)]
    public async Task Reconnects_by_itself_gets_a_fresh_snapshot_and_continues_without_duplicates(QosLevel commandQoS, QosLevel inboxQoS)
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice", WithQoS(commandQoS, inboxQoS));
        GrainWireClient bob = await Open("bob", WithQoS(commandQoS, inboxQoS));
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        Seen bobSees = Seen.Watch(bobRoom);
        Seen aliceSees = Seen.Watch(aliceRoom);
        ConcurrentQueue<ConnectionState> states = new();
        bob.StateChanged += states.Enqueue;

        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => bobSees.Values.LastOrDefault() == 1, "bob receives the first event");
        await server.Disconnect(bob.ClientId);
        await Until(() => states.Contains(ConnectionState.Reconnecting), "bob notices the drop");
        await aliceRoom.RequestAsync("add", new { Amount = 1 }); // bob misses this one, or gets it right after rejoining
        await Until(() => states.LastOrDefault() == ConnectionState.Connected, "bob reconnects");

        await Until(() => bobSees.Snapshots.Count >= 2, "bob gets a fresh snapshot after reconnecting");
        await Until(() => bobSees.Values.LastOrDefault() == 2, "bob has the change he missed");
        await Until(() => aliceSees.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Online }), "alice sees bob back");
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => bobSees.Values.LastOrDefault() == 3, "bob receives the next event");

        // What the app saw never went backwards and never repeated an event.
        Assert.Equal(bobSees.Values.Order(), bobSees.Values);
        Assert.Equal(bobSees.Seqs.Distinct(), bobSees.Seqs);
        Assert.DoesNotContain(aliceSees.Presence, p => p.Status == MemberStatus.Left);
        Assert.Same(bobRoom, await bob.JoinAsync<CounterView>("counter", id));
        Assert.False(bobRoom.IsClosed);
    }

    // Failure test #3 of the design.
    // Conformance: C06
    [Fact]
    public async Task Converges_when_the_last_event_is_lost_and_the_room_goes_quiet()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob", options => options.SyncInterval = TimeSpan.FromMilliseconds(800));
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        Seen seen = Seen.Watch(bobRoom);

        server.Drop(bob.ClientId, "changed", 1);
        await aliceRoom.RequestAsync("add", new { Amount = 7 });

        await Until(() => seen.Snapshots.Contains(7), "bob catches up through a sync", 6_000);
        Assert.Empty(seen.Seqs); // the event itself was never delivered; its effect arrived with the snapshot
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => seen.Values.LastOrDefault() == 8, "events continue after the snapshot");
    }

    // Conformance: C07
    [Fact]
    public async Task Repairs_a_gap_in_the_middle_of_the_stream_through_a_sync()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        Seen seen = Seen.Watch(bobRoom);

        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        server.Drop(bob.ClientId, "changed", 1);
        await aliceRoom.RequestAsync("add", new { Amount = 1 }); // lost
        await aliceRoom.RequestAsync("add", new { Amount = 1 }); // arrives, but cannot be placed yet
        await Until(() => seen.Values.LastOrDefault() == 3, "bob ends on the right value");

        Assert.Equal(seen.Values.Order(), seen.Values);
        Assert.True(seen.Snapshots.Count >= 2, "There should be the first snapshot, and the one that closed the gap.");
        Assert.DoesNotContain(2, seen.Values); // the lost event was never shown; the snapshot carried its effect
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => seen.Values.LastOrDefault() == 4, "and keeps following");
    }

    // Failure test #2 of the design.
    // Conformance: C08
    [Theory]
    [InlineData(QosLevel.AtLeastOnce, QosLevel.AtMostOnce)]
    [InlineData(QosLevel.ExactlyOnce, QosLevel.ExactlyOnce)]
    public async Task Sends_a_request_again_when_its_reply_was_lost_and_the_command_still_runs_once(QosLevel commandQoS, QosLevel inboxQoS)
    {
        GrainWireClient alice = await Open("alice", options =>
        {
            options.RetryInterval = TimeSpan.FromMilliseconds(300);
            WithQoS(commandQoS, inboxQoS)(options);
        });
        Room<CounterView> room = await alice.JoinAsync<CounterView>("pcounter", NewId(), new JoinOptions { Create = true });
        server.Drop(alice.ClientId, "$reply", 1);
        Assert.Equal(5, await room.RequestAsync<int>("add", new { Amount = 5 }));
        Assert.Equal(5, await room.RequestAsync<int>("add", new { Amount = 0 }));
    }

    // Conformance: C09
    [Fact]
    public async Task Reports_an_unknown_outcome_not_a_rejection_when_no_reply_ever_arrives()
    {
        GrainWireClient alice = await Open("alice", options =>
        {
            options.RetryInterval = TimeSpan.FromMilliseconds(200);
            options.RequestTimeout = TimeSpan.FromSeconds(1);
        });
        Room<CounterView> room = await alice.JoinAsync<CounterView>("counter", NewId(), new JoinOptions { Create = true });
        server.Drop(alice.ClientId, "$reply", 1000);
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => room.RequestAsync("add", new { Amount = 5 }));
        server.Drop(alice.ClientId, "$reply", 0);
        Assert.Equal(5, await room.RequestAsync<int>("add", new { Amount = 0 })); // it was applied, exactly once
    }

    // Conformance: C10
    [Fact]
    public async Task Finishes_a_request_that_was_in_flight_when_the_connection_dropped()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> room = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Seen bobSees = Seen.Watch(await bob.JoinAsync<CounterView>("counter", id));

        // The command is applied, but its reply is lost and then the connection goes too.
        server.Drop(alice.ClientId, "$reply", 1);
        Task<int> inFlight = room.RequestAsync<int>("add-async", new { Amount = 3 });
        await Until(() => bobSees.Values.LastOrDefault() == 3, "the command to be applied");
        await server.Disconnect(alice.ClientId);

        // After the reconnect it is sent again under the same command id, and the room answers from its memory.
        Assert.Equal(3, await inFlight.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, await room.RequestAsync<int>("add", new { Amount = 0 }));
    }

    // Conformance: C11
    [Fact]
    public async Task Fails_fast_instead_of_queueing_while_there_is_no_connection()
    {
        GrainWireClient alice = await Open("alice", options =>
        {
            options.ReconnectDelay = TimeSpan.FromSeconds(2);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(2);
        });
        Room<CounterView> room = await alice.JoinAsync<CounterView>("counter", NewId(), new JoinOptions { Create = true });
        await server.Disconnect(alice.ClientId);
        await Until(() => alice.State == ConnectionState.Reconnecting, "alice notices the drop");
        await Assert.ThrowsAsync<NotConnectedException>(() => room.RequestAsync("add", new { Amount = 1 }));
        Assert.Throws<NotConnectedException>(() => room.Send("add", new { Amount = 1 }));
        await Until(() => alice.State == ConnectionState.Connected, "alice reconnects", 8_000);
        Assert.Equal(1, await room.RequestAsync<int>("add", new { Amount = 1 }));
    }

    // Failure test #5 of the design.
    // Conformance: C12
    [Fact]
    public async Task Keeps_a_player_with_two_connections_online_while_both_reconnect()
    {
        string id = NewId();
        GrainWireClient watcher = await Open("watcher");
        Room<CounterView> watcherRoom = await watcher.JoinAsync<CounterView>("quick", id, new JoinOptions { Create = true });
        Seen watcherSees = Seen.Watch(watcherRoom);
        GrainWireClient tab1 = await Open("alice");
        GrainWireClient tab2 = await Open("alice");
        Seen sees1 = Seen.Watch(await tab1.JoinAsync<CounterView>("quick", id));
        Seen sees2 = Seen.Watch(await tab2.JoinAsync<CounterView>("quick", id));

        await Task.WhenAll(server.Disconnect(tab1.ClientId), server.Disconnect(tab2.ClientId));
        await Until(() => sees1.Snapshots.Count >= 2 && sees2.Snapshots.Count >= 2, "both connections come back and rejoin");
        await Task.Delay(1_200); // longer than this room type's grace period

        await watcherRoom.RequestAsync("add", new { Amount = 4 });
        await Until(() => sees1.Values.LastOrDefault() == 4 && sees2.Values.LastOrDefault() == 4, "both connections receive the event");
        Assert.Equal(sees1.Seqs.Last(), sees2.Seqs.Last());
        Assert.DoesNotContain(watcherSees.Presence, p => p is { Player: "alice", Status: MemberStatus.Left });
        Assert.Equal(MemberStatus.Online, watcherRoom.Members.Single(member => member.Player == "alice").Status);
    }

    // Conformance: C13
    [Fact]
    public async Task Reconnects_with_a_new_token_when_the_server_closes_for_an_expired_one_and_keeps_its_seat()
    {
        string id = NewId();
        int tokens = 0;
        GrainWireClient bob = await Open("bob");
        GrainWireClient alice = await Open("alice", options =>
        {
            // Shorter than this, a connection does not start the back-off again by lasting.
            options.MaxReconnectDelay = TimeSpan.FromSeconds(10);
            options.AccessTokenProvider = _ => ValueTask.FromResult<string?>(ExpiringAuthenticator.Token(Interlocked.Increment(ref tokens) <= 2 ? 1_500 : 60_000));
        });
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        Seen aliceSees = Seen.Watch(aliceRoom);
        Seen bobSees = Seen.Watch(bobRoom);
        ConcurrentQueue<ConnectionState> states = new();
        alice.StateChanged += states.Enqueue;

        await Until(() => Volatile.Read(ref tokens) == 3 && alice.State == ConnectionState.Connected, "alice's token expires twice, and she comes back with a new one each time");

        // Each expiry started the back-off again: the second reconnect waited the first delay, as the first did.
        Assert.Equal(TimeSpan.FromMilliseconds(200), alice.NextReconnectDelay);
        Assert.Equal([ConnectionState.Reconnecting, ConnectionState.Connected, ConnectionState.Reconnecting, ConnectionState.Connected], states);

        await Until(() => aliceSees.Snapshots.Count >= 2, "alice joins her room again after each reconnect");
        Assert.Equal(1, await aliceRoom.RequestAsync<int>("add", new { Amount = 1 }));
        await Until(() => bobSees.Values.LastOrDefault() == 1, "bob receives alice's change");
        Assert.Equal("owner", aliceRoom.You?.Role);
        Assert.DoesNotContain(bobSees.Presence, p => p is { Player: "alice", Status: MemberStatus.Left });
        Assert.Equal(MemberStatus.Online, bobRoom.Members.Single(member => member.Player == "alice").Status);
    }

    // Conformance: C14
    [Fact]
    public async Task A_rejoin_the_room_cannot_read_closes_the_room_and_is_not_tried_again()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        Room<CounterView> room = await alice.JoinAsync<CounterView>("strict-return", id, new JoinOptions { Create = true, Data = "nonsense" });
        ConcurrentQueue<ClosedInfo> closed = new();
        room.OnClosed(closed.Enqueue);

        await server.Disconnect(alice.ClientId);
        await Until(() => closed.Count == 1, "the room closes because its rejoin cannot be read");

        ClosedInfo info = closed.Single();
        Assert.Equal(RoomClosedReason.Removed, info.Reason);
        Assert.StartsWith("The payload could not be read", info.Message);
        Assert.True(room.IsClosed);
        await Until(() => alice.State == ConnectionState.Connected, "alice is connected again");
        Assert.Equal(1, StrictReturnRoom.Rejoins[id]);

        // A rejoin tried again would come within a few reconnect delays.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Single(closed);
        Assert.Equal(ConnectionState.Connected, alice.State);
        Assert.Equal(1, StrictReturnRoom.Rejoins[id]);
    }

    // Conformance: C15
    [Fact]
    public async Task Tells_the_app_when_it_is_kicked_when_the_room_closes_and_when_the_room_is_lost()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        ConcurrentQueue<ClosedInfo> bobClosed = new();
        bobRoom.OnClosed(bobClosed.Enqueue);

        await aliceRoom.RequestAsync("kick", new { Player = "bob" });
        await Until(() => bobClosed.Count == 1, "bob is told");
        Assert.Equal([new ClosedInfo(RoomClosedReason.Kicked, "bye")], bobClosed);
        Assert.True(bobRoom.IsClosed);
        RoomClosedException kicked = await Assert.ThrowsAsync<RoomClosedException>(() => bobRoom.RequestAsync("add", new { Amount = 1 }));
        Assert.Equal(RoomClosedReason.Kicked, kicked.Reason);

        // The command that closes the room completes normally, whichever of its reply and the closure notice comes first.
        ConcurrentQueue<ClosedInfo> aliceClosed = new();
        aliceRoom.OnClosed(aliceClosed.Enqueue);
        await aliceRoom.RequestAsync("close");
        await Until(() => aliceClosed.Count == 1, "alice is told");
        Assert.Equal([new ClosedInfo(RoomClosedReason.Closed, "done")], aliceClosed);

        // An in-memory room whose server-side state disappears.
        Room<CounterView> lostRoom = await alice.JoinAsync<CounterView>("counter", NewId(), new JoinOptions { Create = true });
        ConcurrentQueue<ClosedInfo> lost = new();
        lostRoom.OnClosed(lost.Enqueue);
        await lostRoom.RequestAsync("deactivate");
        await Until(() => lost.Count == 1, "alice learns the room is lost");
        Assert.Equal(RoomClosedReason.Lost, lost.Single().Reason);
    }

    // Conformance: C16
    [Fact]
    public async Task Recovers_a_persistent_room_that_restarted_without_the_app_doing_anything()
    {
        GrainWireClient alice = await Open("alice");
        Room<CounterView> room = await alice.JoinAsync<CounterView>("pcounter", NewId(), new JoinOptions { Create = true });
        Seen seen = Seen.Watch(room);
        await room.RequestAsync("add", new { Amount = 9 });
        await room.RequestAsync("deactivate");
        await Until(() => seen.Snapshots.Contains(9), "a snapshot from the restarted room");
        Assert.Equal(10, await room.RequestAsync<int>("add", new { Amount = 1 }));
        await Until(() => seen.Values.LastOrDefault() == 10, "events flow in the new epoch");
        Assert.False(room.IsClosed);
    }

    // Conformance: C17
    [Fact]
    public async Task Stops_following_a_room_after_leaving_it()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        Seen seen = Seen.Watch(bobRoom);
        ConcurrentQueue<ClosedInfo> closed = new();
        bobRoom.OnClosed(closed.Enqueue);

        await bobRoom.LeaveAsync();
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Task.Delay(300);
        Assert.Empty(seen.Seqs);
        Assert.Empty(closed); // leaving is the app's own doing, so nothing is reported back to it
        RoomClosedException left = await Assert.ThrowsAsync<RoomClosedException>(() => bobRoom.RequestAsync("add", new { Amount = 1 }));
        Assert.Equal(RoomClosedReason.Left, left.Reason);
        await bobRoom.LeaveAsync();
    }

    // ---------------------------------------------------------------- kept events (message retention)

    private sealed record Said(string Text, string By);

    /// <summary>
    /// A client that stays away for longer than it takes the "quick" and "quiet" rooms to remove a member. That is half
    /// a second of grace after the room hears of the lost connection, which it does at once or, when that call is
    /// lost, when the gateway's lease runs out 0.9 s later. The first reconnect comes after 0.75 to 1.25 times the delay.
    /// </summary>
    private static void AwayForLong(GrainWireClientOptions options)
    {
        options.ReconnectDelay = TimeSpan.FromMilliseconds(3000);
        options.MaxReconnectDelay = TimeSpan.FromMilliseconds(4000);
    }

    /// <summary>What a room's "said" events told the app, in order: the text, with "(replayed)" behind one that came in a catch-up.</summary>
    private static ConcurrentQueue<string> WatchSaid(Room<CounterView> room, ConcurrentQueue<long>? positions = null)
    {
        ConcurrentQueue<string> said = new();
        room.On<Said>("said", (data, meta) =>
        {
            said.Enqueue(meta.Replayed ? data.Text + " (replayed)" : data.Text);
            positions?.Enqueue(meta.History ?? 0);
        });
        return said;
    }

    // Conformance: C18
    [Fact]
    public async Task Gets_every_kept_event_once_and_in_order_across_a_reconnect_and_pages_back_to_older_ones()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        await aliceRoom.RequestAsync("say", new { Text = "before bob" });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        ConcurrentQueue<long> positions = new();
        ConcurrentQueue<string> said = WatchSaid(bobRoom, positions);
        ConcurrentQueue<ConnectionState> states = new();
        bob.StateChanged += states.Enqueue;

        await aliceRoom.RequestAsync("say", new { Text = "one" });
        await Until(() => said.Count == 1, "bob receives the first kept event");
        await server.Disconnect(bob.ClientId);
        await Until(() => states.Contains(ConnectionState.Reconnecting), "bob notices the drop");
        await aliceRoom.RequestAsync("say", new { Text = "two" });   // bob misses these, or gets them right after rejoining
        await aliceRoom.RequestAsync("typing");
        await aliceRoom.RequestAsync("say", new { Text = "three" });
        await Until(() => states.LastOrDefault() == ConnectionState.Connected, "bob reconnects");
        // The client is connected before it is back in its rooms. "four" is live only when it is sent after that.
        await Until(() => said.Count == 3, "bob has the kept events he missed");
        await aliceRoom.RequestAsync("say", new { Text = "four" });
        await Until(() => said.Count == 4, "bob has every kept event");

        // Each one once and in order, whether it arrived live or with the snapshot of the rejoin.
        Assert.Equal(["one", "two", "three", "four"], said.Select(text => text.Replace(" (replayed)", "", StringComparison.Ordinal)));
        Assert.Equal([2L, 3L, 4L, 5L], positions);
        Assert.Equal("four", said.Last());

        // What was kept before bob joined is one page back. It was sent to every member, so he can read it.
        HistoryPage page = await bobRoom.GetHistoryAsync();
        HistoryEvent older = Assert.Single(page.Events);
        Assert.Equal(("said", 1L, "before bob"), (older.Name, older.Position, older.Data.GetProperty("text").GetString()));
        Assert.False(page.More);
        Assert.Empty((await bobRoom.GetHistoryAsync()).Events);

        // A named position reads from there, however often.
        Assert.Equal([3L, 4L], (await bobRoom.GetHistoryAsync(limit: 2, before: 5)).Events.Select(kept => kept.Position));
        Assert.True((await bobRoom.GetHistoryAsync(limit: 2, before: 5)).More);
    }

    // Conformance: C19
    [Fact]
    public async Task Replays_kept_events_that_were_lost_on_the_way_before_the_snapshot_that_repairs_the_gap()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob");
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("counter", id, new JoinOptions { Create = true });
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        List<string> seen = [];
        bobRoom.OnSnapshot((_, info) =>
        {
            lock (seen)
            {
                seen.Add(info.HistoryGap ? "snapshot with a gap" : "snapshot");
            }
        });
        bobRoom.On<Said>("said", (data, meta) =>
        {
            lock (seen)
            {
                seen.Add(meta.Replayed ? data.Text + " (replayed)" : data.Text);
            }
        });

        // The first two never arrive. The third shows the gap; the sync that follows it brings a snapshot, and the
        // room's answer to bob's place brings the two that were lost, and the third again, which is not given twice.
        server.Drop(bob.ClientId, "said", 2);
        await aliceRoom.RequestAsync("say", new { Text = "one" });
        await aliceRoom.RequestAsync("say", new { Text = "two" });
        await aliceRoom.RequestAsync("say", new { Text = "three" });
        await Until(() =>
        {
            lock (seen)
            {
                return seen.Count(entry => entry.EndsWith("(replayed)", StringComparison.Ordinal)) == 3;
            }
        }, "bob has the kept events that were lost");

        await aliceRoom.RequestAsync("say", new { Text = "four" });
        await Until(() =>
        {
            lock (seen)
            {
                return seen.Contains("four");
            }
        }, "bob receives the next kept event");

        // The replayed events come before the snapshot that carries them, and live events after it.
        lock (seen)
        {
            Assert.Equal(["snapshot", "one (replayed)", "two (replayed)", "three (replayed)", "snapshot", "four"], seen);
        }
    }

    // The same fault, when the client has seen no kept event and so names no place: a snapshot at exactly its old
    // position would pass for proof that it missed nothing.
    // Conformance: C20
    [Fact]
    public async Task A_player_who_was_removed_before_anything_was_kept_gets_what_was_kept_while_they_were_out()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");
        GrainWireClient bob = await Open("bob", AwayForLong);

        // In this room type nothing is sent when a member is removed, so bob's stream ends where his client stands.
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("quiet", id, new JoinOptions { Create = true });
        Seen aliceSees = Seen.Watch(aliceRoom);
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("quiet", id);
        Seen bobSees = Seen.Watch(bobRoom);
        ConcurrentQueue<string> said = WatchSaid(bobRoom);
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => bobSees.Values.LastOrDefault() == 1, "bob receives an event");

        await server.Disconnect(bob.ClientId);
        await Until(() => aliceSees.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Left }), "bob is removed");
        await aliceRoom.RequestAsync("say", new { Text = "one" });
        await aliceRoom.RequestAsync("say", new { Text = "two" });

        await Until(() => said.Count == 2, "bob has what was kept while he was out", 15_000);
        Assert.Equal(["one (replayed)", "two (replayed)"], said);
        await aliceRoom.RequestAsync("say", new { Text = "three" });
        await Until(() => said.Count == 3, "bob receives the next kept event");
        Assert.Equal("three", said.Last());
    }

    // The fault of design 5.7, seen from the client: its snapshot after the new join must not be older than where it is.
    // Conformance: C21
    [Fact]
    public async Task A_player_who_was_removed_while_away_follows_the_room_again_after_coming_back()
    {
        string id = NewId();
        GrainWireClient alice = await Open("alice");

        GrainWireClient bob = await Open("bob", AwayForLong);
        Room<CounterView> aliceRoom = await alice.JoinAsync<CounterView>("quick", id, new JoinOptions { Create = true });
        Seen aliceSees = Seen.Watch(aliceRoom);
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("quick", id);
        Seen bobSees = Seen.Watch(bobRoom);
        ConcurrentQueue<string> said = WatchSaid(bobRoom);
        for (int i = 1; i <= 3; i++)
        {
            await aliceRoom.RequestAsync("add", new { Amount = 1 });
        }

        await Until(() => bobSees.Values.LastOrDefault() == 3, "bob receives three events");

        await server.Disconnect(bob.ClientId);
        await Until(() => aliceSees.Presence.Any(p => p is { Player: "bob", Status: MemberStatus.Left }), "bob is removed");
        await aliceRoom.RequestAsync("add", new { Amount = 10 });
        await aliceRoom.RequestAsync("say", new { Text = "while bob was out" });

        // Bob joins anew in the room's same stream. He gets the state as it is now and what was kept meanwhile,
        await Until(() => aliceSees.Presence.Count(p => p is { Player: "bob", Status: MemberStatus.Online }) == 2, "bob is back", 15_000);
        await Until(() => bobSees.Snapshots.LastOrDefault() == 13, "bob has the state as it is now");
        await Until(() => said.Count == 1, "bob has what was kept while he was out");
        Assert.Equal("while bob was out (replayed)", said.Single());

        // and the events after it, none of them dropped as one he already has.
        await aliceRoom.RequestAsync("add", new { Amount = 1 });
        await Until(() => bobSees.Values.LastOrDefault() == 14, "bob receives the next event");
        Assert.False(bobRoom.IsClosed);
    }

    private sealed record Invite(string Game);

    // Conformance: C22
    [Fact]
    public async Task Notices_from_server_code_reach_every_client_of_the_user_from_the_moment_it_is_connected()
    {
        string player = "user-" + NewId();
        IRoomCommands commands = server.Node.App.Services.GetRequiredService<IRoomCommands>();
        ConcurrentQueue<string> seen1 = new();
        ConcurrentQueue<string> seen2 = new();
        GrainWireClient tab1 = await Open(player, o => o.OnUserChannel = user => user.On<Invite>("invite", invite => seen1.Enqueue(invite.Game)));

        // Right after connecting, without waiting for anything: the channel is joined, so the notice is sent.
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = "g1" }));
        GrainWireClient tab2 = await Open(player, o => o.OnUserChannel = user => user.On<Invite>("invite", invite => seen2.Enqueue(invite.Game)));
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = "g2" }, keep: true));
        await Until(() => seen1.Count == 2 && seen2.Count == 1, "both tabs get the notices");
        Assert.Equal(["g1", "g2"], seen1);
        Assert.Equal(["g2"], seen2);
        Assert.NotNull(tab1.User);
        Assert.NotNull(tab2.User);
    }

    // Conformance: C23
    [Fact]
    public async Task A_new_client_gets_the_notices_kept_while_the_user_had_nothing_open_before_live_ones()
    {
        string player = "user-" + NewId();
        IRoomCommands commands = server.Node.App.Services.GetRequiredService<IRoomCommands>();

        // The user has never connected: a notice to keep waits in the channel's storage, the other one is dropped.
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = "g1" }, keep: true));
        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = "lost" }));

        // A brand-new client with only an invite handler gets it, replayed, before anything live.
        ConcurrentQueue<string> seen = new();
        await Open(player, o => o.OnUserChannel = user =>
            user.On<Invite>("invite", (invite, meta) => seen.Enqueue(meta.Replayed ? invite.Game + " (replayed)" : invite.Game)));
        await Until(() => !seen.IsEmpty, "the kept notice");
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = "g2" }));
        await Until(() => seen.Count == 2, "the live notice");
        Assert.Equal(["g1 (replayed)", "g2"], seen);
    }

    // Conformance: C24
    [Fact]
    public async Task History_pages_of_a_new_client_continue_from_its_catch_up()
    {
        string player = "user-" + NewId();
        IRoomCommands commands = server.Node.App.Services.GetRequiredService<IRoomCommands>();

        // Three notices of 20 KB. One catch-up holds 32 KB, or one notice that is larger: it carries the newest alone.
        foreach (string game in new[] { "g1", "g2", "g3" })
        {
            Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(player), "invite", new { Game = game, Pad = new string('x', 20_000) }, keep: true));
        }

        // Asked for at once, the pages wait for the catch-up and continue from it, each where the one before ended.
        GrainWireClient later = await Open(player);
        HistoryPage first = await later.User!.GetHistoryAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
        HistoryPage second = await later.User.GetHistoryAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, Assert.Single(first.Events).Position);
        Assert.Equal(1, Assert.Single(second.Events).Position);
        Assert.Equal("g1", second.Events[0].Data.GetProperty("game").GetString());
    }
}

/// <summary>All of the above with clients that ask for MessagePack.</summary>
public sealed class ClientIntegrationMessagePackTests(ClientServerFixture server) : ClientIntegrationTests(server)
{
    protected override WireFormat Format => WireFormat.MessagePack;
}
