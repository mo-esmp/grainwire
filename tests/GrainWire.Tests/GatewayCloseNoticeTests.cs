using System.Text.Json;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests;

/// <summary>
/// The room's own close notice against the lease renewal. The notice travels in a one-way batch and the renewal's
/// answer on its call, so the answer, which says that a player is no member or that the room is gone, can be back
/// first. Here the renewals run when a test asks for them, a filter holds the batch, and the test ends the gateway's
/// wait for the notice, so nothing is a race.
/// </summary>
public sealed class GatewayCloseNoticeTests(CloseNoticeFixture fixture) : IClassFixture<CloseNoticeFixture>
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    /// <summary>The command that puts bob out of the room, and what the gateway says for itself when the room's notice is lost.</summary>
    public static TheoryData<string, string, string, string> Endings => new()
    {
        { "kick", "kicked", "bye", "removed" },
        { "close", "closed", "done", "lost" },
    };

    private static string Reason(JsonElement closed) => closed.GetProperty("d").Str("reason")!;

    private static int BobOnline(TestClient client, string room) =>
        client.Of(room, "$presence").Count(m => m.GetProperty("d").Str("player") == "bob" && m.GetProperty("d").Str("status") == "online");

    private Task RenewAsync() => fixture.Gateway.RenewLeasesAsync(CancellationToken.None).WaitAsync(s_limit);

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task A_close_notice_that_a_lease_renewal_overtakes_still_tells_the_client_why(string command, string reason, string message, string fallback)
    {
        _ = fallback;
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, command, new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        await RenewAsync();
        notice.Release();

        JsonElement closed = (await bob.WaitForType(room, "$closed"))[0];
        Assert.Equal((reason, message), (Reason(closed), closed.GetProperty("d").Str("message")));

        // The end of the gateway's wait finds nobody left to tell.
        wait.SetResult();
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        Assert.Single(bob.Of(room, "$closed"));
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task A_close_notice_that_never_arrives_is_repaired_by_the_lease_renewal(string command, string reason, string message, string fallback)
    {
        _ = (reason, message);
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, command, new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);

        // A second renewal while the gateway waits neither ends the wait nor starts another.
        await RenewAsync();
        await RenewAsync();
        wait.SetResult();

        JsonElement closed = (await bob.WaitForType(room, "$closed"))[0];
        Assert.Equal(fallback, Reason(closed));
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        Assert.Single(bob.Of(room, "$closed"));
        notice.Release();
    }

    /// <summary>
    /// The kick's notice is still on its way when the player joins again, on the same connection, and the room lets
    /// him in. The notice was sent before the join, so it no longer speaks for the room: he stays. A kick after the
    /// join still reaches him. The gateway's publishing of the kick's batch is held at its first event, so the batch
    /// of his return waits behind it, in order, and nothing is skipped as missing.
    /// </summary>
    [Fact]
    public async Task A_close_notice_sent_before_a_player_joined_again_does_not_take_him_out()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        using PausedSend paused = fixture.PauseSend(alice.ClientId, "\"t\":\"kicking\"");
        try
        {
            Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
            await paused.Reached.WaitAsync(s_limit);
            await RenewAsync();
            Assert.Equal("ok", (await bob.Join(room, create: false)).Status());
            paused.Release();

            // The batch with his return follows the kick's: once alice has it, the gateway is done with the kick.
            await alice.WaitFor(_ => BobOnline(alice, room) == 2);
            Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
            Assert.Empty(bob.Of(room, "$closed"));
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
        }

        Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
        JsonElement closed = (await bob.WaitForType(room, "$closed"))[0];
        Assert.Equal("kicked", Reason(closed));
        wait.SetResult();
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        Assert.Single(bob.Of(room, "$closed"));
    }

    /// <summary>
    /// The gateway's wait for the room's notice ends while it sends that very notice. Only one of the two closes the
    /// room for the connection: the client is told once, with the room's own reason.
    /// </summary>
    [Fact]
    public async Task The_room_and_the_lease_renewal_never_both_close_the_room_for_a_connection()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        await RenewAsync();

        // The notice is on its way out to bob when the wait ends.
        using PausedSend paused = fixture.PauseSend(bob.ClientId, "\"reason\":\"kicked\"");
        try
        {
            notice.Release();
            await paused.Reached.WaitAsync(s_limit);
            wait.SetResult();
            paused.Release();
            await bob.WaitForType(room, "$closed");
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
        }

        // What the gateway sent before this answer has arrived before it.
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        Assert.Equal("kicked", Reason(Assert.Single(bob.Of(room, "$closed"))));
    }

    [Fact]
    public async Task A_player_who_joins_again_while_the_gateway_waits_for_the_notice_stays_in_the_room()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        await RenewAsync();
        notice.Release();
        await bob.WaitForType(room, "$closed");
        Assert.Equal("ok", (await bob.Join(room, create: false)).Status());

        wait.SetResult();
        Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
        await bob.WaitForType(room, "changed");
        Assert.Single(bob.Of(room, "$closed"));
    }
}

/// <summary>
/// One silo with a gateway whose lease renewals run only when a test calls for them, and a <see cref="JoinGate"/> on
/// the calls between the gateway and the rooms.
/// </summary>
public sealed class CloseNoticeFixture : IAsyncLifetime
{
    // Set in InitializeAsync, which xUnit awaits before any test of the class runs.
    public TestNode Node { get; private set; } = null!;

    public JoinGate Gate { get; } = new();

    internal Gateway Gateway => Node.App.Services.GetRequiredService<Gateway>();

    /// <summary>
    /// Makes the gateway's wait for a close notice last until the test completes the result. The gateway's
    /// continuation runs inline, so once <c>SetResult</c> returns, the end of the wait has sent what it sends.
    /// </summary>
    public TaskCompletionSource HoldNoticeWait()
    {
        TaskCompletionSource wait = new();
        Gateway.NoticeWait = () => wait.Task;
        return wait;
    }

    /// <summary>
    /// Holds the gateway's next send to <paramref name="clientId"/> of a message that contains <paramref name="text"/>,
    /// on the thread that sends it, until the test releases it. Every other message passes. The test clears the
    /// gateway's <see cref="Gateway.OutboundFilter"/> when it is done.
    /// </summary>
    public PausedSend PauseSend(string clientId, string text)
    {
        PausedSend paused = new();
        byte[] needle = System.Text.Encoding.UTF8.GetBytes(text);
        int taken = 0;
        Gateway.OutboundFilter = (to, payload) =>
        {
            if (to == clientId && payload.AsSpan().IndexOf(needle) >= 0 && Interlocked.Exchange(ref taken, 1) == 0)
            {
                paused.Wait();
            }

            return true;
        };
        return paused;
    }

    public async Task InitializeAsync() =>
        Node = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            options =>
            {
                options.LeaseRenewInterval = TimeSpan.FromHours(1);
                options.RoomCreationsPerMinute = 1000;
            },
            services => services.AddSingleton<IOutgoingGrainCallFilter>(Gate));

    public async Task DisposeAsync() => await Node.DisposeAsync();
}

/// <summary>A send that <see cref="CloseNoticeFixture.PauseSend"/> holds.</summary>
public sealed class PausedSend : IDisposable
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _released = new();

    /// <summary>Completes when the send is held.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.Set();

    /// <summary>Holds the sending thread. Bounded, so that a test that fails before it releases does not keep it for ever.</summary>
    internal void Wait()
    {
        _reached.TrySetResult();
        _released.Wait(TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        _released.Set();
        _released.Dispose();
    }
}
