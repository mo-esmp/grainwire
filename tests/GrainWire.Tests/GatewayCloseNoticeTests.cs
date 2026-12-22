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

    /// <summary>What puts bob out of the room, the request bob makes before he is told, what the room answers it, and whether bob is in MessagePack.</summary>
    public static TheoryData<string, string, string, string, string, bool> EndingsAndRequests
    {
        get
        {
            TheoryData<string, string, string, string, string, bool> data = [];
            foreach ((string command, string reason, string message, string code) in new[] { ("kick", "kicked", "bye", "not-member"), ("close", "closed", "done", "room-not-found") })
            {
                foreach (string request in new[] { "cmd/add", "sys/sync", "sys/history" })
                {
                    data.Add(command, reason, message, request, code, false);
                    data.Add(command, reason, message, request, code, true);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EndingsAndRequests))]
    public async Task A_close_notice_that_the_reply_to_a_request_overtakes_still_tells_the_client_why(string command, string reason, string message, string request, string code, bool messagePack)
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait(out Task waiting);
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob", messagePack: messagePack);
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
    public async Task A_reply_that_comes_while_the_rooms_notice_is_being_sent_follows_it()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        string other = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        // The notice has taken bob out of the room and is on its way out to him when his command is answered.
        using PausedSend paused = fixture.PauseSend(bob.ClientId, "\"reason\":\"kicked\"");
        try
        {
            Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
            await paused.Reached.WaitAsync(s_limit);
            string held = Guid.NewGuid().ToString("N");
            Task<JsonElement> answer = bob.Command(room, "add", new { amount = 1 }, commandId: held);

            // Bob's requests are handled one at a time: once his next one is answered, the gateway is done with this one.
            Assert.Equal("not-joined", (await bob.Command(other, "add", new { amount = 1 })).Code());
            Assert.DoesNotContain(bob.Of(room), m => m.Str("cmd") == held);

            paused.Release();
            // The notice took bob out first, so the gateway answers for itself; that answer follows the notice too.
            JsonElement reply = await answer.WaitAsync(s_limit);
            Assert.Equal(("error", "not-joined"), (reply.Status(), reply.Code()));
            List<JsonElement> inbox = bob.Of(room);
            Assert.True(inbox.FindIndex(m => m.Str("t") == "$closed") < inbox.FindIndex(m => m.Str("cmd") == held));
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
            wait.SetResult();
        }

        Assert.Equal("kicked", Reason(Assert.Single(bob.Of(room, "$closed"))));
    }

    [Fact]
    public async Task A_room_answer_on_its_way_while_the_notice_is_being_sent_follows_it()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        string other = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        // Bob's command is past the gateway's check and on its way to the room when the kick's notice is being sent.
        HeldRoomCall command = fixture.Gate.HoldCommand("bob");
        string held = Guid.NewGuid().ToString("N");
        Task<JsonElement> answer = bob.Command(room, "add", new { amount = 1 }, commandId: held);
        await command.Reached.WaitAsync(s_limit);
        using PausedSend paused = fixture.PauseSend(bob.ClientId, "\"reason\":\"kicked\"");
        try
        {
            Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
            await paused.Reached.WaitAsync(s_limit);
            command.Release();

            // Bob's requests are handled one at a time: once his next one is answered, the gateway is done with this one.
            Assert.Equal("not-joined", (await bob.Command(other, "add", new { amount = 1 })).Code());
            Assert.DoesNotContain(bob.Of(room), m => m.Str("cmd") == held);

            paused.Release();
            JsonElement reply = await answer.WaitAsync(s_limit);
            Assert.Equal(("error", "not-member"), (reply.Status(), reply.Code()));
            List<JsonElement> inbox = bob.Of(room);
            Assert.True(inbox.FindIndex(m => m.Str("t") == "$closed") < inbox.FindIndex(m => m.Str("cmd") == held));
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
            wait.SetResult();
        }
    }

    [Fact]
    public async Task A_reply_follows_the_notice_of_the_last_member_while_a_lease_renewal_runs()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        string other = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await bob.Join(room);

        // Bob, alone in the room, closes it; the notice takes him out, so the room's table is empty while it is sent.
        using PausedSend paused = fixture.PauseSend(bob.ClientId, "\"reason\":\"closed\"");
        try
        {
            Task<JsonElement> closing = bob.Command(room, "close");
            await paused.Reached.WaitAsync(s_limit);
            await RenewAsync();
            Assert.True(fixture.Gateway.HoldsRoom(room));

            string held = Guid.NewGuid().ToString("N");
            Task<JsonElement> answer = bob.Command(room, "add", new { amount = 1 }, commandId: held);
            Assert.Equal("not-joined", (await bob.Command(other, "add", new { amount = 1 })).Code());
            Assert.DoesNotContain(bob.Of(room), m => m.Str("cmd") == held);

            paused.Release();
            Assert.Equal("ok", (await closing.WaitAsync(s_limit)).Status());
            JsonElement reply = await answer.WaitAsync(s_limit);
            Assert.Equal(("error", "not-joined"), (reply.Status(), reply.Code()));
            List<JsonElement> inbox = bob.Of(room);
            Assert.True(inbox.FindIndex(m => m.Str("t") == "$closed") < inbox.FindIndex(m => m.Str("cmd") == held));
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
            wait.SetResult();
        }

        // Once the notice is over, the next renewal lets the empty table go.
        await RenewAsync();
        Assert.False(fixture.Gateway.HoldsRoom(room));
    }

    [Fact]
    public async Task A_join_accepted_while_the_old_notice_is_being_sent_answers_behind_it()
    {
        string room = $"counter/{Guid.NewGuid():N}";
        TaskCompletionSource wait = fixture.HoldNoticeWait();
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await using TestClient bob = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "bob");
        await alice.Join(room);
        await bob.Join(room, create: false);

        // Bob is kicked; his command is answered "not-member" and held for the notice.
        HeldRoomCall notice = fixture.Gate.HoldCloseNotice(room);
        Assert.Equal("ok", (await alice.Command(room, "kick", new { player = "bob" })).Status());
        await notice.Reached.WaitAsync(s_limit);
        string held = Guid.NewGuid().ToString("N");
        Task<JsonElement> answer = bob.Command(room, "add", new { amount = 1 }, commandId: held);
        await fixture.WhenNoticeWaitStarts().WaitAsync(s_limit);

        // The notice is being sent to bob when he joins again on the same connection, and the room lets him in.
        TaskCompletionSource joinWaits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Gateway.JoinWaitsForNotice = () => joinWaits.TrySetResult();
        using PausedSend paused = fixture.PauseSend(bob.ClientId, "\"reason\":\"kicked\"");
        try
        {
            notice.Release();
            await paused.Reached.WaitAsync(s_limit);
            int snapshotsBefore = bob.Of(room, "$snapshot").Count;
            Task<JsonElement> joining = bob.Join(room, create: false);
            await Task.WhenAny(joinWaits.Task, joining).WaitAsync(s_limit);
            paused.Release();

            Assert.Equal("ok", (await joining.WaitAsync(s_limit)).Status());
            JsonElement reply = await answer.WaitAsync(s_limit);
            Assert.Equal(("error", "not-member"), (reply.Status(), reply.Code()));

            // The old notice and the reply it held come first; the join's snapshot and answer after them.
            List<JsonElement> inbox = bob.Of(room);
            int closed = inbox.FindIndex(m => m.Str("t") == "$closed");
            int oldReply = inbox.FindIndex(m => m.Str("cmd") == held);
            int snapshot = inbox.FindLastIndex(m => m.Str("t") == "$snapshot");
            Assert.Equal(snapshotsBefore + 1, bob.Of(room, "$snapshot").Count);
            Assert.True(closed < oldReply && oldReply < snapshot, string.Join(" | ", inbox.Select(m => m.GetRawText())));
        }
        finally
        {
            fixture.Gateway.OutboundFilter = null;
            fixture.Gateway.JoinWaitsForNotice = null;
            wait.SetResult();
        }

        // Bob is in the room again: the old notice did not take him out.
        Assert.Equal("ok", (await bob.Command(room, "add", new { amount = 1 })).Status());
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
    // When the gateway last started a wait for a notice, since HoldNoticeWait.
    private Task _waitStarted = Task.CompletedTask;

    // Set in InitializeAsync, which xUnit awaits before any test of the class runs.
    public TestNode Node { get; private set; } = null!;

    public JoinGate Gate { get; } = new();

    internal Gateway Gateway => Node.App.Services.GetRequiredService<Gateway>();

    /// <summary>
    /// Makes the gateway's wait for a close notice last until the test completes the result. The gateway's
    /// continuation runs inline, so once <c>SetResult</c> returns, the end of the wait has sent what it sends.
    /// </summary>
    public TaskCompletionSource HoldNoticeWait() => HoldNoticeWait(out _waitStarted);

    /// <summary>Completes when the gateway starts a wait for a notice, after the last <see cref="HoldNoticeWait()"/>.</summary>
    public Task WhenNoticeWaitStarts() => _waitStarted;

    /// <inheritdoc cref="HoldNoticeWait()"/>
    /// <param name="started">Completes when the gateway starts a wait.</param>
    public TaskCompletionSource HoldNoticeWait(out Task started)
    {
        TaskCompletionSource wait = new();
        TaskCompletionSource starting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Gateway.NoticeWait = () =>
        {
            starting.TrySetResult();
            return wait.Task;
        };
        started = starting.Task;
        return wait;
    }

    /// <summary>
    /// Holds the gateway's next send to <paramref name="clientId"/> of a message whose JSON contains <paramref name="text"/>,
    /// on the thread that sends it, until the test releases it. Every other message passes. The test clears the
    /// gateway's <see cref="Gateway.OutboundFilter"/> when it is done.
    /// </summary>
    public PausedSend PauseSend(string clientId, string text)
    {
        PausedSend paused = new();
        int taken = 0;
        Gateway.OutboundFilter = (to, payload) =>
        {
            if (to == clientId && OutboundText.Of(payload).Contains(text, StringComparison.Ordinal) && Interlocked.Exchange(ref taken, 1) == 0)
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
