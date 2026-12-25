using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainWire.Client;

namespace GrainWire.Tests.Client;

/// <summary>
/// The .NET client's user channel (<see cref="GrainWireClient.User"/>) against a gateway played by hand: that it is
/// joined as part of connecting, from where, and that it is joined again whatever takes it away. Mirrors the user
/// channel tests of clients/ts/test/client.test.ts.
/// </summary>
public sealed class ClientUserChannelTests : IAsyncLifetime
{
    private const string JoinTopic = "rooms/$user/me/sys/join";
    private const string ClientId = "user-channel-client-1";
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private readonly List<GrainWireClient> _clients = [];
    private ScriptedGateway _gateway = null!;

    public async Task InitializeAsync() => _gateway = await ScriptedGateway.StartAsync(userChannel: true);

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }

        await _gateway.DisposeAsync();
    }

    private sealed record Invite(string Game);

    private static GrainWireClientOptions Options(ScriptedGateway gateway, Action<UserChannel>? onUserChannel = null) => new()
    {
        Url = gateway.Url,
        Username = "alice",
        ClientId = ClientId,
        SyncInterval = TimeSpan.FromMinutes(5),
        RetryInterval = TimeSpan.FromMinutes(5),
        ReconnectDelay = TimeSpan.FromMilliseconds(50),
        MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        OnUserChannel = onUserChannel,
    };

    /// <summary>Connects, answering the channel's first join with <paramref name="first"/> (a new, empty channel by default).</summary>
    private async Task<GrainWireClient> Connect(Action<UserChannel>? onUserChannel = null, JsonObject? first = null)
    {
        Task<GrainWireClient> connecting = GrainWireClient.ConnectAsync(Options(_gateway, onUserChannel));
        await AnswerJoin(1, first);
        GrainWireClient client = await connecting.WaitAsync(s_patience);
        _clients.Add(client);
        return client;
    }

    private List<Published> Joins() => [.. _gateway.All().Where(published => published.Topic == JoinTopic)];

    private List<Published> HistoryReads() => [.. _gateway.All().Where(published => published.Topic == "rooms/$user/me/sys/history")];

    private static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.Add(s_patience);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(10);
        }
    }

    private static JsonObject Snapshot(string ri = "i1", string se = "e1", long history = 0, long? after = null, (long H, string Game)[]? missed = null, bool gap = false)
    {
        JsonObject you = new() { ["player"] = "alice", ["status"] = "online" };
        JsonObject snapshot = new()
        {
            ["t"] = "$snapshot",
            ["room"] = "$user/me",
            ["ri"] = ri,
            ["se"] = se,
            ["at"] = 0,
            ["h"] = history,
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        };
        if (after is { } place)
        {
            snapshot["after"] = place;
        }

        if (missed is not null)
        {
            snapshot["missed"] = new JsonArray([.. missed.Select(m => (JsonNode)new JsonObject { ["t"] = "invite", ["h"] = m.H, ["d"] = new JsonObject { ["game"] = m.Game } })]);
        }

        if (gap)
        {
            snapshot["gap"] = true;
        }

        return snapshot;
    }

    private async Task<Published> UntilJoin(int count)
    {
        await Until(() => Joins().Count >= count, $"join {count} of the user channel");
        return Joins()[count - 1];
    }

    private Task Reply(Published request, string status, string code) => _gateway.Send(ClientId, new JsonObject
    {
        ["t"] = "$reply",
        ["room"] = "$user/me",
        ["cmd"] = request.CommandId,
        ["status"] = status,
        ["code"] = code,
        ["ri"] = "i1",
    });

    /// <summary>Waits for join number <paramref name="count"/> and answers it as the gateway does: the snapshot, then the reply.</summary>
    private async Task<Published> AnswerJoin(int count, JsonObject? first = null)
    {
        Published join = await UntilJoin(count);
        first ??= Snapshot();
        await _gateway.Send(ClientId, first);
        await _gateway.Send(ClientId, new JsonObject
        {
            ["t"] = "$reply",
            ["room"] = "$user/me",
            ["cmd"] = join.CommandId,
            ["status"] = "ok",
            ["code"] = count == 1 ? "created" : "joined",
            ["ri"] = first["ri"]!.GetValue<string>(),
        });
        return join;
    }

    private Task Notice(long seq, string game, long? history = null, string ri = "i1", string se = "e1")
    {
        JsonObject notice = new()
        {
            ["t"] = "invite",
            ["room"] = "$user/me",
            ["ri"] = ri,
            ["se"] = se,
            ["seq"] = seq,
        };
        if (history is { } h)
        {
            notice["h"] = h;
        }

        notice["d"] = new JsonObject { ["game"] = game };
        return _gateway.Send(ClientId, notice);
    }

    /// <summary>Records what the channel shows the app: "g1#2" is a notice with sequence number 2, "g1r" a replayed one, "S" a snapshot.</summary>
    private static ConcurrentQueue<string> Watch(UserChannel user)
    {
        ConcurrentQueue<string> seen = new();
        user.OnSnapshot(info => seen.Enqueue(info.HistoryGap ? "S!" : "S"));
        user.On<Invite>("invite", (invite, meta) => seen.Enqueue(meta.Replayed ? invite.Game + "r" : $"{invite.Game}#{meta.Seq}"));
        return seen;
    }

    private static string? Text(Published published, string property) =>
        published.Body.TryGetProperty(property, out JsonElement value) ? value.ToString() : null;

    [Fact]
    public async Task There_is_no_user_channel_where_the_gateway_offers_none()
    {
        await using ScriptedGateway plain = await ScriptedGateway.StartAsync();
        UserChannel? given = null;
        GrainWireClient client = await GrainWireClient.ConnectAsync(Options(plain, user => given = user));
        _clients.Add(client);
        Assert.NotNull(given);
        Assert.Null(client.User);
        await Task.Delay(100);
        Assert.DoesNotContain(plain.All(), published => published.Topic.StartsWith("rooms/$user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task C38_A_page_of_the_channels_history_fails_at_once_when_the_gateway_offers_no_channel()
    {
        await using ScriptedGateway plain = await ScriptedGateway.StartAsync();
        UserChannel given = null!;
        _clients.Add(await GrainWireClient.ConnectAsync(Options(plain, user => given = user)));
        await Assert.ThrowsAsync<NotConnectedException>(() => given.GetHistoryAsync().WaitAsync(s_patience));
        await Assert.ThrowsAsync<NotConnectedException>(() => given.GetHistoryAsync(before: 5).WaitAsync(s_patience));
        Assert.Empty(plain.All());
    }

    [Fact]
    public async Task C38_A_page_fails_at_once_too_when_a_later_gateway_offers_no_channel()
    {
        GrainWireClient client = await Connect();
        UserChannel user = client.User!;
        _gateway.OffersUserChannel = false;
        await _gateway.Disconnect(client.ClientId);
        await Until(() => client.State == ConnectionState.Connected && client.User is null, "a connection without the channel");
        await Assert.ThrowsAsync<NotConnectedException>(() => user.GetHistoryAsync().WaitAsync(s_patience));
        Assert.Empty(HistoryReads());

        // The channel is back with a gateway that offers it, and so are its pages.
        _gateway.OffersUserChannel = true;
        await _gateway.Disconnect(client.ClientId);
        await AnswerJoin(2);
        Task<HistoryPage> reading = user.GetHistoryAsync();
        await Until(() => HistoryReads().Count == 1, "the request for a page");
        await Reply(HistoryReads()[0], "ok", "history");
        Assert.Empty((await reading.WaitAsync(s_patience)).Events);
    }

    [Fact]
    public async Task The_channel_is_joined_as_part_of_connecting_from_the_start_and_handlers_added_in_OnUserChannel_get_the_catch_up()
    {
        ConcurrentQueue<string> seen = null!;
        UserChannel? given = null;
        Task<GrainWireClient> connecting = GrainWireClient.ConnectAsync(Options(_gateway, user =>
        {
            given = user;
            seen = Watch(user);
        }));

        // A new client names the start of the channel's history: every notice it still keeps.
        Published join = await UntilJoin(1);
        Assert.Equal(("0", null), (Text(join, "h"), Text(join, "ri")));
        await Task.Delay(200);
        Assert.False(connecting.IsCompleted);

        // Two invites were kept while the user had nothing open: they come with the snapshot, before anything live.
        await _gateway.Send(ClientId, Snapshot(history: 2, after: 0, missed: [(1, "g1"), (2, "g2")]));
        await Reply(join, "ok", "joined");
        GrainWireClient client = await connecting.WaitAsync(s_patience);
        _clients.Add(client);
        Assert.Same(given, client.User);
        await Notice(1, "g3", history: 3);
        await Until(() => seen.Count == 4, "the catch-up, the snapshot and the live notice");
        Assert.Equal(["g1r", "g2r", "S", "g3#1"], seen);
        Assert.Single(Joins());
    }

    [Fact]
    public async Task A_refused_join_of_the_channel_does_not_hold_up_connecting_and_is_tried_again()
    {
        Task<GrainWireClient> connecting = GrainWireClient.ConnectAsync(Options(_gateway));
        await Reply(await UntilJoin(1), "error", "unavailable");
        GrainWireClient client = await connecting.WaitAsync(s_patience);
        _clients.Add(client);
        Assert.Equal(ConnectionState.Connected, client.State);
        await AnswerJoin(2);
    }

    [Fact]
    public async Task The_channel_is_joined_again_with_its_place_after_a_reconnect()
    {
        ConcurrentQueue<string> seen = null!;
        GrainWireClient client = await Connect(user => seen = Watch(user));
        await Notice(1, "g1", history: 1);
        await Until(() => seen.Count == 2, "the first notice");

        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await AnswerJoin(2, Snapshot(history: 1));
        Assert.Equal(("i1", "1"), (Text(rejoin, "ri"), Text(rejoin, "h")));
    }

    [Fact]
    public async Task The_channel_names_the_start_of_its_history_after_a_reconnect_when_it_has_seen_no_kept_notice()
    {
        GrainWireClient client = await Connect();
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await AnswerJoin(2);
        Assert.Equal(("i1", "0"), (Text(rejoin, "ri"), Text(rejoin, "h")));
    }

    [Fact]
    public async Task A_channel_that_is_taken_away_is_joined_again_from_the_start_and_keeps_its_handlers()
    {
        ConcurrentQueue<string> seen = null!;
        await Connect(user => seen = Watch(user));
        await Notice(1, "g1", history: 1);

        // The channel is lost (with its silo, say): the client does not give it up. Its place was in the channel that
        // is gone, so it asks the new one for everything it keeps.
        await _gateway.Send(ClientId, new JsonObject
        {
            ["t"] = "$closed",
            ["room"] = "$user/me",
            ["ri"] = "i1",
            ["d"] = new JsonObject { ["reason"] = "removed", ["message"] = "gone" },
        });
        Published rejoin = await AnswerJoin(2, Snapshot(ri: "i2", se: "e2", history: 1, after: 0, missed: [(1, "g2")]));
        Assert.Equal(("0", null), (Text(rejoin, "h"), Text(rejoin, "ri")));
        await Notice(1, "g3", history: 2, ri: "i2", se: "e2");
        await Until(() => seen.Count == 5, "the notices of the new channel");
        Assert.Equal(["S", "g1#1", "g2r", "S", "g3#1"], seen);
    }

    [Fact]
    public async Task A_page_that_is_given_up_while_it_waits_for_the_first_snapshot_leaves_nothing_behind()
    {
        Task<GrainWireClient> connecting = GrainWireClient.ConnectAsync(Options(_gateway));
        await Reply(await UntilJoin(1), "ok", "joined");
        GrainWireClient client = await connecting.WaitAsync(s_patience);
        _clients.Add(client);
        UserChannel user = client.User!;
        Room room = (Room)typeof(UserChannel).GetField("_room", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(user)!;
        ICollection waiters = (ICollection)typeof(Room).GetField("_readyWaiters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(room)!;

        using CancellationTokenSource cancellation = new();
        Task<HistoryPage> givenUp = user.GetHistoryAsync(cancellationToken: cancellation.Token);
        Task<HistoryPage> waiting = user.GetHistoryAsync();
        Assert.Equal(2, waiters.Count);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givenUp.WaitAsync(s_patience));
        Assert.Single(waiters);

        await _gateway.Send(ClientId, Snapshot());
        await Until(() => HistoryReads().Count == 1, "the page");
        await _gateway.Send(ClientId, HistoryReply(HistoryReads()[0], 2, "g2", next: null));
        Assert.Single((await waiting.WaitAsync(s_patience)).Events);
    }

    [Fact]
    public async Task History_is_paged_from_where_the_first_snapshot_starts_however_early_the_app_asks()
    {
        // The join's reply comes first; the snapshot is late.
        Task<GrainWireClient> connecting = GrainWireClient.ConnectAsync(Options(_gateway));
        await Reply(await UntilJoin(1), "ok", "joined");
        GrainWireClient client = await connecting.WaitAsync(s_patience);
        _clients.Add(client);

        Task<HistoryPage> first = client.User!.GetHistoryAsync(1);
        await Task.Delay(200);
        Assert.Empty(HistoryReads());

        // Three invites are kept; the catch-up carries the newest alone.
        await _gateway.Send(ClientId, Snapshot(history: 3, after: 0, missed: [(3, "g3")], gap: true));
        await Until(() => HistoryReads().Count == 1, "the first page");
        Published page1 = HistoryReads()[0];
        Assert.Equal(("3", "1"), (Text(page1, "before"), Text(page1, "limit")));
        await _gateway.Send(ClientId, HistoryReply(page1, 2, "g2", next: 2));
        Assert.Equal([2L], (await first.WaitAsync(s_patience)).Events.Select(e => e.Position));

        Task<HistoryPage> second = client.User.GetHistoryAsync(1);
        await Until(() => HistoryReads().Count == 2, "the second page");
        Published page2 = HistoryReads()[1];
        Assert.Equal(("2", "1"), (Text(page2, "before"), Text(page2, "limit")));
        await _gateway.Send(ClientId, HistoryReply(page2, 1, "g1", next: null));
        Assert.Equal([1L], (await second.WaitAsync(s_patience)).Events.Select(e => e.Position));
    }

    private static JsonObject HistoryReply(Published request, long history, string game, long? next)
    {
        JsonObject reply = new()
        {
            ["t"] = "$reply",
            ["room"] = "$user/me",
            ["cmd"] = request.CommandId,
            ["status"] = "ok",
            ["code"] = "history",
            ["ri"] = "i1",
            ["events"] = new JsonArray(new JsonObject { ["t"] = "invite", ["h"] = history, ["d"] = new JsonObject { ["game"] = game } }),
        };
        if (next is { } more)
        {
            reply["next"] = more;
        }

        return reply;
    }

    [Fact]
    public async Task C40_A_join_that_was_under_way_is_not_sent_to_a_gateway_that_offers_no_channel()
    {
        ConcurrentQueue<string> seen = null!;
        GrainWireClient client = await Connect(user => seen = Watch(user));
        await Notice(1, "g1", history: 1);
        await Until(() => seen.Count == 2, "the first notice");

        // The connection ends while the channel is being joined again.
        await _gateway.Disconnect(client.ClientId);
        await UntilJoin(2);
        _gateway.OffersUserChannel = false;
        await _gateway.Disconnect(client.ClientId);
        await Until(() => client.State == ConnectionState.Connected && client.User is null, "a connection without the channel");
        await Task.Delay(1_500);
        Assert.Equal(2, Joins().Count);

        // The next gateway offers it: the channel catches up from its place.
        _gateway.OffersUserChannel = true;
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await AnswerJoin(3, Snapshot(se: "e2", history: 2, after: 1, missed: [(2, "g2")]));
        Assert.Equal(("i1", "1"), (Text(rejoin, "ri"), Text(rejoin, "h")));
        await Until(() => seen.Count == 4, "the catch-up after the channel came back");
        Assert.Equal(["S", "g1#1", "g2r", "S"], seen);
    }

    [Fact]
    public async Task The_channel_follows_the_offer_of_the_current_connection_and_keeps_its_handlers_while_it_is_not_there()
    {
        ConcurrentQueue<string> seen = null!;
        GrainWireClient client = await Connect(user => seen = Watch(user));
        UserChannel user = client.User!;
        await Notice(1, "g1", history: 1);
        await Until(() => seen.Count == 2, "the first notice");

        // The next gateway does not offer the channel: there is none, and nothing tries to join it.
        _gateway.OffersUserChannel = false;
        await _gateway.Disconnect(client.ClientId);
        await Until(() => client.State == ConnectionState.Connected && client.User is null, "a connection without the channel");
        await Task.Delay(300);
        Assert.Single(Joins());

        // The one after it does: the same channel is back, joined with its place, and its handlers get what follows.
        _gateway.OffersUserChannel = true;
        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await AnswerJoin(2, Snapshot(se: "e2", history: 2, after: 1, missed: [(2, "g2")]));
        Assert.Equal(("i1", "1"), (Text(rejoin, "ri"), Text(rejoin, "h")));
        Assert.Same(user, client.User);
        await Until(() => seen.Count == 4, "the catch-up after the channel came back");
        Assert.Equal(["S", "g1#1", "g2r", "S"], seen);
    }
}
