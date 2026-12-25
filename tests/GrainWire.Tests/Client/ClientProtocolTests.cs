using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using GrainWire.Client;
using MqttWire;
using JoinOptions = GrainWire.Client.JoinOptions;

namespace GrainWire.Tests.Client;

/// <summary>
/// The .NET client against a scripted server (<see cref="ScriptedGateway"/>), for behaviour that depends on the order
/// in which messages arrive, and on messages that never arrive.
/// </summary>
public sealed class ClientProtocolTests : IAsyncLifetime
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

    /// <summary>Joins the scripted room; the "server" sends a snapshot at position <paramref name="at"/> and accepts.</summary>
    private async Task<Room<Counter>> Join(GrainWireClient client, long at = 0, int value = 0)
    {
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true });
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at, value);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "created");
        return await joining.WaitAsync(s_patience);
    }

    /// <summary>Records what a room shows the app, in the order the app sees it: "S5" is a snapshot with value 5, "E6" an event.</summary>
    private static ConcurrentQueue<string> Watch(Room<Counter> room)
    {
        ConcurrentQueue<string> seen = new();
        room.OnSnapshot((view, _) => seen.Enqueue(view is null ? "S-" : "S" + view.Value));
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}"));
        return seen;
    }

    /// <summary>How many times the client has asked to join so far.</summary>
    private int Joins() => _gateway.All().Count(published => published.Topic.EndsWith("/sys/join", StringComparison.Ordinal));

    /// <summary>How many messages the client has published to topics that end in <paramref name="path"/> so far.</summary>
    private int Sent(string path) => _gateway.All().Count(published => published.Topic.EndsWith(path, StringComparison.Ordinal));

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
    public async Task Connects_with_mqtt_5_and_publishes_what_the_protocol_describes()
    {
        GrainWireClient client = await Connect();
        Assert.Equal(ConnectionState.Connected, client.State);
        Assert.Matches("^[A-Za-z0-9_-]{16,128}$", client.ClientId);

        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true, Options = new { Start = 4 }, Data = new { Role = "player" } });
        Published join = await _gateway.Next("sys/join");
        Assert.Equal($$$"""{"cmd":"{{{join.CommandId}}}","create":true,"options":{"start":4},"data":{"role":"player"}}""", join.Body.GetRawText());
        await _gateway.Snapshot(client.ClientId, at: 41, value: 4);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "created");
        Room<Counter> room = await joining.WaitAsync(s_patience);
        Assert.Equal(new Counter(4), room.View);
        Assert.Equal(new Member("alice", "owner", MemberStatus.Online), room.You);
        Assert.Equal<Member>([new Member("alice", "owner", MemberStatus.Online)], room.Members);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 2 });
        Published add = await _gateway.Next("cmd/add");
        Assert.Equal($$$"""{"cmd":"{{{add.CommandId}}}","ri":"i1","d":{"amount":2}}""", add.Body.GetRawText());
        Assert.NotEqual(join.CommandId, add.CommandId);
        await _gateway.Reply(client.ClientId, add.CommandId, d: "6");
        Assert.Equal(6, await adding.WaitAsync(s_patience));

        room.Send("touch");
        Published touch = await _gateway.Next("cmd/touch");
        Assert.Equal($$$"""{"cmd":"{{{touch.CommandId}}}","noreply":true,"ri":"i1"}""", touch.Body.GetRawText());

        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal($$$"""{"cmd":"{{{sync.CommandId}}}","ri":"i1","se":"e1","seq":41}""", sync.Body.GetRawText());
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "in-sync");
        await syncing.WaitAsync(s_patience);

        Task leaving = room.LeaveAsync();
        Published leave = await _gateway.Next("sys/leave");
        await _gateway.Reply(client.ClientId, leave.CommandId, code: "left");
        await leaving.WaitAsync(s_patience);
        Assert.Equal(RoomClosedReason.Left, room.ClosedReason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_completes_once_both_the_reply_and_the_snapshot_are_in_whichever_comes_first(bool snapshotFirst)
    {
        GrainWireClient client = await Connect();
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");

        if (snapshotFirst)
        {
            await _gateway.Snapshot(client.ClientId, at: 3, value: 7);
        }
        else
        {
            await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        }

        await Task.Delay(100);
        Assert.False(joining.IsCompleted, "The room must not be handed out with only half of the join.");

        if (snapshotFirst)
        {
            await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        }
        else
        {
            await _gateway.Snapshot(client.ClientId, at: 3, value: 7);
        }

        Room<Counter> room = await joining.WaitAsync(s_patience);
        Assert.Equal(7, room.View!.Value);

        // The stream continues right after the snapshot's position.
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Event(client.ClientId, seq: 4, value: 8);
        await Until(() => seen.Count == 2, "the event after the snapshot");
        Assert.Equal(["S7", "E8#4"], seen);
    }

    [Fact]
    public async Task Join_asks_for_the_snapshot_again_when_it_was_lost()
    {
        GrainWireClient client = await Connect();
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");

        // No snapshot: after the gap wait the client says it has nothing yet.
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(-1, sync.Body.GetProperty("seq").GetInt64());
        Assert.False(joining.IsCompleted);
        await _gateway.Snapshot(client.ClientId, at: 2, value: 9);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        Assert.Equal(9, (await joining.WaitAsync(s_patience)).View!.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_command_completes_whether_its_events_or_its_reply_arrive_first(bool eventsFirst)
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published add = await _gateway.Next("cmd/add");
        if (eventsFirst)
        {
            await _gateway.Event(client.ClientId, seq: 1, value: 1);
            await _gateway.Event(client.ClientId, seq: 2, value: 2);
            await Until(() => seen.Count == 3, "both events");
            Assert.False(adding.IsCompleted, "Events do not stand in for the reply.");
            await _gateway.Reply(client.ClientId, add.CommandId, d: "2");
        }
        else
        {
            await _gateway.Reply(client.ClientId, add.CommandId, d: "2");
            Assert.Equal(2, await adding.WaitAsync(s_patience));
            await _gateway.Event(client.ClientId, seq: 1, value: 1);
            await _gateway.Event(client.ClientId, seq: 2, value: 2);
        }

        Assert.Equal(2, await adding.WaitAsync(s_patience));
        await Until(() => seen.Count == 3, "both events");
        Assert.Equal(["S0", "E1#1", "E2#2"], seen);
    }

    [Fact]
    public async Task Events_reach_the_app_in_order_and_once_however_they_arrive()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);
        List<string> any = [];
        room.OnAny((name, data, meta) => any.Add($"{name}:{data.GetProperty("value").GetInt32()}#{meta.Seq}"));

        await _gateway.Event(client.ClientId, seq: 2, value: 2);
        await _gateway.Event(client.ClientId, seq: 3, value: 3);
        await _gateway.Event(client.ClientId, seq: 2, value: 2);
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 3, value: 3);
        await _gateway.Event(client.ClientId, seq: 4, value: 4);

        await Until(() => seen.Count == 5, "four events");
        Assert.Equal(["S0", "E1#1", "E2#2", "E3#3", "E4#4"], seen);
        Assert.Equal(["changed:1#1", "changed:2#2", "changed:3#3", "changed:4#4"], any);
        Assert.DoesNotContain(_gateway.All(), p => p.Topic.EndsWith("/sys/sync", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("e2", "i1")] // the room restarted on the server: a new stream epoch
    [InlineData("e9", "i2")] // the room was closed and created again under the same id: a new incarnation
    public async Task A_new_epoch_or_incarnation_is_followed_only_through_a_snapshot(string se, string ri)
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client, at: 5, value: 5);
        ConcurrentQueue<string> seen = Watch(room);

        // An event of a stream the client is not following cannot be placed: it asks where it stands.
        await _gateway.Event(client.ClientId, seq: 1, value: 100, se, ri);
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(("i1", "e1", 5L), (sync.Body.GetProperty("ri").GetString(), sync.Body.GetProperty("se").GetString(), sync.Body.GetProperty("seq").GetInt64()));
        Assert.Equal(["S5"], seen);

        await _gateway.Snapshot(client.ClientId, at: 0, value: 99, se, ri);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await Until(() => seen.Count == 3, "the snapshot and the held event");
        Assert.Equal(["S5", "S99", "E100#1"], seen);

        // Commands now name the stream the client follows.
        Task adding = room.RequestAsync("add");
        Published add = await _gateway.Next("cmd/add");
        Assert.Equal(ri, add.Body.GetProperty("ri").GetString());
        await _gateway.Reply(client.ClientId, add.CommandId);
        await adding.WaitAsync(s_patience);
    }

    [Fact]
    public async Task A_late_snapshot_of_an_epoch_the_room_has_left_does_not_reach_the_app()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client, at: 0, value: 0);
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Event(client.ClientId, seq: 1, value: 1);

        // The room restarted on the server, and the client follows the new epoch.
        await _gateway.Snapshot(client.ClientId, at: 0, value: 10, se: "e2");
        await _gateway.Event(client.ClientId, seq: 1, value: 11, se: "e2");
        await Until(() => seen.Count == 4, "the new epoch");

        // What was still on its way from the old epoch: its snapshot, and an event the app already has.
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 2, value: 12, se: "e2");
        await Until(() => seen.Count == 5, "the next event of the new epoch");
        Assert.Equal(["S0", "E1#1", "S10", "E11#1", "E12#2"], seen);
        Assert.Equal(10, room.View!.Value);
    }

    [Fact]
    public async Task A_room_that_followed_a_late_snapshot_of_an_older_epoch_returns_when_the_server_answers_its_sync()
    {
        // The client joins in epoch e2. A snapshot of e1, which it never saw, arrives late and looks like a restart.
        GrainWireClient client = await Connect();
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 4, value: 4, se: "e2");
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        Room<Counter> room = await joining.WaitAsync(s_patience);
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Snapshot(client.ClientId, at: 7, value: 70, se: "e1");
        await Until(() => seen.Count == 2, "the late snapshot");

        // The server answers a sync with the snapshot of e2, the epoch that is current, and the room follows it again.
        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal("e1", sync.Body.GetProperty("se").GetString());
        await _gateway.Snapshot(client.ClientId, at: 5, value: 5, se: "e2");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced", se: "e2", at: 5);
        await syncing.WaitAsync(s_patience);
        await _gateway.Event(client.ClientId, seq: 6, value: 6, se: "e2");
        await Until(() => seen.Count == 4, "the snapshot of the current epoch and its next event");
        Assert.Equal(["S4", "S70", "S5", "E6#6"], seen);
    }

    [Fact]
    public async Task C32_A_room_stays_on_its_epoch_when_a_syncs_snapshot_is_lost_and_a_late_one_of_an_older_epoch_arrives_in_its_place()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client, at: 0, value: 0);
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Snapshot(client.ClientId, at: 0, value: 10, se: "e2");
        await _gateway.Event(client.ClientId, seq: 1, value: 11, se: "e2");
        await Until(() => seen.Count == 4, "the new epoch");

        // The server answers a sync with a snapshot of e2 (at 3), which is lost. What arrives between the request and
        // the reply is a snapshot of e1 that was still on its way.
        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced", se: "e2", at: 3);
        await syncing.WaitAsync(s_patience);

        // The room is still on e2: nothing of e1 is shown a second time.
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 2, value: 12, se: "e2");
        await Until(() => seen.Count >= 5, "the next event of e2");
        Assert.Equal(["S0", "E1#1", "S10", "E11#1", "E12#2"], seen);
        Assert.Equal(10, room.View!.Value);
    }

    [Fact]
    public async Task A_sync_that_one_caller_gives_up_goes_on_for_the_others()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        using CancellationTokenSource cancellation = new();
        Task givenUp = room.SyncAsync(cancellation.Token);
        Task waiting = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givenUp.WaitAsync(s_patience));
        Assert.False(waiting.IsCompleted, "The other caller still waits.");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "in-sync");
        await waiting.WaitAsync(s_patience);
    }

    [Fact]
    public async Task C39_A_sync_of_an_earlier_connection_is_not_sent_on_the_next_one_and_does_not_end_the_sync_made_there()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(200));
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);
        Task first = room.SyncAsync();
        Published lost = await _gateway.Next("sys/sync");
        await _gateway.Disconnect(client.ClientId);
        await first.WaitAsync(s_patience);
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0, se: "e2");
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await _gateway.Event(client.ClientId, seq: 1, value: 1, se: "e2");
        await Until(() => seen.Contains("E1#1"), "the first event after the rejoin");

        Task second = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        Assert.NotEqual(lost.CommandId, sync.CommandId);
        await Task.Delay(500);
        Assert.False(second.IsCompleted, "The second sync still waits for its own reply.");
        Assert.Single(_gateway.All(), published => published.Topic.EndsWith("/sys/sync", StringComparison.Ordinal) && published.CommandId == lost.CommandId);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "in-sync");
        await second.WaitAsync(s_patience);
    }

    [Fact]
    public async Task A_closure_notice_that_overtakes_the_reply_does_not_fail_the_command_that_closed_the_room()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<ClosedInfo> closed = new();
        room.OnClosed(closed.Enqueue);

        Task<string> closing = room.RequestAsync<string>("close");
        Published close = await _gateway.Next("cmd/close");
        await _gateway.Closed(client.ClientId, "closed", "done");
        await Until(() => room.IsClosed, "the room to close");
        await Task.Delay(50);
        Assert.False(closing.IsCompleted, "The command still waits for its own reply.");

        await _gateway.Reply(client.ClientId, close.CommandId, d: "\"bye\"");
        Assert.Equal("bye", await closing.WaitAsync(s_patience));
        Assert.Equal([new ClosedInfo(RoomClosedReason.Closed, "done")], closed);
        Assert.Equal(RoomClosedReason.Closed, room.ClosedReason);

        RoomClosedException after = await Assert.ThrowsAsync<RoomClosedException>(() => room.RequestAsync("add"));
        Assert.Equal(RoomClosedReason.Closed, after.Reason);
        Assert.Throws<RoomClosedException>(() => room.Send("add"));

        // The room is forgotten, so joining again starts over instead of returning the closed one.
        Task<Room<Counter>> again = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0, se: "e5", ri: "i2");
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        Assert.NotSame(room, await again.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_command_of_a_closed_room_is_still_sent_again_while_the_same_room_is_being_joined_anew()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(200));
        Room<Counter> room = await Join(client);

        Task<string> closing = room.RequestAsync<string>("close");
        Published close = await _gateway.Next("cmd/close");
        await _gateway.Closed(client.ClientId, "closed", "done");
        await Until(() => room.IsClosed, "the room to close");

        // A new room under the same key, not joined yet. The command belongs to the closed one and does not wait for it.
        Task<Room<Counter>> again = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        Published resent = await _gateway.Next("cmd/close", timeoutMs: 2000);
        Assert.Equal(close.CommandId, resent.CommandId);
        Assert.False(again.IsCompleted);

        await _gateway.Reply(client.ClientId, close.CommandId, d: "\"bye\"");
        Assert.Equal("bye", await closing.WaitAsync(s_patience));

        await _gateway.Snapshot(client.ClientId, at: 0, value: 0, se: "e5", ri: "i2");
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        Assert.NotSame(room, await again.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_request_without_a_reply_is_sent_again_with_the_same_command_id()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(150));
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        Published second = await _gateway.Next("cmd/add");
        Published third = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        Assert.Equal(first.Body.GetRawText(), third.Body.GetRawText());

        await _gateway.Reply(client.ClientId, first.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));

        // A late duplicate of the reply is ignored, and the next request gets an id of its own.
        await _gateway.Reply(client.ClientId, first.CommandId, d: "5");
        Task<int> next = room.RequestAsync<int>("add", new { Amount = 5 });
        Published other = await _gateway.Next("cmd/add");
        Assert.NotEqual(first.CommandId, other.CommandId);
        await _gateway.Reply(client.ClientId, other.CommandId, d: "10");
        Assert.Equal(10, await next.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_request_that_never_gets_a_reply_ends_as_unknown_not_as_rejected()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.RetryInterval = TimeSpan.FromMilliseconds(150);
            options.RequestTimeout = TimeSpan.FromMilliseconds(700);
        });
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published sent = await _gateway.Next("cmd/add");
        OutcomeUnknownException unknown = await Assert.ThrowsAsync<OutcomeUnknownException>(() => adding.WaitAsync(s_patience));
        Assert.Equal(sent.CommandId, unknown.CommandId);
        Assert.False(room.IsClosed);

        // A timeout of its own, shorter than the client's.
        Task quick = room.RequestAsync("add", timeout: TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => quick.WaitAsync(TimeSpan.FromMilliseconds(600)));
    }

    [Fact]
    public async Task Rejections_and_errors_are_different_exceptions()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);

        Task rejectedTask = room.RequestAsync("add");
        await _gateway.Reply(client.ClientId, (await _gateway.Next("cmd/add")).CommandId, "rejected", "custom-code");
        RejectedException rejected = await Assert.ThrowsAsync<RejectedException>(() => rejectedTask.WaitAsync(s_patience));
        Assert.Equal("custom-code", rejected.Code);

        Task failedTask = room.RequestAsync("add");
        await _gateway.Reply(client.ClientId, (await _gateway.Next("cmd/add")).CommandId, "error", "handler-error");
        RoomException failed = await Assert.ThrowsAsync<RoomException>(() => failedTask.WaitAsync(s_patience));
        Assert.Equal("handler-error", failed.Code);
        Assert.False(room.IsClosed);

        // Some errors say the room is gone for this client.
        ConcurrentQueue<ClosedInfo> closed = new();
        room.OnClosed(closed.Enqueue);
        Task staleTask = room.RequestAsync("add");
        await _gateway.Reply(client.ClientId, (await _gateway.Next("cmd/add")).CommandId, "error", "stale-room");
        Assert.Equal("stale-room", (await Assert.ThrowsAsync<RoomException>(() => staleTask.WaitAsync(s_patience))).Code);
        await Until(() => closed.Count == 1, "the room to be reported lost");
        Assert.Equal(RoomClosedReason.Lost, room.ClosedReason);
    }

    [Fact]
    public async Task An_unavailable_room_leaves_the_request_waiting_to_be_sent_again()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(150));
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, first.CommandId, "error", "unavailable");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        Assert.False(adding.IsCompleted);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_gateway_that_does_not_know_the_connection_is_joined_again_before_the_command_is_sent_again()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, first.CommandId, "error", "not-joined");

        Published rejoin = await _gateway.Next("sys/join");
        Assert.False(rejoin.Body.GetProperty("create").GetBoolean());
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");

        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
        Assert.Equal(["S0", "S0"], seen);
    }

    [Fact]
    public async Task A_command_waits_while_the_join_it_needs_cannot_be_done_yet_and_goes_out_once_the_room_is_back()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, first.CommandId, "error", "not-joined");

        // The join the command needs fails for a passing reason, twice.
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, rejoin.CommandId, status: "error", code: "unavailable");
        Published again = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, again.CommandId, status: "error", code: "unavailable");

        // The room keeps trying, a little later each time, and the command is not sent to a room that is not joined.
        Published last = await _gateway.Next("sys/join");
        Assert.Equal(1, _gateway.All().Count(published => published.Topic.EndsWith("/cmd/add", StringComparison.Ordinal)));
        Assert.False(adding.IsCompleted);
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, last.CommandId, code: "joined");

        // Back in the room: the command goes out again under its original id.
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
        Assert.Equal(["S0", "S0"], seen);
        Assert.Equal(4, Joins());
    }

    [Fact]
    public async Task A_command_is_not_sent_again_by_its_retry_timer_while_its_room_is_still_waiting_to_join()
    {
        TimeSpan retryInterval = TimeSpan.FromMilliseconds(200);
        GrainWireClient client = await Connect(options =>
        {
            options.RetryInterval = retryInterval;
            options.ReconnectDelay = TimeSpan.FromMilliseconds(100);
            options.MaxReconnectDelay = TimeSpan.FromMilliseconds(400);
        });
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        Stopwatch sinceSent = Stopwatch.StartNew();
        await _gateway.Reply(client.ClientId, first.CommandId, "error", "not-joined");

        // The join keeps failing for longer than the retry timer of the command (0.2 s): the room waits about 0.1 s,
        // 0.2 s and then 0.4 s between its attempts.
        for (int attempt = 2; attempt <= 4; attempt++)
        {
            Published failing = await _gateway.Next("sys/join");
            await _gateway.Reply(client.ClientId, failing.CommandId, status: "error", code: "unavailable");
        }

        Published last = await _gateway.Next("sys/join");
        Assert.True(sinceSent.Elapsed > retryInterval * 2, $"The retry timer had no turn yet: only {sinceSent.Elapsed} went by.");
        Assert.Equal(1, _gateway.All().Count(published => published.Topic.EndsWith("/cmd/add", StringComparison.Ordinal)));
        Assert.False(adding.IsCompleted);

        // Back in the room: now it goes out, under its original id.
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, last.CommandId, code: "joined");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_snapshot_without_a_view_reaches_the_app_as_null()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client, at: 0, value: 7);
        ConcurrentQueue<string> seen = Watch(room);
        Assert.Equal(7, room.View?.Value);

        // The room's GetSnapshot returned nothing this time, so the snapshot carries no "d".
        JsonObject you = new() { ["player"] = "alice", ["role"] = "owner", ["status"] = "online" };
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$snapshot",
            ["room"] = ScriptedGateway.Room,
            ["ri"] = "i1",
            ["se"] = "e2",
            ["at"] = 3,
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        });
        await Until(() => seen.Count == 2, "the snapshot without a view");
        Assert.Equal(["S7", "S-"], seen);
        Assert.Null(room.View);

        // A handler added now gets the same, and the stream goes on.
        ConcurrentQueue<string> late = Watch(room);
        await _gateway.Event(client.ClientId, seq: 4, value: 4, se: "e2");
        await Until(() => late.Count == 2, "the replayed snapshot and the next event");
        Assert.Equal(["S-", "E4#4"], late);
    }

    [Fact]
    public async Task C29_After_a_reconnect_rooms_are_joined_again_and_unanswered_commands_are_sent_again()
    {
        GrainWireClient client = await Connect();
        ConcurrentQueue<ConnectionState> states = new();
        client.StateChanged += states.Enqueue;
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true, Data = new { Role = "player" } });
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "created");
        Room<Counter> room = await joining.WaitAsync(s_patience);
        ConcurrentQueue<string> seen = Watch(room);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);

        // The room is joined again first: with the same join data, and without creating anything.
        Published rejoin = await _gateway.Next("sys/join");
        Assert.Equal($$$"""{"cmd":"{{{rejoin.CommandId}}}","create":false,"data":{"role":"player"}}""", rejoin.Body.GetRawText());
        Assert.NotEqual(join.CommandId, rejoin.CommandId);
        await Until(() => states.Count == 2, "both state changes");
        Assert.Equal([ConnectionState.Reconnecting, ConnectionState.Connected], states);
        Assert.False(adding.IsCompleted);

        // The server applied the command before the connection dropped; the fresh snapshot shows it.
        await _gateway.Snapshot(client.ClientId, at: 1, value: 1);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");

        // Then the command goes out again under its original id, so the room answers from its memory.
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.Body.GetRawText(), second.Body.GetRawText());
        await _gateway.Reply(client.ClientId, second.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));

        // The event the client missed is not replayed: its effect came with the snapshot.
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 2, value: 2);
        await Until(() => seen.Count == 3, "the next event");
        Assert.Equal(["S0", "S1", "E2#2"], seen);
    }

    [Fact]
    public async Task C30_After_a_reconnect_a_command_waits_for_a_room_that_could_not_be_joined_again_yet()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);

        // The join after the reconnect fails for a passing reason: the room is not joined, so the command stays back.
        Published failing = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, failing.CommandId, status: "error", code: "unavailable");

        // The room tries again, and takes its command with it.
        Published rejoin = await _gateway.Next("sys/join");
        Assert.Equal(1, _gateway.All().Count(published => published.Topic.EndsWith("/cmd/add", StringComparison.Ordinal)));
        Assert.False(adding.IsCompleted);
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
    }

    [Fact]
    public async Task C30_A_command_made_while_its_room_is_not_joined_again_yet_stays_back_until_it_is_or_its_time_is_up()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        await _gateway.Disconnect(client.ClientId);
        Published failing = await _gateway.Next("sys/join");

        // The room waits to join again. A command made now would only be answered with "not-joined".
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Task<int> impatient = room.RequestAsync<int>("add", new { Amount = 6 }, TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => impatient.WaitAsync(s_patience));
        await _gateway.Reply(client.ClientId, failing.CommandId, status: "error", code: "unavailable");
        Published rejoin = await _gateway.Next("sys/join");
        Assert.Equal(0, Sent("/cmd/add"));
        Assert.False(adding.IsCompleted);

        // Back in the room: the one whose time is not up goes out, once.
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        Published sent = await _gateway.Next("cmd/add");
        Assert.Equal(5, sent.Body.GetProperty("d").GetProperty("amount").GetInt32());
        await _gateway.Reply(client.ClientId, sent.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
        Assert.Equal(1, Sent("/cmd/add"));
    }

    [Fact]
    public async Task A_command_that_waited_for_its_room_fails_when_the_room_turns_out_to_be_gone_and_is_not_sent()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        await _gateway.Reply(client.ClientId, rejoin.CommandId, status: "error", code: "room-not-found");
        await Assert.ThrowsAsync<RoomClosedException>(() => adding.WaitAsync(s_patience));
        Assert.Equal(0, Sent("/cmd/add"));
    }

    [Fact]
    public async Task A_command_does_not_wait_for_the_other_rooms_of_the_client()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r2");
        await Until(() => Sent("counter/r2/sys/join") == 1, "the join of the other room");
        Published other = _gateway.All()[^1];
        JsonObject you = new() { ["player"] = "alice", ["role"] = "owner", ["status"] = "online" };
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$snapshot",
            ["room"] = "counter/r2",
            ["ri"] = "i1",
            ["se"] = "e1",
            ["at"] = 0,
            ["d"] = new JsonObject { ["value"] = 0 },
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        });
        await _gateway.Send(client.ClientId, new JsonObject { ["t"] = "$reply", ["room"] = "counter/r2", ["cmd"] = other.CommandId, ["status"] = "ok", ["code"] = "joined" });
        await joining.WaitAsync(s_patience);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published first = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);

        // The other room gets no answer to its join. This one is back, and its command goes out.
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        Published second = await _gateway.Next("cmd/add");
        Assert.Equal(first.CommandId, second.CommandId);
        await _gateway.Reply(client.ClientId, second.CommandId, d: "5");
        Assert.Equal(5, await adding.WaitAsync(s_patience));
        Assert.Equal(2, Sent("/cmd/add"));
    }

    /// <summary>The time of day of a device that a test puts to sleep: it goes on while the client's own clock stands still.</summary>
    private sealed class SleepingDevice : TimeProvider
    {
        private long _slept;

        public void Sleep(TimeSpan time) => Interlocked.Add(ref _slept, time.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _slept));
    }

    [Fact]
    public async Task C35_A_command_whose_time_ran_out_while_the_device_slept_is_not_sent_again()
    {
        SleepingDevice device = new();
        GrainWireClient client = await Connect(options => options.TimeOfDay = device);
        Room<Counter> room = await Join(client);

        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        Published sent = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, sent.CommandId, "error", "not-joined");
        await _gateway.Next("sys/join");

        // By the time the device wakes up, the room may have forgotten the command's id: sent again, it could run twice.
        // The ticker is held back, so that the moment of sending again is what finds the request overdue.
        lock (client.Gate)
        {
            device.Sleep(TimeSpan.FromMinutes(11));
            room.JoinedLocked(GrainWireClient.Now);
        }

        OutcomeUnknownException unknown = await Assert.ThrowsAsync<OutcomeUnknownException>(() => adding.WaitAsync(s_patience));
        Assert.Equal(sent.CommandId, unknown.CommandId);

        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Task.Delay(300);
        Assert.Equal(1, Sent("/cmd/add"));
    }

    [Fact]
    public async Task C35_A_command_whose_time_runs_out_while_there_is_no_connection_is_not_sent_again()
    {
        SleepingDevice device = new();
        GrainWireClient client = await Connect(options =>
        {
            options.TimeOfDay = device;
            options.ReconnectDelay = TimeSpan.FromSeconds(1);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(1);
        });
        Room<Counter> room = await Join(client);
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 5 });
        await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        await Until(() => client.State == ConnectionState.Reconnecting, "the client to notice the drop");
        device.Sleep(TimeSpan.FromMinutes(11));

        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => adding.WaitAsync(s_patience));
        await Task.Delay(300);
        Assert.Equal(1, Sent("/cmd/add"));
    }

    [Fact]
    public async Task C35_A_command_cannot_wait_until_the_server_has_forgotten_it()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        TimeSpan tooLong = TimeSpan.FromMinutes(5) + TimeSpan.FromMilliseconds(1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("timeout", () => room.RequestAsync("add", timeout: tooLong));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            nameof(GrainWireClientOptions.RequestTimeout), () => Connect(options => options.RequestTimeout = tooLong));
        Assert.Equal(0, Sent("/cmd/add"));

        Task longest = room.RequestAsync("add", timeout: TimeSpan.FromMinutes(5));
        Published sent = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, sent.CommandId);
        await longest.WaitAsync(s_patience);
    }

    [Fact]
    public async Task C41_A_request_that_was_sent_has_an_unknown_outcome_when_the_client_is_disposed()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        Task wasSent = room.RequestAsync("add");
        Published sent = await _gateway.Next("cmd/add");
        await _gateway.Disconnect(client.ClientId);
        await _gateway.Next("sys/join");
        Task heldBack = room.RequestAsync("add");

        await client.DisposeAsync();
        OutcomeUnknownException unknown = await Assert.ThrowsAsync<OutcomeUnknownException>(() => wasSent.WaitAsync(s_patience));
        Assert.Equal(sent.CommandId, unknown.CommandId);
        await Assert.ThrowsAsync<NotConnectedException>(() => heldBack.WaitAsync(s_patience));
        Assert.Equal(1, Sent("/cmd/add"));
    }

    [Fact]
    public async Task C36_A_leave_is_not_sent_again_once_the_room_is_joined_anew()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(200));
        Room<Counter> room = await Join(client);

        // The server let the player go, but its reply is lost. The app joins again at once.
        Task leaving = room.LeaveAsync();
        await _gateway.Next("sys/leave");
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");

        // The join ends the leave at once. By itself it would go on for 5 seconds.
        await leaving.WaitAsync(TimeSpan.FromSeconds(2));
        int leaves = Sent("/sys/leave");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "joined");
        Room<Counter> again = await joining.WaitAsync(s_patience);
        ConcurrentQueue<string> seen = Watch(again);

        // Another copy of the leave would take the new membership with it. None is sent, and the room goes on.
        await Task.Delay(700);
        Assert.Equal(leaves, Sent("/sys/leave"));
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await Until(() => seen.Count == 2, "the next event");
        Assert.Equal(["S0", "E1#1"], seen);
    }

    [Fact]
    public async Task C36_The_leave_that_cleans_up_after_a_join_of_unknown_outcome_is_not_sent_again_either()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.RequestTimeout = TimeSpan.FromMilliseconds(500);
            options.RetryInterval = TimeSpan.FromMilliseconds(400);
        });
        Task<Room<Counter>> lost = client.JoinAsync<Counter>("counter", "r1");
        await _gateway.Next("sys/join");
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => lost.WaitAsync(s_patience));
        await _gateway.Next("sys/leave");

        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        int leaves = Sent("/sys/leave");
        await Until(() => _gateway.All()[^1].Topic.EndsWith("/sys/join", StringComparison.Ordinal), "the new join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, _gateway.All()[^1].CommandId, code: "joined");
        await joining.WaitAsync(s_patience);
        await Task.Delay(1_000);
        Assert.Equal(leaves, Sent("/sys/leave"));
    }

    [Fact]
    public async Task C37_A_command_without_a_reply_fails_the_moment_the_client_is_connected_again_and_works_once_the_room_is()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<Exception?> tried = new();
        client.StateChanged += state =>
        {
            if (state == ConnectionState.Connected)
            {
                tried.Enqueue(Record.Exception(() => room.Send("add")));
            }
        };
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        await Until(() => !tried.IsEmpty, "the handler of the state change");
        Assert.IsType<NotConnectedException>(Assert.Single(tried));
        Assert.Equal(0, Sent("/cmd/add"));

        // The snapshot of the join comes before its reply: a handler that is given it can send.
        room.OnSnapshot((view, _) =>
        {
            if (view!.Value == 1)
            {
                room.Send("add");
            }
        });
        await _gateway.Snapshot(client.ClientId, at: 1, value: 1);
        Assert.True((await _gateway.Next("cmd/add")).Body.GetProperty("noreply").GetBoolean());
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        room.Send("add");
        await _gateway.Next("cmd/add");
    }

    [Fact]
    public async Task C37_A_command_without_a_reply_fails_while_the_room_could_not_be_joined_again_yet()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        await _gateway.Disconnect(client.ClientId);
        Published failing = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, failing.CommandId, status: "error", code: "unavailable");
        Published rejoin = await _gateway.Next("sys/join");
        Assert.Equal(ConnectionState.Connected, client.State);
        Assert.Throws<NotConnectedException>(() => room.Send("add"));

        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Snapshot(client.ClientId, at: 1, value: 1);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(() => seen.Contains("S1"), "the snapshot of the join");
        room.Send("add");
        await _gateway.Next("cmd/add");
        Assert.Equal(1, Sent("/cmd/add"));
    }

    [Fact]
    public async Task A_room_that_cannot_be_reached_after_a_reconnect_is_joined_again_without_another_reconnect()
    {
        GrainWireClient client = await Connect();
        ConcurrentQueue<ConnectionState> states = new();
        client.StateChanged += states.Enqueue;
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Disconnect(client.ClientId);

        // The room's silo is still recovering: the gateway cannot reach the room yet.
        Published first = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, first.CommandId, status: "error", code: "unavailable");
        Published second = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, second.CommandId, status: "error", code: "unavailable");

        // The connection stayed up all the while; the room has to come back on its own. Each attempt is a new request.
        Published third = await _gateway.Next("sys/join");
        Assert.Equal(3, new[] { first.CommandId, second.CommandId, third.CommandId }.Distinct().Count());
        await Until(() => states.Count == 2, "both state changes");
        Assert.Equal([ConnectionState.Reconnecting, ConnectionState.Connected], states);
        Assert.False(room.IsClosed);

        // Attached again: the room follows its stream from the fresh snapshot, and the joins stop.
        await _gateway.Snapshot(client.ClientId, at: 4, value: 4);
        await _gateway.Reply(client.ClientId, third.CommandId, code: "joined");
        await _gateway.Event(client.ClientId, seq: 5, value: 5);
        await Until(() => seen.Count == 3, "the snapshot and the next event");
        Assert.Equal(["S0", "S4", "E5#5"], seen);
        await Task.Delay(600);
        Assert.Equal(4, Joins());
    }

    [Fact]
    public async Task A_room_that_stays_unreachable_is_asked_for_less_and_less_often()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.ReconnectDelay = TimeSpan.FromMilliseconds(100);
            options.MaxReconnectDelay = TimeSpan.FromMilliseconds(800);
        });
        await Join(client);
        await _gateway.Disconnect(client.ClientId);

        // Waits of about 0.1 s, 0.2 s, 0.4 s and then 0.8 s (each with up to 25% jitter) between the attempts.
        Stopwatch clock = Stopwatch.StartNew();
        List<TimeSpan> attempts = [];
        for (int i = 0; i < 5; i++)
        {
            Published join = await _gateway.Next("sys/join");
            attempts.Add(clock.Elapsed);
            await _gateway.Reply(client.ClientId, join.CommandId, status: "error", code: "unavailable");
        }

        Assert.True(attempts[4] - attempts[3] > TimeSpan.FromMilliseconds(400), $"The last wait was {attempts[4] - attempts[3]}.");
        Assert.True(attempts[4] - attempts[3] > attempts[1] - attempts[0], "The waits did not grow.");
    }

    [Fact]
    public async Task A_rejoin_that_gets_no_reply_at_all_is_tried_again()
    {
        GrainWireClient client = await Connect(options => options.RequestTimeout = TimeSpan.FromSeconds(1));
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);
        await _gateway.Disconnect(client.ClientId);

        // The first attempt is never answered. Once it has timed out, the room is joined with a new request.
        Published first = await _gateway.Next("sys/join");
        Published second = await _gateway.Next("sys/join");
        Assert.NotEqual(first.CommandId, second.CommandId);
        await _gateway.Snapshot(client.ClientId, at: 2, value: 2);
        await _gateway.Reply(client.ClientId, second.CommandId, code: "joined");
        await Until(() => seen.Count == 2, "the fresh snapshot");
        Assert.Equal(["S0", "S2"], seen);
    }

    [Fact]
    public async Task A_room_that_is_gone_after_a_reconnect_is_closed_and_not_joined_again()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        ConcurrentQueue<ClosedInfo> closed = new();
        room.OnClosed(closed.Enqueue);
        await _gateway.Disconnect(client.ClientId);

        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, rejoin.CommandId, status: "error", code: "room-not-found");
        await Until(() => closed.Count == 1, "the closure");
        Assert.Equal(RoomClosedReason.Lost, room.ClosedReason);
        await Task.Delay(600);
        Assert.Equal(2, Joins());
    }

    [Fact]
    public async Task Requests_fail_at_once_while_there_is_no_connection_and_when_the_client_is_disposed()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.ReconnectDelay = TimeSpan.FromSeconds(30);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(30);
        });
        Room<Counter> room = await Join(client);
        Task<int> inFlight = room.RequestAsync<int>("add");
        await _gateway.Next("cmd/add");

        await _gateway.Disconnect(client.ClientId);
        await Until(() => client.State == ConnectionState.Reconnecting, "the client to notice the drop");
        await Assert.ThrowsAsync<NotConnectedException>(() => room.RequestAsync("add"));
        Assert.Throws<NotConnectedException>(() => room.Send("add"));
        await Assert.ThrowsAsync<NotConnectedException>(() => room.SyncAsync());
        await Assert.ThrowsAsync<NotConnectedException>(() => client.JoinAsync("counter", "other"));
        Assert.False(inFlight.IsCompleted, "A request that was sent keeps waiting for the connection to come back.");

        await client.DisposeAsync();
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => inFlight.WaitAsync(s_patience));
        Assert.Equal(ConnectionState.Disconnected, client.State);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task C31_A_join_whose_outcome_is_unknown_tells_the_server_to_stop_sending()
    {
        GrainWireClient client = await Connect(options => options.RequestTimeout = TimeSpan.FromMilliseconds(500));

        // Nothing comes back at all. The gateway may have this connection in the room all the same.
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Task<Room<Counter>> same = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => joining.WaitAsync(s_patience));
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => same.WaitAsync(s_patience));
        Published leave = await _gateway.Next("sys/leave");
        Assert.Equal($$$"""{"cmd":"{{{leave.CommandId}}}"}""", leave.Body.GetRawText());

        // Accepted by the server and the snapshot arrives, but the reply is lost.
        Task<Room<Counter>> second = client.JoinAsync<Counter>("counter", "r1");
        Published secondJoin = await _gateway.Next("sys/join");
        Assert.NotEqual(join.CommandId, secondJoin.CommandId);
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => second.WaitAsync(s_patience));
        await _gateway.Next("sys/leave");

        // Accepted by the server, but the snapshot never comes.
        Task<Room<Counter>> third = client.JoinAsync<Counter>("counter", "r1");
        Published thirdJoin = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, thirdJoin.CommandId, code: "joined");
        await Assert.ThrowsAsync<OutcomeUnknownException>(() => third.WaitAsync(s_patience));
        await _gateway.Next("sys/leave");

        // The client stays connected and holds no room: the next join starts from nothing.
        Assert.Equal(ConnectionState.Connected, client.State);
        Room<Counter> room = await Join(client, at: 3, value: 3);
        Assert.Equal(3, room.View!.Value);
    }

    [Fact]
    public async Task A_join_the_server_refused_sends_no_leave()
    {
        GrainWireClient client = await Connect();
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1");
        Published join = await _gateway.Next("sys/join");
        await _gateway.Reply(client.ClientId, join.CommandId, status: "rejected", code: "room-full");
        await Assert.ThrowsAsync<RejectedException>(() => joining.WaitAsync(s_patience));
        await Task.Delay(300);
        Assert.DoesNotContain(_gateway.All(), published => published.Topic.EndsWith("/sys/leave", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_a_request_stops_the_wait_and_the_resending()
    {
        GrainWireClient client = await Connect(options => options.RetryInterval = TimeSpan.FromMilliseconds(100));
        Room<Counter> room = await Join(client);
        using CancellationTokenSource cancel = new();
        Task<int> adding = room.RequestAsync<int>("add", cancellationToken: cancel.Token);
        await _gateway.Next("cmd/add");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adding);

        // One that was sent just before may still be on its way. The connection keeps the order, so it arrives before this.
        room.Send("typing");
        await _gateway.Next("cmd/typing");
        int sent = _gateway.All().Count;
        await Task.Delay(350);
        Assert.Equal(sent, _gateway.All().Count);
    }

    [Fact]
    public async Task Calls_that_wait_for_a_blocked_handler_are_limited_and_the_room_carries_on_from_a_snapshot()
    {
        GrainWireClient client = await Connect(options => options.MaxPendingHandlerCalls = 10);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = new();
        using ManualResetEventSlim release = new();
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}"));
        room.OnSnapshot((view, _) =>
        {
            seen.Enqueue("S" + view!.Value);
            release.Wait(s_patience);
        });
        await Until(() => seen.Count == 1, "the handler that does not return");

        // Fifty events arrive while that handler holds up every call after it. The client keeps reading its
        // connection all the while: a request sent after the events is answered.
        for (int seq = 1; seq <= 50; seq++)
        {
            await _gateway.Event(client.ClientId, seq, value: seq);
        }

        Task<int> probing = room.RequestAsync<int>("add", new { Amount = 0 });
        Published probe = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, probe.CommandId, d: "50");
        Assert.Equal(50, await probing.WaitAsync(s_patience));

        // Ten calls wait, not fifty. The room asks the server for nothing as long as the app has not caught up.
        Assert.Equal(10, client.Callbacks.Count);
        await Task.Delay(400);
        Assert.DoesNotContain(_gateway.All(), published => published.Topic.EndsWith("/sys/sync", StringComparison.Ordinal));

        // The handler returns and the app works off what waited. Then the room asks for the state as it is now.
        release.Set();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(-1, sync.Body.GetProperty("seq").GetInt64());
        await _gateway.Snapshot(client.ClientId, at: 50, value: 50);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await _gateway.Event(client.ClientId, seq: 51, value: 51);
        await Until(() => seen.Count == 13, "the snapshot and the event after it");

        // What the app saw is what it sees after a reconnect: events, a snapshot that stands for the ones it missed,
        // and the events after it.
        Assert.Equal(["S0", .. Enumerable.Range(1, 10).Select(seq => $"E{seq}#{seq}"), "S50", "E51#51"], seen);
    }

    [Fact]
    public async Task Calls_that_wait_for_a_blocked_handler_are_limited_by_the_size_of_their_messages_too()
    {
        GrainWireClient client = await Connect(options => options.MaxIncomingMessageBytes = 4_096);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = new();
        using ManualResetEventSlim release = new();
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}"));

        // A message counts once, however many handlers it is for.
        room.On<Counter>("changed", _ => { });
        room.OnAny((_, _, _) => { });
        room.OnSnapshot((view, _) =>
        {
            seen.Enqueue("S" + view!.Value);
            release.Wait(s_patience);
        });
        await Until(() => seen.Count == 1, "the handler that does not return");

        // 16 times 4,096 bytes may wait: 16 of these events, and not 17.
        for (int seq = 1; seq <= 30; seq++)
        {
            await SizedEvent(client, seq, bytes: 4_000);
        }

        await AnswerARequest(client, room);
        Assert.Equal(16 * 3, client.Callbacks.Count);

        release.Set();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(-1, sync.Body.GetProperty("seq").GetInt64());
        await _gateway.Snapshot(client.ClientId, at: 30, value: 30);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await Until(() => seen.Count == 18, "the snapshot");

        // What was called makes room again.
        for (int seq = 31; seq <= 60; seq++)
        {
            int expected = seq - 12;
            await SizedEvent(client, seq, bytes: 4_000);
            await Until(() => seen.Count == expected, "event " + seq);
        }

        Assert.Equal(
            ["S0", .. Enumerable.Range(1, 16).Select(seq => $"E{seq}#{seq}"), "S30", .. Enumerable.Range(31, 30).Select(seq => $"E{seq}#{seq}")],
            seen);
    }

    [Fact]
    public async Task Events_that_wait_for_a_missing_one_are_limited_by_their_size_too()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.MaxIncomingMessageBytes = 4_096;
            options.GapWait = TimeSpan.FromSeconds(1);
        });
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        // 16 times 4,096 bytes may wait: 16 of these events. The first is pushed out by the 17th.
        for (int seq = 2; seq <= 18; seq++)
        {
            await SizedEvent(client, seq, bytes: 4_000);
        }

        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(1, sync.Body.GetProperty("seq").GetInt64());
        await _gateway.Snapshot(client.ClientId, at: 2, value: 2);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await Until(() => seen.Count == 19, "the events behind the snapshot");
        Assert.Equal(["S0", "E1#1", "S2", .. Enumerable.Range(3, 16).Select(seq => $"E{seq}#{seq}")], seen);
    }

    [Fact]
    public async Task C43_No_more_members_are_kept_than_a_snapshot_could_list()
    {
        GrainWireClient client = await Connect(options => options.MaxIncomingMessageBytes = 4_096);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> told = new();
        room.OnPresence(change => told.Enqueue(change.Player[..3]));
        int seq = 0;

        // Each takes 128 bytes at least, so 31 of them fill a message beside Alice.
        for (int number = 0; number < 40; number++)
        {
            await Present(number);
        }

        await Until(() => told.Count == 40, "every presence event");
        Assert.Equal(Enumerable.Range(0, 40).Select(number => $"p{number:00}"), told);
        Assert.Equal(["ali", .. Enumerable.Range(0, 31).Select(number => $"p{number:00}")], Names());

        // One that is there changes, one leaves, and another one takes the place.
        await Present(5, "reconnecting");
        await Present(0, "left");
        await Present(50);
        await Present(51);
        await Until(() => told.Count == 44, "the changes");
        Assert.Equal(32, room.Members.Count);
        Assert.Equal(["p05", "p50"], Names().TakeLast(2));

        // A snapshot counts anew.
        await _gateway.Snapshot(client.ClientId, at: 50, value: 0);
        seq = 50;
        await Present(1);
        await Until(() => told.Count == 45, "the event after the snapshot");
        Assert.Equal(["ali", "p01"], Names());

        Task Present(int number, string status = "online") => _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$presence",
            ["room"] = ScriptedGateway.Room,
            ["ri"] = "i1",
            ["se"] = "e1",
            ["seq"] = ++seq,
            ["d"] = new JsonObject { ["player"] = $"p{number:00}{new string('x', 97)}", ["status"] = status, ["role"] = "abcdefgh" },
        });

        IEnumerable<string> Names() => room.Members.Select(member => member.Player[..3]);
    }

    /// <summary>An event whose message has this many bytes, with something in it that the client ignores.</summary>
    private Task SizedEvent(GrainWireClient client, int seq, int bytes)
    {
        JsonObject message = new()
        {
            ["t"] = "changed",
            ["room"] = ScriptedGateway.Room,
            ["ri"] = "i1",
            ["se"] = "e1",
            ["seq"] = seq,
            ["d"] = new JsonObject { ["value"] = seq },
            ["pad"] = "",
        };
        message["pad"] = new string('x', bytes - message.ToJsonString().Length);
        return _gateway.Send(client.ClientId, message);
    }

    /// <summary>Returns once the client has read everything that was sent to it before.</summary>
    private async Task AnswerARequest(GrainWireClient client, Room<Counter> room)
    {
        Task<int> probing = room.RequestAsync<int>("add", new { Amount = 0 });
        Published probe = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, probe.CommandId, d: "50");
        Assert.Equal(50, await probing.WaitAsync(s_patience));
    }

    [Fact]
    public async Task A_handler_that_stays_slower_than_the_room_gets_snapshots_and_not_an_ever_longer_queue()
    {
        const int Limit = 5;
        const int Total = 100;
        GrainWireClient client = await Connect(options => options.MaxPendingHandlerCalls = Limit);
        Room<Counter> room = await Join(client);
        ConcurrentQueue<(bool Snapshot, long Position)> seen = new();
        ConcurrentQueue<int> waiting = new();
        room.OnSnapshot((view, _) => seen.Enqueue((true, view!.Value)));
        room.On<Counter>("changed", (_, meta) =>
        {
            waiting.Enqueue(client.Callbacks.Count);
            seen.Enqueue((false, meta.Seq));
            Thread.Sleep(30);
        });

        // The "server": it answers every sync with a snapshot of where the room is, and then "resynced".
        int answered = 0;
        async Task AnswerSyncs(int position)
        {
            List<Published> syncs = [.. _gateway.All().Where(published => published.Topic.EndsWith("/sys/sync", StringComparison.Ordinal))];
            for (; answered < syncs.Count; answered++)
            {
                await _gateway.Snapshot(client.ClientId, at: position, value: position);
                await _gateway.Reply(client.ClientId, syncs[answered].CommandId, code: "resynced");
            }
        }

        // The room produces events about three times as fast as the handler takes them, for more than a second.
        for (int seq = 1; seq <= Total; seq++)
        {
            await _gateway.Event(client.ClientId, seq, value: seq);
            waiting.Enqueue(client.Callbacks.Count);
            await AnswerSyncs(seq);
            await Task.Delay(10);
        }

        // Then the room goes quiet, and the app ends up where the room is.
        DateTime deadline = DateTime.UtcNow + s_patience;
        while (seen.LastOrDefault().Position != Total)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The app did not catch up. It saw: {string.Join(" ", seen)}");
            await AnswerSyncs(Total);
            await Task.Delay(20);
        }

        // The calls that waited never were more than the limit, however far the handler was behind.
        Assert.InRange(waiting.Max(), 1, Limit);

        // The app missed events, and was told so with a snapshot each time: an event always follows the event or the
        // snapshot right before it.
        (bool Snapshot, long Position)[] all = [.. seen];
        Assert.True(all[0].Snapshot);
        Assert.Contains(all.Skip(1), item => item.Snapshot);
        Assert.InRange(all.Count(item => !item.Snapshot), 1, Total - 1);
        for (int i = 1; i < all.Length; i++)
        {
            if (all[i].Snapshot)
            {
                Assert.True(all[i].Position >= all[i - 1].Position, $"A snapshot moved the app backwards at {i}: {string.Join(" ", all)}");
            }
            else
            {
                Assert.True(all[i].Position == all[i - 1].Position + 1, $"An event did not follow what came before it at {i}: {string.Join(" ", all)}");
            }
        }
    }

    [Fact]
    public async Task A_failing_handler_does_not_stop_the_others_or_the_stream()
    {
        ConcurrentQueue<Exception> errors = new();
        GrainWireClient client = await Connect(options => options.OnHandlerError = errors.Enqueue);
        Room<Counter> room = await Join(client);
        room.On<Counter>("changed", _ => throw new InvalidOperationException("boom"));
        ConcurrentQueue<string> seen = Watch(room);
        using IDisposable removed = room.On<Counter>("changed", data => seen.Enqueue("removed" + data.Value));
        removed.Dispose();

        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 2, value: 2);
        await Until(() => seen.Count == 3, "both events");
        Assert.Equal(["S0", "E1#1", "E2#2"], seen);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, error => Assert.Equal("boom", error.Message));
    }

    [Fact]
    public void The_new_options_default_to_what_the_client_did_before_them()
    {
        GrainWireClientOptions options = new() { Url = new Uri("ws://127.0.0.1:1/mqtt") };

        Assert.Equal(TimeSpan.FromSeconds(15), options.KeepAlive);
        Assert.Equal(QosLevel.AtLeastOnce, options.CommandQoS);
        Assert.Equal(QosLevel.AtMostOnce, options.InboxQoS);
        Assert.Equal(1_048_576, options.MaxIncomingMessageBytes);
        Assert.Null(options.ConfigureWebSocket);
        Assert.Equal(WireFormat.Json, options.Format);

        // The levels carry MQTT's own numbers.
        Assert.Equal([0, 1, 2], new[] { (int)QosLevel.AtMostOnce, (int)QosLevel.AtLeastOnce, (int)QosLevel.ExactlyOnce });
    }

    [Fact]
    public async Task By_default_requests_are_published_at_QoS_1_and_the_inbox_is_subscribed_at_QoS_0()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await Join(client);
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published command = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, command.CommandId, d: "1");
        Assert.Equal(1, await adding.WaitAsync(s_patience));

        Assert.All(_gateway.All(), published => Assert.Equal(1, published.QoS));
        Assert.Equal([new Subscribed($"clients/{client.ClientId}/inbox", 0)], _gateway.Subscriptions());
    }

    [Fact]
    public async Task With_QoS_2_for_commands_and_the_inbox_the_client_works_as_it_does_at_the_defaults()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.CommandQoS = QosLevel.ExactlyOnce;
            options.InboxQoS = QosLevel.ExactlyOnce;
        });
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        // The scripted server delivers at the level the subscription was granted, so these arrive at QoS 2.
        await _gateway.Event(client.ClientId, seq: 1, value: 1);
        await _gateway.Event(client.ClientId, seq: 2, value: 2);
        Task<int> adding = room.RequestAsync<int>("add", new { Amount = 1 });
        Published command = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, command.CommandId, d: "3");

        Assert.Equal(3, await adding.WaitAsync(s_patience));
        await Until(() => seen.Count == 3, "the snapshot and both events");
        Assert.Equal(["S0", "E1#1", "E2#2"], seen);
        Assert.All(_gateway.All(), published => Assert.Equal(2, published.QoS));
        Assert.Equal([new Subscribed($"clients/{client.ClientId}/inbox", 2)], _gateway.Subscriptions());
    }

    [Fact]
    public async Task The_web_socket_of_every_connection_attempt_can_be_configured()
    {
        int configured = 0;
        GrainWireClient client = await Connect(options => options.ConfigureWebSocket = webSocket =>
        {
            webSocket.SetRequestHeader("X-Test", "1");
            Interlocked.Increment(ref configured);
        });
        Assert.Equal(1, Volatile.Read(ref configured));

        await _gateway.Disconnect(client.ClientId);
        await Until(() => Volatile.Read(ref configured) >= 2 && client.State == ConnectionState.Connected, "the reconnect");
    }

    [Fact]
    public async Task C42_A_message_larger_than_the_client_accepts_ends_the_connection_and_the_client_reconnects()
    {
        ConcurrentQueue<ConnectionState> states = new();
        GrainWireClient client = await Connect(options => options.MaxIncomingMessageBytes = 4_096);
        client.StateChanged += states.Enqueue;
        Room<Counter> room = await Join(client);
        ConcurrentQueue<string> seen = Watch(room);

        // The server was told the limit and does not send what is over it: it ends the connection instead.
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "changed",
            ["room"] = ScriptedGateway.Room,
            ["ri"] = "i1",
            ["se"] = "e1",
            ["seq"] = 1,
            ["d"] = new JsonObject { ["value"] = 1, ["padding"] = new string('x', 8_192) },
        });

        // After the reconnect the room is joined again, as after any other loss.
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 1, value: 1);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(() => seen.Contains("S1"), "the snapshot after the reconnect");
        Assert.Contains(ConnectionState.Reconnecting, states);
        Assert.Equal(ConnectionState.Connected, client.State);
    }

    /// <summary>A snapshot of the scripted room that is larger than a client with a 4,096-byte limit accepts.</summary>
    private Task SnapshotTooLarge(GrainWireClient client)
    {
        JsonObject you = new() { ["player"] = "alice", ["role"] = "owner", ["status"] = "online" };
        return _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$snapshot",
            ["room"] = ScriptedGateway.Room,
            ["ri"] = "i1",
            ["se"] = "e1",
            ["at"] = 0,
            ["d"] = new JsonObject { ["value"] = 0, ["padding"] = new string('x', 8_192) },
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        });
    }

    /// <summary>Replaces the scripted gateway with one on the same port that accepts nothing above MQTT QoS 1.</summary>
    private async Task ReplaceTheGatewayByOneThatStopsAtQoS1()
    {
        int port = _gateway.Port;
        await _gateway.DisposeAsync();
        _gateway = await ScriptedGateway.StartAsync(port, maxQoS: 1);
    }

    [Fact]
    public async Task C28_A_connection_that_ends_soon_after_it_was_made_does_not_start_the_reconnect_back_off_again()
    {
        GrainWireClient client = await Connect(options =>
        {
            options.MaxIncomingMessageBytes = 4_096;
            options.ReconnectDelay = TimeSpan.FromMilliseconds(100);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(2);

            // A join that was on its way when the connection ended goes out again with the retry timer.
            options.RetryInterval = TimeSpan.FromMilliseconds(50);
        });
        await Join(client);

        // The room's snapshot has outgrown what the client accepts. The handshake and the inbox subscription succeed
        // every time, and then the snapshot that answers the join ends the connection again.
        await SnapshotTooLarge(client);
        List<Published> rejoins = [];
        for (int i = 0; i < 4; i++)
        {
            rejoins.Add(await _gateway.Next("sys/join", timeoutMs: 10_000));
            await SnapshotTooLarge(client);
        }

        // The waits before the four reconnects are 100, 200, 400 and 800 ms, each at least three quarters of that. So
        // the last three take 1,050 ms or more together; started again at 100 ms each time, they take about half of
        // that. Timers may fire a little early, hence the margin.
        TimeSpan lastThree = Stopwatch.GetElapsedTime(rejoins[0].At, rejoins[3].At);
        Assert.True(lastThree >= TimeSpan.FromMilliseconds(1_000), $"The last three reconnects came within {lastThree.TotalMilliseconds:F0} ms.");
    }

    [Theory]
    [InlineData]
    [InlineData("1")]
    [InlineData("1", "1")]
    public async Task C25_A_server_that_speaks_version_1_or_names_no_version_is_connected_to(params string[] versions)
    {
        _gateway.ProtocolVersions = versions;
        GrainWireClient client = await Connect();
        await Join(client);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("1", "2")]
    [InlineData("2", "1")]
    public async Task C26_A_first_connection_to_a_server_of_another_protocol_version_fails_and_names_both(params string[] versions)
    {
        _gateway.ProtocolVersions = versions;
        ConnectException exception = await Assert.ThrowsAsync<ConnectException>(() => Connect().WaitAsync(s_patience));

        Assert.Equal("The server speaks version 2 of the GrainWire protocol, and this client speaks version 1.", exception.Message);
        Assert.Null(exception.ReasonCode);
        Assert.Empty(_gateway.Subscriptions());
    }

    [Fact]
    public async Task C27_A_client_that_meets_another_protocol_version_after_a_reconnect_keeps_trying_until_a_server_speaks_its_own()
    {
        GrainWireClient client = await Connect();
        await Join(client);

        // Servers are being updated: the next few connections reach one that speaks version 2 only.
        _gateway.ProtocolVersions = ["2"];
        int connections = _gateway.Queries().Count;
        await _gateway.Disconnect(client.ClientId);
        await Until(() => _gateway.Queries().Count >= connections + 3, "three more attempts");
        Assert.Equal(ConnectionState.Reconnecting, client.State);
        Assert.Single(_gateway.Subscriptions());
        Assert.Equal(1, Joins());

        _gateway.ProtocolVersions = ["1"];
        await _gateway.Next("sys/join");
        Assert.Equal(ConnectionState.Connected, client.State);
    }

    [Fact]
    public async Task C28_The_reconnect_back_off_starts_again_once_a_connection_has_lasted_as_long_as_the_longest_wait()
    {
        ConcurrentQueue<ConnectionState> states = new();
        GrainWireClient client = await Connect(options =>
        {
            options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(1);
        });
        client.StateChanged += states.Enqueue;

        await _gateway.Disconnect(client.ClientId);
        await Until(() => states.Count == 2, "the first reconnect");
        Assert.Equal(TimeSpan.FromMilliseconds(100), client.NextReconnectDelay);

        // This connection lasts longer than MaxReconnectDelay, so it counts as stable: its loss is a first loss again.
        await Task.Delay(TimeSpan.FromMilliseconds(1_200));
        await _gateway.Disconnect(client.ClientId);
        await Until(() => states.Count == 4, "the second reconnect");
        Assert.Equal([ConnectionState.Reconnecting, ConnectionState.Connected, ConnectionState.Reconnecting, ConnectionState.Connected], states);
        Assert.Equal(TimeSpan.FromMilliseconds(100), client.NextReconnectDelay);
    }

    [Fact]
    public async Task A_token_expiry_that_the_ticker_notices_first_still_reconnects_after_the_first_delay()
    {
        int tokens = 0;
        TaskCompletionSource askedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainWireClient client = await Connect(options =>
        {
            options.ReconnectDelay = TimeSpan.FromMilliseconds(50);
            options.MaxReconnectDelay = TimeSpan.FromSeconds(8);
            options.AccessTokenProvider = _ =>
            {
                if (Interlocked.Increment(ref tokens) == 2)
                {
                    askedAgain.TrySetResult();
                }

                return ValueTask.FromResult<string?>("token");
            };
        });

        // Earlier connections that ended soon have grown the back-off.
        client.NextReconnectDelay = TimeSpan.FromSeconds(4);

        // MqttWire says the connection is gone before it reports why. Its report is held until the ticker has found
        // the connection gone and the reconnect loop is waiting on the grown delay (it has doubled it for next time).
        bool tickerFirst = false;
        client.BeforeConnectionLost = () =>
        {
            client.BeforeConnectionLost = null;
            tickerFirst = SpinWait.SpinUntil(() => client.NextReconnectDelay == TimeSpan.FromSeconds(8), s_patience);
        };
        await _gateway.Disconnect(client.ClientId, MqttReasonCode.MaximumConnectTime);

        // The grown delay would be at least 3 s; started again, the wait is at most 62.5 ms after the 100 ms tick.
        await askedAgain.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(tickerFirst);
        await Until(() => client.State == ConnectionState.Connected, "the reconnect");
        Assert.Equal(TimeSpan.FromMilliseconds(100), client.NextReconnectDelay);
    }

    [Fact]
    public async Task A_request_the_server_does_not_take_at_its_QoS_fails_at_once_and_nothing_is_sent()
    {
        await ReplaceTheGatewayByOneThatStopsAtQoS1();
        GrainWireClient client = await Connect(options =>
        {
            options.CommandQoS = QosLevel.ExactlyOnce;

            // Only a failure that does not wait for a reply can arrive within this test's patience.
            options.RequestTimeout = TimeSpan.FromMinutes(5);
        });

        NotSentException notSent = await Assert.ThrowsAsync<NotSentException>(
            () => client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true }).WaitAsync(s_patience));

        Assert.Contains("QoS 2", notSent.Message, StringComparison.Ordinal);
        Assert.Empty(_gateway.All());
        Assert.Equal(ConnectionState.Connected, client.State);
    }

    [Fact]
    public async Task Commands_the_server_no_longer_takes_at_their_QoS_fail_at_once_after_a_reconnect()
    {
        ConcurrentQueue<ConnectionState> states = new();
        GrainWireClient client = await Connect(options =>
        {
            options.CommandQoS = QosLevel.ExactlyOnce;
            options.RequestTimeout = TimeSpan.FromMinutes(5);
        });
        client.StateChanged += states.Enqueue;
        Room<Counter> room = await Join(client);

        await ReplaceTheGatewayByOneThatStopsAtQoS1();
        await Until(() => states.Contains(ConnectionState.Connected), "the reconnect");

        Assert.Throws<NotSentException>(() => room.Send("add", new { Amount = 1 }));
        await Assert.ThrowsAsync<NotSentException>(() => room.RequestAsync<int>("add", new { Amount = 1 }).WaitAsync(s_patience));
        Assert.Empty(_gateway.All());
    }

    [Fact]
    public async Task A_room_is_not_joined_again_and_again_on_a_connection_that_will_never_take_the_join()
    {
        ConcurrentQueue<ConnectionState> states = new();
        GrainWireClient client = await Connect(options =>
        {
            options.CommandQoS = QosLevel.ExactlyOnce;
            options.RequestTimeout = TimeSpan.FromMinutes(5);
        });
        client.StateChanged += states.Enqueue;
        Room<Counter> room = await Join(client);

        // The next gateway takes nothing above QoS 1, so the join after the reconnect is not sent. The client is
        // told of the new state only after it has tried to join its rooms again.
        await ReplaceTheGatewayByOneThatStopsAtQoS1();
        await Until(() => states.Contains(ConnectionState.Connected), "the reconnect");

        // Another try on this connection could not succeed either, and each one would make a new request only to
        // fail it: none is scheduled. The room still waits to be joined again.
        lock (client.Gate)
        {
            Assert.False(room.RejoinIsScheduledLocked);
            Assert.True(room.NeedsRejoinLocked);
        }

        // The next connection's server may take the join, and this one does: the room is joined again there.
        int port = _gateway.Port;
        await _gateway.DisposeAsync();
        _gateway = await ScriptedGateway.StartAsync(port);
        Published rejoin = await _gateway.Next("sys/join");
        await _gateway.Snapshot(client.ClientId, at: 0, value: 0);
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await Until(
            () =>
            {
                lock (client.Gate)
                {
                    return room.IsAttachedLocked;
                }
            },
            "the room to be joined again");
    }

    [Fact]
    public async Task A_request_that_may_have_arrived_before_the_server_stopped_taking_it_still_ends_as_outcome_unknown()
    {
        ConcurrentQueue<ConnectionState> states = new();
        GrainWireClient client = await Connect(options =>
        {
            options.CommandQoS = QosLevel.ExactlyOnce;
            options.RetryInterval = TimeSpan.FromMilliseconds(100);
            options.RequestTimeout = TimeSpan.FromSeconds(3);
        });
        client.StateChanged += states.Enqueue;

        // The first gateway has the join, and never answers it.
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true });
        await _gateway.Next("sys/join");

        // The next gateway refuses every re-send of it before anything is sent. That says nothing about the first
        // attempt, so the client may not claim that the join was not sent.
        await ReplaceTheGatewayByOneThatStopsAtQoS1();
        await Until(() => states.Contains(ConnectionState.Connected), "the reconnect");

        await Assert.ThrowsAsync<OutcomeUnknownException>(() => joining.WaitAsync(s_patience));
        Assert.Empty(_gateway.All());
    }

    [Fact]
    public async Task Options_are_checked_before_connecting()
    {
        static GrainWireClientOptions Valid() => new() { Url = new Uri("ws://127.0.0.1:1/mqtt") };

        GrainWireClientOptions shortId = Valid();
        shortId.ClientId = "short";
        await Assert.ThrowsAsync<ArgumentException>(() => GrainWireClient.ConnectAsync(shortId));

        GrainWireClientOptions http = Valid();
        http.Url = new Uri("http://127.0.0.1:1/mqtt");
        await Assert.ThrowsAsync<ArgumentException>(() => GrainWireClient.ConnectAsync(http));

        GrainWireClientOptions noHandlerCalls = Valid();
        noHandlerCalls.MaxPendingHandlerCalls = 0;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(noHandlerCalls));

        GrainWireClientOptions noTimeout = Valid();
        noTimeout.RequestTimeout = TimeSpan.Zero;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(noTimeout));

        foreach (TimeSpan keepAlive in new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(999), TimeSpan.FromSeconds(65_536) })
        {
            GrainWireClientOptions badKeepAlive = Valid();
            badKeepAlive.KeepAlive = keepAlive;
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(badKeepAlive));
        }

        GrainWireClientOptions badFormat = Valid();
        badFormat.Format = (WireFormat)2;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(badFormat));

        // A command needs an acknowledgement, so it cannot be published at QoS 0.
        foreach (QosLevel level in new[] { QosLevel.AtMostOnce, (QosLevel)3 })
        {
            GrainWireClientOptions badCommandQoS = Valid();
            badCommandQoS.CommandQoS = level;
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(badCommandQoS));
        }

        foreach (QosLevel level in new[] { (QosLevel)(-1), (QosLevel)3 })
        {
            GrainWireClientOptions badInboxQoS = Valid();
            badInboxQoS.InboxQoS = level;
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(badInboxQoS));
        }

        foreach (int bytes in new[] { 4_095, 268_435_461 })
        {
            GrainWireClientOptions badMessageSize = Valid();
            badMessageSize.MaxIncomingMessageBytes = bytes;
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => GrainWireClient.ConnectAsync(badMessageSize));
        }

        // Nothing listens there: the first connection fails with a ConnectException, not with a reconnect loop.
        GrainWireClientOptions unreachable = Valid();
        unreachable.ConnectTimeout = TimeSpan.FromSeconds(3);
        await Assert.ThrowsAsync<ConnectException>(() => GrainWireClient.ConnectAsync(unreachable));
    }

    // ---------------------------------------------------------------- kept events (message retention)

    /// <summary>A snapshot of a room that keeps events, with the catch-up when <paramref name="after"/> is given.</summary>
    private Task KeptSnapshot(GrainWireClient client, long at, int value, long history, long? after = null, (long History, int Value)[]? missed = null, bool gap = false, string se = "e1")
    {
        JsonObject you = new() { ["player"] = "alice", ["role"] = "owner", ["status"] = "online" };
        JsonObject snapshot = new() { ["t"] = "$snapshot", ["room"] = ScriptedGateway.Room, ["ri"] = "i1", ["se"] = se, ["at"] = at, ["h"] = history };
        if (after is { } place)
        {
            snapshot["after"] = place;
        }

        if (missed is not null)
        {
            snapshot["missed"] = Kept(missed);
        }

        if (gap)
        {
            snapshot["gap"] = true;
        }

        snapshot["d"] = new JsonObject { ["value"] = value };
        snapshot["members"] = new JsonArray(you.DeepClone());
        snapshot["you"] = you;
        return _gateway.Send(client.ClientId, snapshot);
    }

    private static JsonArray Kept((long History, int Value)[] events) =>
        new([.. events.Select(kept => (JsonNode)new JsonObject { ["t"] = "changed", ["h"] = kept.History, ["d"] = new JsonObject { ["value"] = kept.Value } })]);

    /// <summary>A live event that the room keeps.</summary>
    private Task KeptEvent(GrainWireClient client, long seq, int value, long history, string se = "e1") => _gateway.Send(client.ClientId, new JsonObject
    {
        ["t"] = "changed",
        ["room"] = ScriptedGateway.Room,
        ["ri"] = "i1",
        ["se"] = se,
        ["seq"] = seq,
        ["h"] = history,
        ["d"] = new JsonObject { ["value"] = value },
    });

    /// <summary>Joins a room that keeps events and has reached history position <paramref name="history"/>.</summary>
    private async Task<Room<Counter>> JoinKept(GrainWireClient client, long history)
    {
        Task<Room<Counter>> joining = client.JoinAsync<Counter>("counter", "r1", new JoinOptions { Create = true });
        Published join = await _gateway.Next("sys/join");
        await KeptSnapshot(client, at: 0, value: 0, history);
        await _gateway.Reply(client.ClientId, join.CommandId, code: "created");
        return await joining.WaitAsync(s_patience);
    }

    /// <summary>Like <see cref="Watch"/>, with the history side of things: "E4#0h5r" is a replayed event at history position 5, "S5!" a snapshot that tells of a gap.</summary>
    private static ConcurrentQueue<string> WatchHistory(Room<Counter> room)
    {
        ConcurrentQueue<string> seen = new();
        room.OnSnapshot((view, info) => seen.Enqueue("S" + view!.Value + (info.HistoryGap ? "!" : "")));
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}h{meta.History}{(meta.Replayed ? "r" : "")}"));
        return seen;
    }

    [Fact]
    public async Task After_a_reconnect_the_room_names_its_place_and_the_missed_kept_events_come_before_the_snapshot()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 2);
        ConcurrentQueue<string> seen = WatchHistory(room);
        await KeptEvent(client, seq: 1, value: 1, history: 3);
        await Until(() => seen.Count == 2, "the kept event");

        // The join after the reconnect says which room the client followed and how far it got in its history.
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await _gateway.Next("sys/join");
        Assert.Equal($$$"""{"cmd":"{{{rejoin.CommandId}}}","create":false,"ri":"i1","h":3}""", rejoin.Body.GetRawText());

        // The room restarted meanwhile. Its snapshot carries what was kept after position 3, and a copy of 3 itself,
        // which the app already has.
        await KeptSnapshot(client, at: 0, value: 5, history: 6, after: 3, missed: [(3, 1), (5, 4), (6, 5)], se: "e2");
        await _gateway.Reply(client.ClientId, rejoin.CommandId, code: "joined");
        await KeptEvent(client, seq: 1, value: 6, history: 7, se: "e2");
        await Until(() => seen.Count == 6, "the catch-up, the snapshot and the next event");

        // The missed events in order, marked as replayed and without a sequence number; then the state now; then live.
        Assert.Equal(["S0", "E1#1h3", "E4#0h5r", "E5#0h6r", "S5", "E6#1h7"], seen);
    }

    [Fact]
    public async Task A_sync_names_the_place_and_a_gap_in_the_catch_up_reaches_the_app_with_the_snapshot()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 2);
        ConcurrentQueue<string> seen = WatchHistory(room);

        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal($$$"""{"cmd":"{{{sync.CommandId}}}","ri":"i1","se":"e1","seq":0,"h":2}""", sync.Body.GetRawText());
        await KeptSnapshot(client, at: 300, value: 300, history: 400, after: 2, missed: [(399, 298), (400, 299)], gap: true);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await syncing.WaitAsync(s_patience);
        await Until(() => seen.Count == 4, "the catch-up and the snapshot");
        Assert.Equal(["S0", "E298#0h399r", "E299#0h400r", "S300!"], seen);

        // A handler added afterwards gets the snapshot the room has, and is told of its gap too.
        ConcurrentQueue<string> late = new();
        room.OnSnapshot((view, info) => late.Enqueue("S" + view!.Value + (info.HistoryGap ? "!" : "")));
        await Until(() => late.Count == 1, "the late handler's snapshot");
        Assert.Equal(["S300!"], late);
    }

    [Fact]
    public async Task A_snapshot_that_could_hide_kept_events_is_held_back_until_the_room_has_been_asked()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 2);
        ConcurrentQueue<string> seen = WatchHistory(room);
        await KeptEvent(client, seq: 1, value: 1, history: 3);
        await Until(() => seen.Count == 2, "the kept event");

        // The room restarted, and its gateway attached this connection again: the snapshot has no catch-up, because
        // the room was never told where this client is. The client does not apply it; it asks, from where it stands.
        await KeptSnapshot(client, at: 0, value: 9, history: 5, se: "e2");
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal($$$"""{"cmd":"{{{sync.CommandId}}}","ri":"i1","se":"e1","seq":1,"h":3}""", sync.Body.GetRawText());
        Assert.Equal(["S0", "E1#1h3"], seen);
        Assert.Equal(0, room.View!.Value);

        await KeptSnapshot(client, at: 0, value: 9, history: 5, after: 3, missed: [(4, 7), (5, 9)], se: "e2");
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await Until(() => seen.Count == 5, "the catch-up and the snapshot");
        Assert.Equal(["S0", "E1#1h3", "E7#0h4r", "E9#0h5r", "S9"], seen);
    }

    [Fact]
    public async Task History_is_paged_backwards_from_what_the_app_has_been_given()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 10);
        await KeptEvent(client, seq: 1, value: 11, history: 11);

        // Without a position the first page ends just before the join: the live event after it is not asked for again.
        Task<HistoryPage> paging = room.GetHistoryAsync(limit: 2);
        Published first = await _gateway.Next("sys/history");
        Assert.Equal($$$"""{"cmd":"{{{first.CommandId}}}","ri":"i1","before":11,"limit":2}""", first.Body.GetRawText());
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$reply", ["room"] = ScriptedGateway.Room, ["cmd"] = first.CommandId, ["status"] = "ok", ["code"] = "history", ["ri"] = "i1",
            ["events"] = Kept([(8, 80), (10, 100)]), ["next"] = 8,
        });
        HistoryPage page = await paging.WaitAsync(s_patience);
        Assert.Equal([("changed", 8L, 80), ("changed", 10L, 100)], page.Events.Select(kept => (kept.Name, kept.Position, kept.Data.GetProperty("value").GetInt32())));
        Assert.True(page.More);

        // A position the app names does not move where the pages without one continue.
        paging = room.GetHistoryAsync(before: 5);
        Published named = await _gateway.Next("sys/history");
        Assert.Equal($$$"""{"cmd":"{{{named.CommandId}}}","ri":"i1","before":5}""", named.Body.GetRawText());
        await _gateway.Send(client.ClientId, new JsonObject { ["t"] = "$reply", ["room"] = ScriptedGateway.Room, ["cmd"] = named.CommandId, ["status"] = "ok", ["code"] = "history", ["events"] = new JsonArray() });
        Assert.Equal((0, false), ((await paging.WaitAsync(s_patience)).Events.Count, (await paging).More));

        // The next page without a position ends where the first one began. It is the last: the reply names no next.
        paging = room.GetHistoryAsync();
        Published second = await _gateway.Next("sys/history");
        Assert.Equal($$$"""{"cmd":"{{{second.CommandId}}}","ri":"i1","before":8}""", second.Body.GetRawText());
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$reply", ["room"] = ScriptedGateway.Room, ["cmd"] = second.CommandId, ["status"] = "ok", ["code"] = "history", ["events"] = Kept([(3, 30)]),
        });
        page = await paging.WaitAsync(s_patience);
        Assert.Equal((3L, false), (Assert.Single(page.Events).Position, page.More));

        // A refusal is the same exception as for a command, and arguments are checked before anything is sent.
        paging = room.GetHistoryAsync();
        Published refused = await _gateway.Next("sys/history");
        Assert.Equal(3, refused.Body.GetProperty("before").GetInt64());
        await _gateway.Reply(client.ClientId, refused.CommandId, "error", "unavailable");
        await _gateway.Reply(client.ClientId, refused.CommandId, "rejected", "bad-payload");
        Assert.Equal("bad-payload", (await Assert.ThrowsAsync<RejectedException>(() => paging.WaitAsync(s_patience))).Code);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.GetHistoryAsync(limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.GetHistoryAsync(limit: 101));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => room.GetHistoryAsync(before: 0));
    }

    private Task HistoryReply(GrainWireClient client, Published request, (long History, int Value)[] events, long? next)
    {
        JsonObject reply = new()
        {
            ["t"] = "$reply", ["room"] = ScriptedGateway.Room, ["cmd"] = request.CommandId, ["status"] = "ok", ["code"] = "history", ["ri"] = "i1",
            ["events"] = Kept(events),
        };
        if (next is { } position)
        {
            reply["next"] = position;
        }

        return _gateway.Send(client.ClientId, reply);
    }

    private int HistoryRequests() => _gateway.All().Count(published => published.Topic.EndsWith("/sys/history", StringComparison.Ordinal));

    [Fact]
    public async Task Pages_asked_for_at_the_same_time_follow_one_another_and_none_is_returned_twice()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 10);

        // Three calls at once, none naming a position. Only the first is sent: the others wait for where it ends.
        Task<HistoryPage> first = room.GetHistoryAsync(limit: 1);
        Task<HistoryPage> second = room.GetHistoryAsync(limit: 1);
        Task<HistoryPage> named = room.GetHistoryAsync(limit: 1, before: 4);
        Task<HistoryPage> third = room.GetHistoryAsync(limit: 1);
        Published firstRequest = await _gateway.Next("sys/history");
        Assert.Equal(11, firstRequest.Body.GetProperty("before").GetInt64());

        // A call that names its position does not wait in that line.
        Published namedRequest = await _gateway.Next("sys/history");
        Assert.Equal(4, namedRequest.Body.GetProperty("before").GetInt64());
        await Task.Delay(200);
        Assert.Equal(2, HistoryRequests());

        await HistoryReply(client, firstRequest, [(10, 100)], next: 10);
        Assert.Equal(10, Assert.Single((await first.WaitAsync(s_patience)).Events).Position);
        Published secondRequest = await _gateway.Next("sys/history");
        Assert.Equal(10, secondRequest.Body.GetProperty("before").GetInt64());
        await HistoryReply(client, secondRequest, [(9, 90)], next: 9);
        Assert.Equal(9, Assert.Single((await second.WaitAsync(s_patience)).Events).Position);

        // The named page did not move where the others continue.
        await HistoryReply(client, namedRequest, [(3, 30)], next: 3);
        Assert.Equal(3, Assert.Single((await named.WaitAsync(s_patience)).Events).Position);
        Published thirdRequest = await _gateway.Next("sys/history");
        Assert.Equal(9, thirdRequest.Body.GetProperty("before").GetInt64());
        await HistoryReply(client, thirdRequest, [(8, 80)], next: null);
        Assert.Equal((8L, false), (Assert.Single((await third.WaitAsync(s_patience)).Events).Position, (await third).More));
    }

    [Fact]
    public async Task A_page_that_fails_or_is_given_up_lets_the_next_one_go_and_does_not_let_it_overtake()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 10);

        // The first is on its way; the second gives up while it waits; the third must still wait for the first.
        using CancellationTokenSource givesUp = new();
        Task<HistoryPage> first = room.GetHistoryAsync(limit: 1);
        Published firstRequest = await _gateway.Next("sys/history");
        Task<HistoryPage> second = room.GetHistoryAsync(limit: 1, cancellationToken: givesUp.Token);
        Task<HistoryPage> third = room.GetHistoryAsync(limit: 1);
        await givesUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(s_patience));
        await Task.Delay(200);
        Assert.Equal(1, HistoryRequests());

        // The first is refused. The third goes now, from where the pages stood: a failed page moves nothing.
        await _gateway.Reply(client.ClientId, firstRequest.CommandId, "rejected", "bad-payload");
        await Assert.ThrowsAsync<RejectedException>(() => first.WaitAsync(s_patience));
        Published thirdRequest = await _gateway.Next("sys/history");
        Assert.Equal(11, thirdRequest.Body.GetProperty("before").GetInt64());
        await HistoryReply(client, thirdRequest, [(10, 100)], next: 10);
        Assert.Equal(10, Assert.Single((await third.WaitAsync(s_patience)).Events).Position);
    }

    [Fact]
    public async Task A_page_that_arrives_after_a_gap_set_the_starting_point_anew_does_not_move_it_back()
    {
        GrainWireClient client = await Connect();
        Room<Counter> room = await JoinKept(client, history: 10);
        ConcurrentQueue<string> seen = WatchHistory(room);

        Task<HistoryPage> early = room.GetHistoryAsync(limit: 2);
        Published earlyRequest = await _gateway.Next("sys/history");
        Assert.Equal(11, earlyRequest.Body.GetProperty("before").GetInt64());

        // While that page is on its way the room falls behind and catches up with a gap: pages now start before 499.
        Task syncing = room.SyncAsync();
        Published sync = await _gateway.Next("sys/sync");
        await KeptSnapshot(client, at: 300, value: 300, history: 500, after: 10, missed: [(499, 1), (500, 2)], gap: true);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await syncing.WaitAsync(s_patience);
        await Until(() => seen.Contains("S300!"), "the snapshot with the gap");

        // The early page is returned as it is, and the next page still starts before the catch-up.
        await HistoryReply(client, earlyRequest, [(9, 90), (10, 100)], next: 9);
        Assert.Equal([9L, 10L], (await early.WaitAsync(s_patience)).Events.Select(kept => kept.Position));
        Task<HistoryPage> late = room.GetHistoryAsync(limit: 2);
        Published lateRequest = await _gateway.Next("sys/history");
        Assert.Equal(499, lateRequest.Body.GetProperty("before").GetInt64());
        await HistoryReply(client, lateRequest, [(497, 7), (498, 8)], next: 497);
        Assert.Equal([497L, 498L], (await late.WaitAsync(s_patience)).Events.Select(kept => kept.Position));
    }

    [Fact]
    public async Task Kept_events_whose_handler_calls_were_skipped_are_replayed_with_the_snapshot_the_room_carries_on_from()
    {
        GrainWireClient client = await Connect(options => options.MaxPendingHandlerCalls = 10);
        Room<Counter> room = await JoinKept(client, history: 0);
        ConcurrentQueue<string> seen = new();
        using ManualResetEventSlim release = new();
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}h{meta.History}{(meta.Replayed ? "r" : "")}"));
        room.OnSnapshot((view, info) =>
        {
            seen.Enqueue("S" + view!.Value + (info.HistoryGap ? "!" : ""));
            release.Wait(s_patience);
        });
        await Until(() => seen.Count == 1, "the handler that does not return");

        // Fifty kept events arrive while that handler holds up every call after it: ten calls wait, forty are dropped.
        for (int seq = 1; seq <= 50; seq++)
        {
            await KeptEvent(client, seq, value: seq, history: seq);
        }

        Task<int> probing = room.RequestAsync<int>("add", new { Amount = 0 });
        Published probe = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, probe.CommandId, d: "50");
        Assert.Equal(50, await probing.WaitAsync(s_patience));
        Assert.Equal(10, client.Callbacks.Count);

        // The app catches up, and the room asks for the state as it is now. It names the last kept event the app was
        // given, not the last one that arrived.
        release.Set();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal((-1L, 10L), (sync.Body.GetProperty("seq").GetInt64(), sync.Body.GetProperty("h").GetInt64()));

        // The room answers with the newest of what was missed and tells of the rest.
        await KeptSnapshot(client, at: 50, value: 50, history: 50, after: 10, missed: [(49, 49), (50, 50)], gap: true);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced");
        await KeptEvent(client, seq: 51, value: 51, history: 51);
        await Until(() => seen.Count == 15, "the catch-up, the snapshot and the event after it");
        Assert.Equal(["S0", .. Enumerable.Range(1, 10).Select(seq => $"E{seq}#{seq}h{seq}"), "E49#0h49r", "E50#0h50r", "S50!", "E51#51h51"], seen);
    }

    [Fact]
    public async Task Kept_events_whose_handler_calls_were_skipped_are_replayed_also_when_a_late_snapshot_comes_first()
    {
        GrainWireClient client = await Connect(options => options.MaxPendingHandlerCalls = 10);
        Room<Counter> room = await JoinKept(client, history: 0);
        ConcurrentQueue<string> seen = new();
        using ManualResetEventSlim release = new();
        room.On<Counter>("changed", (data, meta) => seen.Enqueue($"E{data.Value}#{meta.Seq}h{meta.History}{(meta.Replayed ? "r" : "")}"));
        room.OnSnapshot((view, info) =>
        {
            seen.Enqueue("S" + view!.Value + (info.HistoryGap ? "!" : ""));
            release.Wait(s_patience);
        });
        await Until(() => seen.Count == 1, "the handler that does not return");
        for (int seq = 1; seq <= 12; seq++)
        {
            await KeptEvent(client, seq, value: seq, history: seq);
        }

        Task<int> probing = room.RequestAsync<int>("add", new { Amount = 0 });
        Published probe = await _gateway.Next("cmd/add");
        await _gateway.Reply(client.ClientId, probe.CommandId, d: "12");
        Assert.Equal(12, await probing.WaitAsync(s_patience));
        Assert.Equal(10, client.Callbacks.Count);
        release.Set();
        Published sync = await _gateway.Next("sys/sync");
        Assert.Equal(10, sync.Body.GetProperty("h").GetInt64());

        // A snapshot of an epoch the client never saw was on its way for a long time and arrives before the answer. It
        // knows of ten kept events, so it says nothing of the two the app was not given: they come with the answer.
        await KeptSnapshot(client, at: 3, value: 3, history: 10, se: "e0");
        await Until(() => seen.Contains("S3"), "the late snapshot");
        await KeptSnapshot(client, at: 12, value: 12, history: 12, after: 10, missed: [(11, 11), (12, 12)]);
        await _gateway.Reply(client.ClientId, sync.CommandId, code: "resynced", se: "e1", at: 12);
        await Until(() => seen.Contains("S12"), "the snapshot with the catch-up");
        Assert.Equal(["S0", .. Enumerable.Range(1, 10).Select(seq => $"E{seq}#{seq}h{seq}"), "S3", "E11#0h11r", "E12#0h12r", "S12"], seen);
    }
}
