using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans.TestingHost;

namespace GrainWire.Tests;

/// <summary>
/// The user channel and notices from server code (<see cref="IRoomCommands.SendToUserAsync"/>), through the room with a
/// fake gateway. The test cluster's channel has no storage provider.
/// </summary>
[Collection(ClusterCollection.Name)]
public class UserChannelTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private IRoomCommands Commands() => new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());

    private static string NewPlayer() => "user-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_notice_reaches_every_connection_of_its_user_and_nobody_else()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        string bob = NewPlayer();
        Assert.Equal(Wire.Codes.Created, (await gateway.Join(UserChannel.For(alice), alice, "a1")).Code);
        Assert.Equal(Wire.Codes.Joined, (await gateway.Join(UserChannel.For(alice), alice, "a2")).Code);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(UserChannel.For(bob), bob, "b1")).Status);

        UserNoticeOutcome outcome = await Commands().SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" });
        Assert.Equal(UserNoticeOutcome.Sent, outcome);
        foreach (string connection in new[] { "a1", "a2" })
        {
            Delivered invite = (await gateway.WaitFor(connection, e => e.Count == 1)).Single();
            Assert.Equal(("invite", 1L, 0L), (invite.Type, invite.Seq, invite.History));
            Assert.Equal("g1", invite.Data.GetProperty("game").GetString());
        }

        // A notice that was not kept is not in the history.
        Assert.Empty((await gateway.History(UserChannel.For(alice), alice)).Page!.Events);

        // Bob's channel is another room: the next notice to him is the first of his stream.
        Assert.Equal(UserNoticeOutcome.Sent, await Commands().SendToUserAsync(new PlayerId(bob), "ping"));
        Delivered ping = (await gateway.WaitFor("b1", e => e.Count == 1)).Single();
        Assert.Equal(("ping", 1L), (ping.Type, ping.Seq));
        Assert.Single(gateway.For("a1"));
    }

    [Fact]
    public async Task Only_its_owner_may_create_or_join_a_user_channel_and_it_takes_no_commands()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        RoomAddress channel = UserChannel.For(alice);

        RoomReply created = await gateway.Join(channel, "mallory", "m1");
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.CreateDenied), (created.Status, created.Code));

        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(channel, alice, "a1")).Status);
        RoomReply joined = await gateway.Join(channel, "mallory", "m1");
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.JoinRejected), (joined.Status, joined.Code));

        RoomReply command = await gateway.Command(channel, alice, "a1", "notify", new { });
        Assert.Equal((ReplyStatus.Error, Wire.Codes.UnknownCommand), (command.Status, command.Code));

        // Server code cannot name the channel as a room: "$user" is no room type it may use.
        await Assert.ThrowsAsync<ArgumentException>(() => Commands().SendAsync(channel, "notify"));
        Assert.Throws<ArgumentException>(() => Commands().Post(channel, "notify"));
    }

    [Fact]
    public async Task A_snapshot_of_a_user_channel_has_no_view_and_names_its_owner_alone()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();

        RoomReply joined = await gateway.Join(UserChannel.For(alice), alice, "a1");
        Assert.Null(joined.Snapshot!.View);
        Assert.Equal(alice, Assert.Single(joined.Snapshot.Members).Player);
        Assert.Equal(alice, joined.Snapshot.You.Player);
    }

    [Fact]
    public async Task A_notice_for_a_user_with_nothing_open_is_dropped_and_creates_nothing_without_storage()
    {
        FakeGateway gateway = NewGateway();
        string carol = NewPlayer();
        IRoomCommands commands = Commands();

        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(carol), "invite"));

        // An in-memory channel with nobody in it has nowhere to keep a notice.
        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(carol), "invite", keep: true));

        RoomReply joined = await gateway.Join(UserChannel.For(carol), carol, "c1");
        Assert.Equal(Wire.Codes.Created, joined.Code);
        Assert.Equal(0, joined.Snapshot!.History);
    }

    [Fact]
    public async Task A_user_in_the_grace_period_misses_a_notice_that_is_not_kept_and_catches_up_on_one_that_is()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        RoomAddress channel = UserChannel.For(alice);
        RoomReply joined = await gateway.Join(channel, alice, "a1");
        IRoomCommands commands = Commands();

        // Her one connection drops: she is reconnecting.
        await gateway.Detach(channel, "a1");
        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(alice), "typing"));
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }, keep: true));

        // She comes back with her place: the kept notice is in the snapshot's catch-up, the other one is gone.
        RoomReply back = await gateway.Join(channel, alice, "a1", generation: 2, incarnation: joined.Incarnation, history: 0);
        Assert.Equal(Wire.Codes.Joined, back.Code);
        KeptEvent missed = Assert.Single(back.Snapshot!.Missed!);
        Assert.Equal(("invite", 1L), (missed.Type, missed.History));
        Assert.Equal("g1", FakeGateway.ReadJson(missed.Data).GetProperty("game").GetString());
        Assert.DoesNotContain(gateway.For("a1"), d => d.Type is "typing" or "invite");
    }

    [Fact]
    public async Task A_kept_notice_to_a_user_who_is_there_is_sent_and_kept_and_a_new_client_catches_up_on_it()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        RoomAddress channel = UserChannel.For(alice);
        await gateway.Join(channel, alice, "a1");

        Assert.Equal(UserNoticeOutcome.Sent, await Commands().SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }, keep: true));
        Delivered live = (await gateway.WaitFor("a1", e => e.Count == 1)).Single();
        Assert.Equal(("invite", 1L), (live.Type, live.History));

        // Another tab starts fresh. It names the start of the history, as the clients do for the channel, with no
        // incarnation: its catch-up carries the notice.
        RoomReply fresh = await gateway.Join(channel, alice, "a2", history: 0);
        Assert.Equal(1, fresh.Snapshot!.History);
        KeptEvent caughtUp = Assert.Single(fresh.Snapshot.Missed!);
        Assert.Equal(("invite", 1L), (caughtUp.Type, caughtUp.History));

        // Without a place there is no catch-up; the history still has the notice.
        RoomReply placeless = await gateway.Join(channel, alice, "a3");
        Assert.Null(placeless.Snapshot!.Missed);
        KeptEvent kept = Assert.Single((await gateway.History(channel, alice)).Page!.Events);
        Assert.Equal(("invite", 1L), (kept.Type, kept.History));

        // A place in a channel that was replaced asks for this one's notices from the start: in another room it would
        // mean nothing (RoomHistoryTests).
        RoomReply replaced = await gateway.Join(channel, alice, "a4", incarnation: "gone", history: 5);
        Assert.Equal(0, replaced.Snapshot!.After);
        Assert.Single(replaced.Snapshot.Missed!);
    }

    [Fact]
    public async Task A_posted_notice_is_delivered_without_an_answer()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        await gateway.Join(UserChannel.For(alice), alice, "a1");

        Commands().PostToUser(new PlayerId(alice), "activity", new { chat = "c1" }, keep: true);
        Delivered activity = (await gateway.WaitFor("a1", e => e.Count == 1)).Single();
        Assert.Equal(("activity", 1L), (activity.Type, activity.History));
        Assert.Equal("c1", activity.Data.GetProperty("chat").GetString());

        // To a user who is away, it is dropped quietly.
        Commands().PostToUser(new PlayerId(NewPlayer()), "activity", keep: true);
    }

    [Fact]
    public async Task A_notice_is_checked_before_anything_is_sent()
    {
        IRoomCommands commands = Commands();
        PlayerId alice = new(NewPlayer());

        await Assert.ThrowsAsync<ArgumentException>("player", () => commands.SendToUserAsync(default, "invite"));
        await Assert.ThrowsAsync<ArgumentException>("player", () => commands.SendToUserAsync(new PlayerId(""), "invite"));
        await Assert.ThrowsAsync<ArgumentException>("player", () => commands.SendToUserAsync(new PlayerId(new string('a', 257)), "invite"));
        await Assert.ThrowsAsync<ArgumentException>("player", () => commands.SendToUserAsync(PlayerId.Server, "invite"));
        await Assert.ThrowsAsync<ArgumentException>("name", () => commands.SendToUserAsync(alice, ""));
        await Assert.ThrowsAsync<ArgumentException>("name", () => commands.SendToUserAsync(alice, "$presence"));
        Assert.Throws<ArgumentException>("player", () => commands.PostToUser(PlayerId.Server, "invite"));
        Assert.Throws<ArgumentException>("name", () => commands.PostToUser(alice, "$closed"));

        // Any character, up to 256 of them, may be a player id.
        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId("ü/ ?#" + new string('a', 251)), "invite"));

        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commands.SendToUserAsync(alice, "invite", cancellationToken: canceled.Token));
    }

    [Fact]
    public void An_app_cannot_name_a_room_type_of_the_framework()
    {
        Assert.Throws<ArgumentException>(() => new RoomTypeAttribute("$user"));
        Assert.Throws<ArgumentException>(() => new RoomTypeAttribute("user", reserved: true));
        Assert.Equal("$user", new RoomTypeAttribute("$user", reserved: true).Name);
        Assert.Equal("$user", RoomTypeInfo.For(typeof(UserChannelGrain)).RoomType);
    }

    [Fact]
    public void The_user_channel_keeps_less_than_a_room_unless_the_app_says_otherwise()
    {
        RoomOptions Options(Action<GrainWireSiloBuilder>? configure)
        {
            using IHost host = Host.CreateDefaultBuilder().UseOrleans(silo => silo.UseLocalhostClustering().AddGrainWire(configure)).Build();
            return host.Services.GetRequiredService<IOptionsMonitor<RoomOptions>>().Get(UserChannel.RoomType);
        }

        RoomOptions defaults = Options(null);
        Assert.Equal((100, 64 * 1024L, TimeSpan.FromDays(7)), (defaults.History.MaxEvents, defaults.History.MaxBytes, defaults.History.MaxAge));
        Assert.Null(defaults.StorageProvider);

        RoomOptions all = Options(gw => gw.ConfigureAllRooms(o => o.History.MaxEvents = 5000));
        Assert.Equal((5000, 64 * 1024L), (all.History.MaxEvents, all.History.MaxBytes));

        RoomOptions own = Options(gw => gw.ConfigureUserChannels(o =>
        {
            o.StorageProvider = "notices";
            o.History.MaxAge = null;
        }));
        Assert.Equal(("notices", (TimeSpan?)null, 100), (own.StorageProvider, own.History.MaxAge, own.History.MaxEvents));

        // Other rooms keep their own defaults.
        using IHost plain = Host.CreateDefaultBuilder().UseOrleans(silo => silo.UseLocalhostClustering().AddGrainWire()).Build();
        RoomOptions counter = plain.Services.GetRequiredService<IOptionsMonitor<RoomOptions>>().Get("counter");
        Assert.Equal(new RoomOptions().History.MaxEvents, counter.History.MaxEvents);
    }
}

/// <summary>A test cluster whose user channel has a storage provider and a short grace period.</summary>
public sealed class StoredUserChannelFixture : IAsyncLifetime
{
    public TestCluster Cluster { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        TestClusterBuilder builder = new(1);
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        Cluster = builder.Build();
        await Cluster.DeployAsync();
    }

    public async Task DisposeAsync() => await Cluster.DisposeAsync();

    private sealed class SiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            TestSilo.Configure(siloBuilder);
            siloBuilder.Services.Configure<RoomOptions>(UserChannel.RoomType, o =>
            {
                o.StorageProvider = TestSilo.Storage;
                o.GracePeriod = TimeSpan.FromMilliseconds(300);
            });
        }
    }
}

/// <summary>Notices for users who have nothing open, kept by a user channel with storage.</summary>
public class StoredUserChannelTests(StoredUserChannelFixture fixture) : IClassFixture<StoredUserChannelFixture>
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private IRoomCommands Commands() => new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());

    private static string NewPlayer() => "user-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_kept_notice_for_a_user_who_never_came_creates_their_channel_and_waits_for_them()
    {
        FakeGateway gateway = NewGateway();
        string dave = NewPlayer();
        IRoomCommands commands = Commands();

        // A notice that is not kept still creates nothing.
        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(dave), "typing"));
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(dave), "invite", new { game = "g1" }, keep: true));
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(dave), "invite", new { game = "g2" }, keep: true));

        // The channel exists: Dave's first join is a join, and its catch-up from the start carries both notices.
        RoomReply joined = await gateway.Join(UserChannel.For(dave), dave, "d1", history: 0);
        Assert.Equal(Wire.Codes.Joined, joined.Code);
        Assert.Equal(2, joined.Snapshot!.History);
        Assert.Equal([("invite", 1L), ("invite", 2L)], joined.Snapshot.Missed!.Select(e => (e.Type, e.History)));
        Assert.False(joined.Snapshot.Gap);

        // Paging reads them too.
        KeptPage page = (await gateway.History(UserChannel.For(dave), dave)).Page!;
        Assert.Equal([("invite", 1L), ("invite", 2L)], page.Events.Select(e => (e.Type, e.History)));
        Assert.Equal("g2", FakeGateway.ReadJson(page.Events[1].Data).GetProperty("game").GetString());
    }

    [Fact]
    public async Task A_user_whose_grace_period_ended_catches_up_on_what_was_kept_when_they_come_back()
    {
        FakeGateway gateway = NewGateway();
        string alice = NewPlayer();
        RoomAddress channel = UserChannel.For(alice);
        IRoomCommands commands = Commands();
        RoomReply first = await gateway.Join(channel, alice, "a1");
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }, keep: true));
        await gateway.WaitFor("a1", e => e.Any(d => d.Type == "invite"));

        // She goes away for longer than the grace period: she is no member any more.
        await gateway.Detach(channel, "a1");
        await Task.Delay(1200);   // the grace period is 300 ms

        Assert.Equal(UserNoticeOutcome.Dropped, await commands.SendToUserAsync(new PlayerId(alice), "typing"));
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(alice), "invite", new { game = "g2" }, keep: true));

        // Her client comes back with its place, after the first notice: the second one is caught up.
        RoomReply back = await gateway.Join(channel, alice, "a1", generation: 2, incarnation: first.Incarnation, history: 1);
        Assert.Equal(first.Incarnation, back.Incarnation);
        KeptEvent missed = Assert.Single(back.Snapshot!.Missed!);
        Assert.Equal(("invite", 2L), (missed.Type, missed.History));
        Assert.Equal("g2", FakeGateway.ReadJson(missed.Data).GetProperty("game").GetString());
    }

    [Fact]
    public async Task A_kept_notice_whose_save_fails_is_reported_not_committed_across_orleans_and_is_not_kept()
    {
        FakeGateway gateway = NewGateway();
        string erin = NewPlayer();
        IRoomCommands commands = new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());

        // The save fails before anything is written: storage is read back without the notice.
        SharedTestStorage.FailRecordWrites[erin] = true;
        try
        {
            await Assert.ThrowsAsync<RoomNotCommittedException>(() => commands.SendToUserAsync(new PlayerId(erin), "invite", new { game = "g1" }, keep: true));
        }
        finally
        {
            SharedTestStorage.FailRecordWrites.TryRemove(erin, out _);
        }

        // Nothing was kept, and sending it again keeps it once.
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(erin), "invite", new { game = "g1" }, keep: true));
        RoomReply joined = await gateway.Join(UserChannel.For(erin), erin, "e1", history: 0);
        KeptEvent kept = Assert.Single(joined.Snapshot!.Missed!);
        Assert.Equal(1L, kept.History);
    }

    [Fact]
    public async Task A_kept_notice_whose_save_may_have_been_written_is_reported_unknown_and_not_as_a_rollback()
    {
        FakeGateway gateway = NewGateway();
        string frank = NewPlayer();
        IRoomCommands commands = new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());
        Assert.Equal(UserNoticeOutcome.Kept, await commands.SendToUserAsync(new PlayerId(frank), "invite", new { game = "g1" }, keep: true));

        // The write is saved and then reported as failed, as after a timeout: the outcome cannot be called a rollback.
        SharedTestStorage.FailAfterRecordWrites[frank] = true;
        try
        {
            await Assert.ThrowsAsync<RoomOutcomeUnknownException>(() => commands.SendToUserAsync(new PlayerId(frank), "invite", new { game = "g2" }, keep: true));
        }
        finally
        {
            SharedTestStorage.FailAfterRecordWrites.TryRemove(frank, out _);
        }

        // Storage has it after all: a caller that took the exception for a rollback and sent it again would keep it twice.
        RoomReply joined = await gateway.Join(UserChannel.For(frank), frank, "f1", history: 0);
        Assert.Equal(["g1", "g2"], joined.Snapshot!.Missed!.Select(e => FakeGateway.ReadJson(e.Data).GetProperty("game").GetString()));
    }
}
