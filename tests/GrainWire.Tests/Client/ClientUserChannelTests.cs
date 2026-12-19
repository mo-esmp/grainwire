using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using GrainWire.Client;

namespace GrainWire.Tests.Client;

/// <summary>
/// The .NET client's user channel (<see cref="GrainWireClient.User"/>) against a gateway played by hand: when it is
/// joined, and that it is joined again whatever takes it away. Mirrors the user channel tests of
/// clients/ts/test/client.test.ts.
/// </summary>
public sealed class ClientUserChannelTests : IAsyncLifetime
{
    private const string JoinTopic = "rooms/$user/me/sys/join";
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

    private async Task<GrainWireClient> Connect(ScriptedGateway? gateway = null)
    {
        GrainWireClientOptions options = new()
        {
            Url = (gateway ?? _gateway).Url,
            Username = "alice",
            SyncInterval = TimeSpan.FromMinutes(5),
            RetryInterval = TimeSpan.FromMinutes(5),
            ReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(200),
        };
        GrainWireClient client = await GrainWireClient.ConnectAsync(options);
        _clients.Add(client);
        return client;
    }

    private List<Published> Joins() => [.. _gateway.All().Where(published => published.Topic == JoinTopic)];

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

    /// <summary>Waits for join number <paramref name="count"/> and answers it as the gateway does, with a new channel.</summary>
    private async Task<Published> AnswerJoin(GrainWireClient client, int count, string ri = "i1", string se = "e1", long history = 0)
    {
        await Until(() => Joins().Count >= count, $"join {count} of the user channel");
        Published join = Joins()[count - 1];
        JsonObject you = new() { ["player"] = "alice", ["status"] = "online" };
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$snapshot",
            ["room"] = "$user/me",
            ["ri"] = ri,
            ["se"] = se,
            ["at"] = 0,
            ["h"] = history,
            ["members"] = new JsonArray(you.DeepClone()),
            ["you"] = you,
        });
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$reply",
            ["room"] = "$user/me",
            ["cmd"] = join.CommandId,
            ["status"] = "ok",
            ["code"] = count == 1 ? "created" : "joined",
            ["ri"] = ri,
        });
        return join;
    }

    private Task Notice(GrainWireClient client, long seq, string game, long? history = null, string ri = "i1", string se = "e1")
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
        return _gateway.Send(client.ClientId, notice);
    }

    [Fact]
    public async Task There_is_no_user_channel_where_the_gateway_offers_none()
    {
        await using ScriptedGateway plain = await ScriptedGateway.StartAsync();
        GrainWireClient client = await Connect(plain);
        Assert.Null(client.User);
        await Task.Delay(100);
        Assert.DoesNotContain(plain.All(), published => published.Topic.StartsWith("rooms/$user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_channel_is_joined_once_when_the_app_first_asks_for_it_and_its_notices_reach_the_app()
    {
        GrainWireClient client = await Connect();
        await Task.Delay(100);
        Assert.Empty(Joins());

        UserChannel user = client.User!;
        Assert.Same(user, client.User);
        ConcurrentQueue<SnapshotInfo> snapshots = new();
        ConcurrentQueue<(string Game, long Seq)> invites = new();
        user.OnSnapshot(snapshots.Enqueue);
        user.On<Invite>("invite", (invite, meta) => invites.Enqueue((invite.Game, meta.Seq)));

        Published join = await AnswerJoin(client, 1);
        Assert.True(join.Body.GetProperty("cmd").GetString() is { Length: > 0 });
        await Until(() => snapshots.Count == 1, "the snapshot");
        Assert.Equal("alice", snapshots.Single().You.Player);

        await Notice(client, 1, "g1");
        await Until(() => invites.Count == 1, "the notice");
        Assert.Equal(("g1", 1L), invites.Single());
        Assert.Single(Joins());
    }

    [Fact]
    public async Task The_channel_is_joined_again_with_its_place_after_a_reconnect()
    {
        GrainWireClient client = await Connect();
        ConcurrentQueue<string> invites = new();
        client.User!.On<Invite>("invite", invite => invites.Enqueue(invite.Game));
        await AnswerJoin(client, 1);
        await Notice(client, 1, "g1", history: 1);
        await Until(() => invites.Count == 1, "the first notice");

        await _gateway.Disconnect(client.ClientId);
        Published rejoin = await AnswerJoin(client, 2, history: 1);
        Assert.Equal(("i1", 1L), (rejoin.Body.GetProperty("ri").GetString(), rejoin.Body.GetProperty("h").GetInt64()));
    }

    [Fact]
    public async Task A_channel_that_is_taken_away_is_joined_again_and_keeps_its_handlers()
    {
        GrainWireClient client = await Connect();
        ConcurrentQueue<string> invites = new();
        client.User!.On<Invite>("invite", invite => invites.Enqueue(invite.Game));
        await AnswerJoin(client, 1);

        // The channel is lost (with its silo, say): the client does not give it up.
        await _gateway.Send(client.ClientId, new JsonObject
        {
            ["t"] = "$closed",
            ["room"] = "$user/me",
            ["ri"] = "i1",
            ["d"] = new JsonObject { ["reason"] = "removed", ["message"] = "gone" },
        });
        await AnswerJoin(client, 2, ri: "i2", se: "e2");
        await Notice(client, 1, "g2", ri: "i2", se: "e2");
        await Until(() => invites.Count == 1, "a notice of the new channel");
        Assert.Equal("g2", invites.Single());
    }
}
