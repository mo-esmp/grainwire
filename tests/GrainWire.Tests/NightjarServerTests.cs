using System.Text.Json;
using GrainWire.Tests.Support;
using NightjarSample.Contracts;
using NightjarSample.Server;

namespace GrainWire.Tests;

/// <summary>
/// The heist sample's server, through connections that keep every message as it arrived: the seats, what travels to
/// which of the two, and what happens when one is gone. The rules themselves are in <see cref="NightjarRulesTests"/>.
/// </summary>
[Collection(NightjarServerCollection.Name)]
public sealed class NightjarServerTests(NightjarServerFixture server) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);
    private readonly List<TestClient> _clients = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (TestClient client in _clients)
        {
            await client.DisposeAsync();
        }
    }

    private static string NewSecret() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private async Task<TestClient> ConnectAsync(string secret, string userName = "player", string? clientId = null)
    {
        TestClient client = await TestClient.ConnectAsync(server.MqttUrl, userName, clientId, options => options.WithCredentials(userName, secret));
        _clients.Add(client);
        return client;
    }

    /// <summary>A heist with both seats taken: the creator is the agent.</summary>
    private async Task<(TestClient Agent, TestClient Hacker, string Room, string AgentSecret, string HackerSecret)> SitDownAsync()
    {
        string room = "nightjar/" + Guid.NewGuid().ToString("N");
        (string agentSecret, string hackerSecret) = (NewSecret(), NewSecret());
        TestClient agent = await ConnectAsync(agentSecret);
        TestClient hacker = await ConnectAsync(hackerSecret);
        Assert.Equal(Stages.Waiting, (await ViewAsync(agent, room, create: true, new CreateHeistOptions(Sides.Agent))).Stage);
        Assert.Equal(Stages.Briefing, (await ViewAsync(hacker, room)).Stage);
        Assert.Equal("ok", (await agent.Command(room, "ready")).Status());
        Assert.Equal("ok", (await hacker.Command(room, "ready")).Status());
        await agent.WaitForType(room, "scene");
        await hacker.WaitForType(room, "scene");
        return (agent, hacker, room, agentSecret, hackerSecret);
    }

    /// <summary>Joins, and returns the view of the snapshot that comes with it.</summary>
    private static async Task<HeistView> ViewAsync(TestClient client, string room, bool create = false, object? options = null)
    {
        int before = client.Of(room, "$snapshot").Count;
        Assert.Equal("ok", (await client.Join(room, create, options)).Status());
        return DataOf<HeistView>((await client.WaitForType(room, "$snapshot", before + 1))[^1]);
    }

    private static T DataOf<T>(JsonElement message) => message.GetProperty("d").Deserialize<T>(s_web)!;

    private static string WireOf(TestClient client) => string.Join("\n", client.Inbox().Select(message => message.GetRawText()));

    [Fact]
    public async Task Two_players_open_the_vault_and_neither_connection_ever_carried_the_others_secret()
    {
        (TestClient agent, TestClient hacker, string room, _, _) = await SitDownAsync();

        // The hacker holds the guard at the door and loops the camera, and the agent walks to the vault.
        Assert.Equal("ok", (await hacker.Command(room, "flip", new FlipRequest(Switches.Door, true))).Status());
        Assert.Equal("ok", (await hacker.Command(room, "flip", new FlipRequest(Switches.Loop, true))).Status());
        Assert.Equal("ok", (await agent.Command(room, "go", new GoRequest(-7.5, 3.4))).Status());
        IReadOnlyList<string> symbols = DataOf<LockEvent>((await agent.WaitForType(room, "lock"))[0]).Symbols;

        // Meanwhile the guard sets off in the corridor, which only the hacker's map shows.
        await hacker.WaitForType(room, "guard", timeoutMs: 15_000);

        // The agent reads the symbols out, and the hacker answers with the digits on the note.
        DeskView desk = Assert.IsType<DeskView>((await ViewAsync(hacker, room)).Desk);
        int[] digits = [.. symbols.Select(symbol => desk.Note.Single(line => line.Symbol == symbol).Digit)];
        JsonElement wrong = await agent.Command(room, "unlock", new UnlockRequest([.. digits.Select(digit => (digit + 1) % 10)]));
        Assert.False(DataOf<UnlockResult>(wrong).Open);
        Assert.True(DataOf<UnlockResult>(await agent.Command(room, "unlock", new UnlockRequest(digits))).Open);
        await hacker.WaitForType(room, "opened");
        await agent.WaitForType(room, "opened");

        // What each connection received, byte for byte. A field that would hold the other's secret may be there, empty.
        string toAgent = WireOf(agent);
        string toHacker = WireOf(hacker);
        Assert.DoesNotContain("\"digit\"", toAgent);
        Assert.DoesNotContain("\"note\":[", toAgent);
        Assert.DoesNotContain("\"desk\":{", toAgent);
        Assert.Contains("\"digit\"", toHacker);
        Assert.Empty(agent.Of(room, "suspicion"));
        Assert.Empty(agent.Of(room, "radio"));
        Assert.Empty(agent.Of(room, "guard"));    // it never got past the door
        Assert.Empty(hacker.Of(room, "lock"));
        Assert.DoesNotContain("\"lock\":[", toHacker);

        // Again, with other codes, for both, and from zero.
        Assert.Equal("ok", (await hacker.Command(room, "again")).Status());
        await agent.WaitForType(room, "scene", 2);
        HeistView next = DataOf<HeistView>((await hacker.WaitForType(room, "scene", 2))[^1]);
        Assert.NotEqual(desk.Note, next.Desk!.Note);
        Assert.Equal(Stages.Playing, next.Stage);
        Assert.Equal(0, next.Clock);
    }

    [Fact]
    public async Task The_heist_begins_when_both_have_read_how_to_play_and_both_are_here()
    {
        string room = "nightjar/" + Guid.NewGuid().ToString("N");
        string agentSecret = NewSecret();
        TestClient agent = await ConnectAsync(agentSecret);
        TestClient hacker = await ConnectAsync(NewSecret());
        await ViewAsync(agent, room, create: true, new CreateHeistOptions(Sides.Agent));
        Assert.Equal("not-briefing", (await agent.Command(room, "ready")).Code());
        HeistView briefing = await ViewAsync(hacker, room);
        Assert.Equal((Stages.Briefing, 0), (briefing.Stage, briefing.Clock));
        Assert.Empty(briefing.Ready!);
        Assert.Empty(briefing.Desk!.Note);
        Assert.Empty(DataOf<BriefingEvent>((await agent.WaitForType(room, "briefing"))[0]).Ready);

        // One is ready, twice even. That begins nothing.
        Assert.Equal("ok", (await agent.Command(room, "ready")).Status());
        Assert.Equal("ok", (await agent.Command(room, "ready")).Status());
        Assert.Equal([Sides.Agent], DataOf<BriefingEvent>((await hacker.WaitForType(room, "briefing"))[^1]).Ready);
        Assert.Equal("briefing", (await agent.Command(room, "go", new GoRequest(0, 3))).Code());

        // The other is ready while the first is away: it begins when they are back.
        agent.Abort();
        await hacker.WaitForType(room, "$presence");
        Assert.Equal("ok", (await hacker.Command(room, "ready")).Status());
        Assert.Empty(hacker.Of(room, "scene"));
        TestClient back = await ConnectAsync(agentSecret);
        await ViewAsync(back, room);
        HeistView begun = DataOf<HeistView>((await hacker.WaitForType(room, "scene"))[0]);
        Assert.Equal((Stages.Playing, 0), (begun.Stage, begun.Clock));
        Assert.Null(begun.Ready);
        Assert.Equal(6, begun.Desk!.Note.Count);
        Assert.Equal("ok", (await back.Command(room, "go", new GoRequest(0, 3))).Status());
        Assert.Equal("not-briefing", (await back.Command(room, "ready")).Code());
    }

    [Fact]
    public async Task A_player_only_has_the_commands_of_their_own_side()
    {
        (TestClient agent, TestClient hacker, string room, _, _) = await SitDownAsync();
        Assert.Equal("forbidden", (await hacker.Command(room, "go", new GoRequest(0, 3))).Code());
        Assert.Equal("forbidden", (await hacker.Command(room, "unlock", new UnlockRequest([1, 2, 3]))).Code());
        Assert.Equal("forbidden", (await agent.Command(room, "flip", new FlipRequest(Switches.Lights, false))).Code());
        Assert.Equal("not-over", (await agent.Command(room, "again")).Code());
    }

    [Fact]
    public async Task The_creator_chooses_a_side_the_partner_gets_the_other_and_there_is_no_third_seat()
    {
        string room = "nightjar/" + Guid.NewGuid().ToString("N");
        TestClient first = await ConnectAsync(NewSecret());
        TestClient second = await ConnectAsync(NewSecret());
        TestClient third = await ConnectAsync(NewSecret());
        Assert.Equal("create-denied", (await third.Join(room, options: new CreateHeistOptions("cat"))).Code());

        HeistView waiting = await ViewAsync(first, room, create: true, new CreateHeistOptions(Sides.Hacker));
        Assert.NotNull(waiting.Desk);
        Assert.Equal("waiting", (await first.Command(room, "flip", new FlipRequest(Switches.Door, true))).Code());
        HeistView joined = await ViewAsync(second, room);
        Assert.Null(joined.Desk);
        Assert.Equal("room-full", (await third.Join(room, create: false)).Code());
        Assert.Equal("ok", (await first.Command(room, "ready")).Status());
        Assert.Equal("ok", (await second.Command(room, "ready")).Status());
        Assert.Equal("ok", (await second.Command(room, "go", new GoRequest(0, 3))).Status());
    }

    [Fact]
    public async Task Whoever_knows_a_players_id_still_cannot_take_their_seat()
    {
        (TestClient agent, _, string room, string agentSecret, _) = await SitDownAsync();

        // The hacker reads the agent's id in the list of members, and connects with it as the user name.
        string agentId = SeatAuthenticator.PlayerOf(agentSecret).Value;
        Assert.Contains(agentId, WireOf(agent));
        TestClient thief = await ConnectAsync(NewSecret(), agentId);
        Assert.Equal("room-full", (await thief.Join(room, create: false)).Code());
        await Assert.ThrowsAsync<ConnectRefusedException>(() => ConnectAsync("short", agentId));
    }

    [Fact]
    public async Task The_heist_stands_still_while_a_player_is_away_and_goes_on_when_they_are_back()
    {
        (TestClient agent, TestClient hacker, string room, string agentSecret, _) = await SitDownAsync();
        Assert.Equal("ok", (await agent.Command(room, "go", new GoRequest(4, 3))).Status());
        agent.Abort();
        long pausedAt = DataOf<PausedEvent>((await hacker.WaitForType(room, "paused"))[0]).At;
        int before = hacker.Of(room, "guard").Count;
        Assert.Equal("paused", (await hacker.Command(room, "flip", new FlipRequest(Switches.Lights, false))).Code());

        await Task.Delay(1_500);
        Assert.Equal(before, hacker.Of(room, "guard").Count);
        Assert.Equal(pausedAt, DataOf<TimeResult>(await hacker.Command(room, "time")).Clock);

        // Back from a new page: the snapshot says where everything stood, and both get the scene it goes on from.
        TestClient back = await ConnectAsync(agentSecret);
        HeistView snapshot = await ViewAsync(back, room);
        Assert.Null(snapshot.Desk);
        Assert.Equal(4, snapshot.Agent.Path[^1].X, 0.4);
        HeistView goesOn = DataOf<HeistView>((await hacker.WaitForType(room, "scene", 2))[1]);
        Assert.False(goesOn.Paused);
        Assert.InRange(goesOn.Clock, pausedAt, pausedAt + 50);
        Assert.Equal(pausedAt, DataOf<HeistView>((await back.WaitForType(room, "scene"))[0]).Clock, 50d);
        Assert.Equal("ok", (await hacker.Command(room, "flip", new FlipRequest(Switches.Lights, false))).Status());
        Assert.Equal("ok", (await back.Command(room, "go", new GoRequest(0, 3))).Status());
    }

    [Fact]
    public async Task When_a_player_stays_away_the_heist_is_over_for_the_other()
    {
        (TestClient agent, TestClient hacker, string room, _, _) = await SitDownAsync();
        agent.Abort();
        JsonElement closed = (await hacker.WaitForType(room, "$closed", timeoutMs: 15_000))[0];
        Assert.Contains("Your partner has left", closed.GetRawText());
        Assert.Equal("room-not-found", (await hacker.Join(room, create: false)).Code());
    }
}
