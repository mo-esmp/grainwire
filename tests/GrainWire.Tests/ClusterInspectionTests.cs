using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests;

/// <summary>
/// Asking the silos of a real cluster, from one of its silos and from a host that is only an Orleans client, whose
/// manifest can be a minute old. Each test starts from two silos that see each other; one that starts a third stops it
/// again and waits until both see it dead.
/// </summary>
public sealed class ClusterInspectionTests(InspectorClusterFixture fixture) : IClassFixture<InspectorClusterFixture>
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    private static SiloAddress AddressOf(TestNode node) => InspectorClusterFixture.SiloAddress(node);

    private static RoomTable TableOf(TestNode node) => node.App.Services.GetRequiredService<RoomTable>();

    private static ClusterInspector InspectorOn(TestNode host) =>
        new(new ClusterSilos(host.Grains, host.App.Services.GetRequiredService<IClusterManifestProvider>()));

    private static RoomSummary Summary(string type, string id, int members) =>
        new(new FakeGrainContext(new RoomAddress(type, id).ToGrainId()), type, stored: false, DateTimeOffset.UtcNow.UtcTicks) { Members = members };

    private TestNode Host(string host) => host == "silo" ? fixture.SiloA : fixture.Client;

    [Theory]
    [InlineData("silo")]
    [InlineData("client")]
    public async Task The_rooms_of_two_silos_are_listed_by_each_host(string host)
    {
        string type = "listed-" + Guid.NewGuid().ToString("N")[..8];
        RoomSummary onA = Summary(type, "on-a", members: 1);
        RoomSummary onB = Summary(type, "on-b", members: 2);
        TableOf(fixture.SiloA).Add(onA);
        TableOf(fixture.SiloB).Add(onB);
        try
        {
            ClusterInspector inspector = InspectorOn(Host(host));
            ClusterRooms rooms = await inspector.RoomsAsync(new RoomQuery(type, null, false, RoomSort.Members, 100), CancellationToken.None).WaitAsync(s_wait);

            Assert.Equal([("on-b", AddressOf(fixture.SiloB)), ("on-a", AddressOf(fixture.SiloA))], rooms.Rooms.Select(row => (row.Id, row.Silo)));
            Assert.Equal(2, rooms.Matched);
            Assert.False(rooms.Missing.Any);

            // A room of its own, looked into on whichever silo it is active.
            RoomAddress counter = Rooms.New("counter");
            Assert.Equal(ReplyStatus.Ok, (await new FakeGateway(fixture.Client.Grains).Join(counter, "alice", "a1").WaitAsync(s_wait)).Status);
            SiloAddress hosting = TableOf(fixture.SiloA).TryGet(counter.ToGrainId(), out _) ? AddressOf(fixture.SiloA) : AddressOf(fixture.SiloB);
            ClusterRoom room = await inspector.RoomAsync(counter.Type, counter.Id, CancellationToken.None).WaitAsync(s_wait);
            Assert.Equal(hosting, room.Silo);
            Assert.Equal((counter.Id, hosting, LookOutcome.Ok), (room.Details?.Room.Id, room.Details?.Room.Silo, room.Details?.Outcome));

            ClusterRoom none = await inspector.RoomAsync(type, "nowhere", CancellationToken.None).WaitAsync(s_wait);
            Assert.Null(none.Details);
            Assert.Null(none.Silo);
            Assert.False(none.Missing.Any);
        }
        finally
        {
            TableOf(fixture.SiloA).Remove(onA);
            TableOf(fixture.SiloB).Remove(onB);
        }
    }

    [Fact]
    public async Task A_user_channel_is_found_by_its_type_and_the_player_id_whatever_its_characters()
    {
        // A player id is the authenticator's, so it can hold what no room id of an app may, and be longer.
        string mark = Guid.NewGuid().ToString("N");
        string player = $"Älice {mark}@example.com/" + new string('x', 140);
        RoomAddress channel = UserChannel.For(player);
        Assert.Equal(ReplyStatus.Ok, (await new FakeGateway(fixture.Client.Grains).Join(channel, player, "a1").WaitAsync(s_wait)).Status);
        ClusterInspector inspector = InspectorOn(fixture.Client);

        ClusterRoom room = await inspector.RoomAsync(UserChannel.RoomType, player, CancellationToken.None).WaitAsync(s_wait);
        Assert.Equal((player, LookOutcome.StateHidden), (room.Details?.Room.Id, room.Details?.Outcome));
        Assert.Equal([player], room.Details?.Members.Select(member => member.Player));

        ClusterRooms found = await inspector.RoomsAsync(new RoomQuery(UserChannel.RoomType, $"Älice {mark.ToUpperInvariant()}@EXAMPLE.com/", false, RoomSort.Attention, 100), CancellationToken.None)
            .WaitAsync(s_wait);
        Assert.Equal([player], found.Rooms.Select(row => row.Id));
    }

    [Fact]
    public async Task A_client_of_two_healthy_silos_reports_two_and_a_complete_answer()
    {
        ClusterOverview overview = await InspectorOn(fixture.Client).OverviewAsync(CancellationToken.None).WaitAsync(s_wait);

        Assert.Equal(
            new[] { AddressOf(fixture.SiloA), AddressOf(fixture.SiloB) }.Order(),
            overview.Silos.Select(silo => silo.Silo));
        Assert.False(overview.Missing.Any);

        ClusterProblems problems = await InspectorOn(fixture.Client).ProblemsAsync(null, 10, CancellationToken.None).WaitAsync(s_wait);
        Assert.False(problems.Missing.Any);
    }

    [Fact]
    public async Task A_silo_that_started_after_the_client_is_found()
    {
        string type = "late-" + Guid.NewGuid().ToString("N")[..8];
        TestNode late = await TestNode.StartSiloOnly(fixture.Info, primary: false);
        SiloAddress address = AddressOf(late);
        RoomSummary room = Summary(type, "on-late", members: 1);
        TableOf(late).Add(room);
        try
        {
            // The client's own manifest may not have it for a minute; the silos it asks know it once they see it.
            await fixture.UntilAllSee(address);
            ClusterInspector inspector = InspectorOn(fixture.Client);

            ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
            Assert.Contains(address, overview.Silos.Select(silo => silo.Silo));
            Assert.Equal(3, overview.Silos.Count);
            Assert.False(overview.Missing.Any);

            ClusterRooms rooms = await inspector.RoomsAsync(new RoomQuery(type, null, false, RoomSort.Members, 100), CancellationToken.None).WaitAsync(s_wait);
            Assert.Equal([("on-late", address)], rooms.Rooms.Select(row => (row.Id, row.Silo)));
        }
        finally
        {
            TableOf(late).Remove(room);
            await late.DisposeAsync();
            await fixture.UntilAllSeeDead(address);
        }
    }

    [Fact]
    public async Task A_stopped_silo_leaves_a_list_of_the_other()
    {
        string type = "stopped-" + Guid.NewGuid().ToString("N")[..8];
        TestNode stopped = await TestNode.StartSiloOnly(fixture.Info, primary: false);
        SiloAddress address = AddressOf(stopped);
        RoomSummary gone = Summary(type, "on-stopped", members: 5);
        RoomSummary stays = Summary(type, "on-a", members: 1);
        TableOf(stopped).Add(gone);
        TableOf(fixture.SiloA).Add(stays);
        bool running = true;
        try
        {
            await fixture.UntilAllSee(address);
            ClusterRooms before = await InspectorOn(fixture.Client).RoomsAsync(new RoomQuery(type, null, false, RoomSort.Members, 100), CancellationToken.None).WaitAsync(s_wait);
            Assert.Equal(["on-stopped", "on-a"], before.Rooms.Select(row => row.Id));

            await stopped.DisposeAsync();
            running = false;
            await fixture.UntilAllSeeDead(address);

            foreach (TestNode host in new[] { fixture.Client, fixture.SiloB })
            {
                ClusterRooms after = await InspectorOn(host).RoomsAsync(new RoomQuery(type, null, false, RoomSort.Members, 100), CancellationToken.None).WaitAsync(s_wait);
                Assert.Equal([("on-a", AddressOf(fixture.SiloA))], after.Rooms.Select(row => (row.Id, row.Silo)));
                Assert.Equal(1, after.Matched);
                Assert.False(after.Missing.Any);
            }
        }
        finally
        {
            TableOf(fixture.SiloA).Remove(stays);
            if (running)
            {
                await stopped.DisposeAsync();
                await fixture.UntilAllSeeDead(address);
            }
        }
    }
}
