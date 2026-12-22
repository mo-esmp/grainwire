using System.Collections.Concurrent;
using GrainWire.Client;
using GrainWire.Tests.Support;
using JoinOptions = GrainWire.Client.JoinOptions;

namespace GrainWire.Tests.Client;

/// <summary>
/// The typed proxy of the scoreboard room, generated from the room's contract (<see cref="IScoreboardRoom"/>).
/// </summary>
[RoomProxy(typeof(IScoreboardRoom))]
internal sealed partial class Scoreboard;

/// <summary>
/// A generated room proxy against a real GrainWire server, whose room is checked against the same contract when it is
/// compiled. Mirrors the typed-room test in clients/ts/test/integration.test.ts.
/// </summary>
public class ClientContractTests(ClientServerFixture server) : IClassFixture<ClientServerFixture>, IAsyncLifetime
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(10);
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

    private async Task<GrainWireClient> Open(string player)
    {
        GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = new Uri(server.Node.MqttUrl), Username = player, Format = Format });
        _clients.Add(client);
        Assert.Equal(Format, client.Format);
        return client;
    }

    /// <summary>Completes with the first value a subscription is called with.</summary>
    private static (TaskCompletionSource<T> First, Action<T> Handler) Next<T>()
    {
        TaskCompletionSource<T> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return (first, value => first.TrySetResult(value));
    }

    [Fact]
    public async Task A_room_proxy_sends_the_commands_and_reads_the_events_of_its_contract()
    {
        string id = Guid.NewGuid().ToString("N");
        Scoreboard alice = await Scoreboard.JoinAsync(await Open("alice"), id, new JoinOptions { Create = true });
        Assert.Equal("scoreboard", Scoreboard.RoomType);
        Assert.Equal($"scoreboard/{id}", alice.Room.Key);
        Assert.Equal("alice", alice.Room.View!.Viewer);
        Assert.Empty(alice.Room.View.Ranking);

        // A command with a payload and a result.
        ScoreChange first = await alice.AddPoints(new AddPointsRequest(12, "first"));
        Assert.Equal(new PlayerScore("alice", 12, Medal.Bronze), first.Score);
        Assert.Equal(12, first.Added);
        Assert.Equal("first", first.Note);

        // The view of a member who joins now, read as the contract's view type.
        Scoreboard bob = await Scoreboard.JoinAsync(await Open("bob"), id);
        ScoreboardView view = bob.Room.View!;
        Assert.Equal(12, view.Scores["alice"]);
        Assert.Equal([first.Score], view.Ranking);
        Assert.Equal(first.At, view.LastChange);
        Assert.Equal("bob", view.Viewer);

        (TaskCompletionSource<ScoreChange> change, Action<ScoreChange> onChange) = Next<ScoreChange>();
        (TaskCompletionSource<Cheered> cheer, Action<Cheered> onCheer) = Next<Cheered>();
        (TaskCompletionSource<EventMeta> reset, Action<EventMeta> onReset) = Next<EventMeta>();
        ConcurrentQueue<long> seqs = new();
        using IDisposable changes = bob.OnPointsAdded(onChange);
        using IDisposable changesWithMeta = bob.OnPointsAdded((_, meta) => seqs.Enqueue(meta.Seq));
        using IDisposable cheers = alice.OnCheered(onCheer);
        using IDisposable resets = bob.OnWasReset(onReset);
        int plainResets = 0;
        using IDisposable resetsWithoutMeta = bob.OnWasReset(() => Interlocked.Increment(ref plainResets));

        // The event a command causes, with the data of the command's result.
        ScoreChange second = await alice.AddPoints(new AddPointsRequest(9));
        Assert.Equal(new PlayerScore("alice", 21, Medal.Silver), second.Score);
        Assert.Null(second.Note);
        Assert.Equal(second, await change.Task.WaitAsync(s_wait));

        // A payload that is a plain value, and a result that may be absent.
        Assert.Equal(second.Score, await bob.Find("alice"));
        Assert.Null(await bob.Find("nobody"));

        // A command without a reply. An enum sent by name, and a member the contract renames.
        bob.Cheer(new CheerRequest(Mood.Wild, 2));
        Cheered cheered = await cheer.Task.WaitAsync(s_wait);
        Assert.Equal(("bob", Mood.Wild, 2), (cheered.Player, cheered.Mood, cheered.Times));

        // A rejection is the room's, as with any command.
        RejectedException rejected = await Assert.ThrowsAsync<RejectedException>(() => alice.AddPoints(new AddPointsRequest(0)));
        Assert.Equal("no-points", rejected.Code);

        // A command and an event without data; the time-out and the token go to the room's own request.
        await alice.Reset(TimeSpan.FromSeconds(10), CancellationToken.None);
        EventMeta meta = await reset.Task.WaitAsync(s_wait);
        Assert.True(meta.Seq > Assert.Single(seqs));
        Assert.Null(await bob.Find("alice"));
        Assert.Equal(1, Volatile.Read(ref plainResets));

        // The proxy is a view of the room, not another one: the same room, also for the strings.
        Room<ScoreboardView> again = await _clients[1].JoinAsync<ScoreboardView>("scoreboard", id);
        Assert.Same(bob.Room, again);
        Assert.Equal(new PlayerScore("bob", 3, Medal.None), (await again.RequestAsync<ScoreChange>("add-points", new { points = 3 })).Score);
    }

    [Fact]
    public async Task A_room_proxy_fails_as_the_room_does()
    {
        Scoreboard room = await Scoreboard.JoinAsync(await Open("carol"), Guid.NewGuid().ToString("N"), new JoinOptions { Create = true });
        await Assert.ThrowsAsync<ArgumentNullException>(() => Scoreboard.JoinAsync(null!, "id"));
        Assert.Throws<ArgumentNullException>(() => new Scoreboard(null!));
        Assert.Throws<ArgumentNullException>(() => room.OnWasReset((Action)null!));
        Assert.Throws<ArgumentNullException>(() => room.OnPointsAdded((Action<ScoreChange>)null!));

        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => room.Reset(cancellationToken: canceled.Token));

        await room.Room.LeaveAsync();
        await Assert.ThrowsAsync<RoomClosedException>(() => room.Reset());
        Assert.Throws<RoomClosedException>(() => room.Cheer(new CheerRequest(Mood.Happy)));
    }
}

/// <summary>The same with clients that ask for MessagePack.</summary>
public sealed class ClientContractMessagePackTests(ClientServerFixture server) : ClientContractTests(server)
{
    protected override WireFormat Format => WireFormat.MessagePack;
}
