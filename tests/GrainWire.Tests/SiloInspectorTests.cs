using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.GrainDirectory;
using Orleans.Metadata;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>Two silos and an Orleans client of their own, for the grain each silo answers with.</summary>
public sealed class InspectorClusterFixture : IAsyncLifetime
{
    public TestClusterInfo Info { get; } = new();
    public TestNode SiloA { get; private set; } = null!;
    public TestNode SiloB { get; private set; } = null!;
    public TestNode Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        SiloA = await TestNode.StartSiloOnly(Info, primary: true);
        SiloB = await TestNode.StartSiloOnly(Info, primary: false);
        Client = await TestNode.StartGatewayOnly(Info);
    }

    public async Task DisposeAsync()
    {
        await Client.DisposeAsync();
        await SiloB.DisposeAsync();
        await SiloA.DisposeAsync();
    }
}

/// <summary>
/// The grain of each silo that answers for the rooms in its table. The summaries the tests list are made by hand and
/// put in a silo's table, so that a test knows exactly which rooms each silo has.
/// </summary>
public sealed class SiloInspectorTests(InspectorClusterFixture fixture) : IClassFixture<InspectorClusterFixture>
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    private static SiloAddress AddressOf(TestNode node) => node.App.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    private static RoomTable TableOf(TestNode node) => node.App.Services.GetRequiredService<RoomTable>();

    private static ISiloInspectorGrain Inspector(TestNode from, SiloAddress silo) =>
        from.Grains.GetGrain<ISiloInspectorGrain>(silo.ToParsableString());

    private static RoomSummary Summary(string type, string id) =>
        new(new FakeGrainContext(new RoomAddress(type, id).ToGrainId()), type, stored: false, DateTimeOffset.UtcNow.UtcTicks);

    [Fact]
    public async Task Each_inspector_answers_for_its_own_silo()
    {
        string tag = Guid.NewGuid().ToString("N")[..8];
        RoomSummary onA = Summary("counter", $"on-a-{tag}");
        onA.Online = 2;
        RoomSummary onB = Summary("counter", $"on-b-{tag}");
        TableOf(fixture.SiloA).Add(onA);
        TableOf(fixture.SiloB).Add(onB);
        try
        {
            (SiloAddress Silo, RoomSummary Room)[] silos = [(AddressOf(fixture.SiloA), onA), (AddressOf(fixture.SiloB), onB)];
            foreach (TestNode from in new[] { fixture.SiloA, fixture.SiloB, fixture.Client })
            {
                foreach ((SiloAddress silo, RoomSummary room) in silos)
                {
                    SiloRooms rooms = await Inspector(from, silo).Rooms(new RoomQuery(null, tag, false, RoomSort.Attention, 100)).WaitAsync(s_wait);
                    Assert.Equal(silo, rooms.Silo);
                    RoomRow row = Assert.Single(rooms.Rooms);
                    Assert.Equal((room.RoomId, silo), (row.Id, row.Silo));
                    Assert.Equal(1, rooms.Matched);

                    SiloOverview overview = await Inspector(from, silo).Overview().WaitAsync(s_wait);
                    Assert.Equal(silo, overview.Silo);
                    Assert.Contains(overview.Types, type => type.Type == "counter" && type.Rooms >= 1);
                    Assert.Equal(TableOf(silo == silos[0].Silo ? fixture.SiloA : fixture.SiloB).Commands, overview.Commands);

                    SiloProblems problems = await Inspector(from, silo).Problems(null, 10).WaitAsync(s_wait);
                    Assert.Equal(silo, problems.Silo);
                }
            }
        }
        finally
        {
            TableOf(fixture.SiloA).Remove(onA);
            TableOf(fixture.SiloB).Remove(onB);
        }
    }

    [Fact]
    public async Task The_list_is_cut_to_the_limit_and_says_how_many_matched()
    {
        string type = "cut-" + Guid.NewGuid().ToString("N")[..8];
        RoomSummary[] rooms = [.. Enumerable.Range(0, 7).Select(i => Summary(type, $"r{i}"))];
        for (int i = 0; i < rooms.Length; i++)
        {
            rooms[i].Members = i;
            rooms[i].Online = 1;
            TableOf(fixture.SiloA).Add(rooms[i]);
        }

        try
        {
            ISiloInspectorGrain inspector = Inspector(fixture.Client, AddressOf(fixture.SiloA));
            SiloRooms answer = await inspector.Rooms(new RoomQuery(type, null, false, RoomSort.Members, 3)).WaitAsync(s_wait);
            Assert.Equal(["r6", "r5", "r4"], answer.Rooms.Select(row => row.Id));
            Assert.Equal(7, answer.Matched);

            SiloRooms clamped = await inspector.Rooms(new RoomQuery(type, null, false, RoomSort.Members, 0)).WaitAsync(s_wait);
            Assert.Equal(["r6"], clamped.Rooms.Select(row => row.Id));
            Assert.Equal(7, clamped.Matched);

            SiloOverview overview = await inspector.Overview().WaitAsync(s_wait);
            Assert.Equal(new TypeCount(type, 7, 7), Assert.Single(overview.Types, count => count.Type == type));
        }
        finally
        {
            foreach (RoomSummary room in rooms)
            {
                TableOf(fixture.SiloA).Remove(room);
            }
        }
    }

    [Fact]
    public async Task A_silo_names_the_active_silos_it_knows()
    {
        SiloAddress a = AddressOf(fixture.SiloA);
        SiloAddress b = AddressOf(fixture.SiloB);
        foreach (SiloAddress silo in new[] { a, b })
        {
            SiloOverview overview = await Inspector(fixture.Client, silo).Overview().WaitAsync(s_wait);
            Assert.Contains(new PeerSilo(a, HasRooms: true, HasInspector: true), overview.Peers);
            Assert.Contains(new PeerSilo(b, HasRooms: true, HasInspector: true), overview.Peers);
            Assert.DoesNotContain(overview.Peers, peer => peer.Silo.IsClient);
        }
    }

    [Fact]
    public async Task A_silo_that_is_gone_has_no_inspector()
    {
        TestNode gone = await TestNode.StartSiloOnly(fixture.Info, primary: false);
        SiloAddress address = AddressOf(gone);
        try
        {
            SiloOverview overview = await Inspector(fixture.SiloA, address).Overview().WaitAsync(s_wait);
            Assert.Equal(address, overview.Silo);
        }
        finally
        {
            await gone.DisposeAsync();
        }

        IClusterMembershipService membership = fixture.SiloA.App.Services.GetRequiredService<IClusterMembershipService>();
        await Until(() => membership.CurrentSnapshot.GetSiloStatus(address) == SiloStatus.Dead, "the stopped silo to be declared dead");

        foreach (TestNode from in new[] { fixture.SiloA, fixture.SiloB, fixture.Client })
        {
            OrleansException refused = await Assert.ThrowsAnyAsync<OrleansException>(() => Inspector(from, address).Overview().WaitAsync(s_wait));
            Assert.Contains(address.ToParsableString(), refused.Message, StringComparison.Ordinal);
        }

        SiloOverview remaining = await Inspector(fixture.Client, AddressOf(fixture.SiloA)).Overview().WaitAsync(s_wait);
        Assert.DoesNotContain(remaining.Peers, peer => peer.Silo.Equals(address));
    }

    [Fact]
    public async Task Asking_for_an_inspector_never_asks_another_silo_where_it_is()
    {
        SiloAddress a = AddressOf(fixture.SiloA);
        GrainId id = GrainId.Create(SiloInspectorGrain.GrainType, a.ToParsableString());

        // The inspector is active on silo A, yet its directory knows of no activation and says so at once.
        await Inspector(fixture.Client, a).Overview().WaitAsync(s_wait);
        foreach (TestNode silo in new[] { fixture.SiloA, fixture.SiloB })
        {
            IGrainDirectory directory = silo.App.Services.GetRequiredKeyedService<IGrainDirectory>(InspectorDirectory.Name);
            Assert.IsType<InspectorDirectory>(directory);
            Task<GrainAddress?> lookup = directory.Lookup(id);
            Assert.True(lookup.IsCompletedSuccessfully);
            Assert.Null(await lookup);

            GrainAddress address = new() { GrainId = id, SiloAddress = a, ActivationId = ActivationId.NewId() };
            GrainAddress previous = new() { GrainId = id, SiloAddress = AddressOf(fixture.SiloB), ActivationId = ActivationId.NewId() };
            Assert.Same(address, await directory.Register(address));
            Assert.Same(address, await directory.Register(address, previous));
            Assert.Null(await directory.Lookup(id));
        }

        // The grain's type is bound to that directory by name, in the manifest every silo and client reads.
        ClusterManifest manifest = fixture.Client.App.Services.GetRequiredService<IClusterManifestProvider>().Current;
        foreach (SiloAddress silo in new[] { a, AddressOf(fixture.SiloB) })
        {
            GrainProperties properties = manifest.Silos[silo].Grains[SiloInspectorGrain.GrainType];
            Assert.Equal(InspectorDirectory.Name, properties.Properties[WellKnownGrainTypeProperties.GrainDirectory]);
            Assert.Equal(nameof(SiloKeyedPlacement), properties.Properties[WellKnownGrainTypeProperties.PlacementStrategy]);
        }
    }
}
