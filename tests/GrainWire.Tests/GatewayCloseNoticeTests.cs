using System.Collections.Concurrent;
using System.Text.Json;
using GrainWire.Client;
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

    /// <summary>What puts bob out of the room, the request bob makes before he is told, and what the room answers it.</summary>
    public static TheoryData<string, string, string, string, string> EndingsAndRequests
    {
        get
        {
            TheoryData<string, string, string, string, string> data = [];
            foreach ((string command, string reason, string message, string code) in new[] { ("kick", "kicked", "bye", "not-member"), ("close", "closed", "done", "room-not-found") })
            {
                foreach (string request in new[] { "cmd/add", "sys/sync", "sys/history" })
                {
                    data.Add(command, reason, message, request, code);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EndingsAndRequests))]
    public async Task A_close_notice_that_the_reply_to_a_request_overtakes_still_tells_the_client_why(string command, string reason, string message, string request, string code)
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait(out Task waiting);
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, command, new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);

        // Bob asks before he is told. The room answers that he is out, and the gateway has that answer while the
        // notice is still on its way: it holds the answer for the notice, or has sent it already.
        Dictionary<string, object?> body = request == "cmd/add" ? new() { ["d"] = new { amount = 1 } } : [];
        Task<JsonElement> answer = bob.Request(room, request, body);
        await Task.WhenAny(waiting, answer).WaitAsync(s_limit);
        notice.Release();

        JsonElement reply = await answer.WaitAsync(s_limit);
        Assert.Equal(("error", code), (reply.Status(), reply.Code()));
        List<JsonElement> told = bob.Of(room, "$closed");
        JsonElement closed = Assert.Single(told);
        Assert.Equal((reason, message), (Reason(closed), closed.GetProperty("d").Str("message")));

        // The notice came before the reply, so a client has the reason when the reply ends the room for it.
        List<JsonElement> inbox = bob.Of(room);
        Assert.True(inbox.FindIndex(m => m.Str("t") == "$closed") < inbox.FindIndex(m => m.Str("cmd") == reply.Str("cmd")));

        wait.SetResult();
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        Assert.Single(bob.Of(room, "$closed"));
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task A_reply_held_for_a_close_notice_that_never_arrives_goes_out_when_the_wait_ends(string command, string reason, string message, string fallback)
    {
        _ = (reason, message, fallback);
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait(out Task waiting);
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, command, new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        Task<JsonElement> answer = bob.Command(room, "add", new { amount = 1 });
        await waiting.WaitAsync(s_limit);
        Assert.False(answer.IsCompleted);

        // The notice is lost: the reply goes out alone, and the connection is out of the room, as the reply says.
        wait.SetResult();
        JsonElement reply = await answer.WaitAsync(s_limit);
        Assert.Equal("error", reply.Status());
        JsonElement after = await bob.Command(room, "add", new { amount = 1 });
        Assert.Equal(("error", "not-joined"), (after.Status(), after.Code()));
        notice.Release();
        Assert.Empty(bob.Of(room, "$closed"));
    }

    [Theory]
    [InlineData("kick", RoomClosedReason.Kicked, "bye")]
    [InlineData("close", RoomClosedReason.Closed, "done")]
    public async Task The_dotnet_client_keeps_the_rooms_reason_when_the_reply_to_its_request_overtakes_the_close_notice(string command, RoomClosedReason reason, string message)
    {
        string id = Guid.NewGuid().ToString("N");
        string room = $"counter/{id}";
        TaskCompletionSource wait = fixture.HoldNoticeWait(out Task waiting);
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using GrainWireClient bob = await GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = new Uri(fixture.Node.MqttUrl), Username = "bob" });
        await alice.Join(room);
        Room<CounterView> bobRoom = await bob.JoinAsync<CounterView>("counter", id);
        ConcurrentQueue<ClosedInfo> closed = new();
        bobRoom.OnClosed(closed.Enqueue);

        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, command, new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        Task adding = bobRoom.RequestAsync("add", new { Amount = 1 });
        await Task.WhenAny(waiting, adding).WaitAsync(s_limit);
        notice.Release();

        await Assert.ThrowsAnyAsync<Exception>(() => adding.WaitAsync(s_limit));
        DateTime deadline = DateTime.UtcNow + s_limit;
        while (closed.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal([new ClosedInfo(reason, message)], closed);
        Assert.Equal(reason, (await Assert.ThrowsAsync<RoomClosedException>(() => bobRoom.RequestAsync("add", new { Amount = 1 }))).Reason);
        wait.SetResult();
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

    /// <summary>Makes the gateway's wait for a close notice last until the test completes the result.</summary>
    public TaskCompletionSource HoldNoticeWait() => HoldNoticeWait(out _);

    /// <summary>Makes the gateway's wait for a close notice last until the test completes the result.</summary>
    /// <param name="started">Completes when the gateway starts a wait.</param>
    public TaskCompletionSource HoldNoticeWait(out Task started)
    {
        TaskCompletionSource wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource starting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Gateway.NoticeWait = () =>
        {
            starting.TrySetResult();
            return wait.Task;
        };
        started = starting.Task;
        return wait;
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
