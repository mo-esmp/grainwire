using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.GrainDirectory;
using Orleans.Metadata;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// Two silos and an Orleans client of their own, for the grain each silo answers with. It is ready once each silo sees
/// the other as active, with the inspector in its manifest: a silo places an inspector only on a silo it knows so, and
/// the client asks through either silo.
/// </summary>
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
        await UntilAllSee(SiloAddress(SiloA), SiloAddress(SiloB));
    }

    public static SiloAddress SiloAddress(TestNode node) => node.App.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    /// <summary>Waits until both silos see each of <paramref name="silos"/> as active, with the inspector in their manifests.</summary>
    public Task UntilAllSee(params SiloAddress[] silos) =>
        Until(() => silos.All(silo => Sees(SiloA, silo) && Sees(SiloB, silo)), "every silo to see the others active with their inspectors");

    /// <summary>Waits until both silos know <paramref name="silo"/> is dead: no asker's silo then places on it.</summary>
    public Task UntilAllSeeDead(SiloAddress silo) =>
        Until(() => IsDead(SiloA, silo) && IsDead(SiloB, silo), "every silo to see the stopped silo dead");

    /// <summary>Whether <paramref name="node"/>'s silo knows <paramref name="silo"/> as active, and has its manifest with the inspector.</summary>
    public static bool Sees(TestNode node, SiloAddress silo) =>
        node.App.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.GetSiloStatus(silo) == SiloStatus.Active
        && node.App.Services.GetRequiredService<IClusterManifestProvider>().Current.Silos.TryGetValue(silo, out GrainManifest? manifest)
        && manifest.Grains.ContainsKey(SiloInspectorGrain.GrainType);

    private static bool IsDead(TestNode node, SiloAddress silo) =>
        node.App.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.GetSiloStatus(silo) == SiloStatus.Dead;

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

    private static SiloAddress AddressOf(TestNode node) => InspectorClusterFixture.SiloAddress(node);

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
        await fixture.UntilAllSee(a, b);
        foreach (SiloAddress silo in new[] { a, b })
        {
            SiloOverview overview = await Inspector(fixture.Client, silo).Overview().WaitAsync(s_wait);
            Assert.Contains(new PeerSilo(a, HasRooms: true, HasInspector: true), overview.Peers);
            Assert.Contains(new PeerSilo(b, HasRooms: true, HasInspector: true), overview.Peers);
            Assert.DoesNotContain(overview.Peers, peer => peer.Silo.IsClient);
        }
    }

    [Fact]
    public async Task Problems_are_the_latest_of_a_type_cut_to_1_to_200_and_say_how_many_matched()
    {
        string many = "many-" + Guid.NewGuid().ToString("N")[..8];
        string few = "few-" + Guid.NewGuid().ToString("N")[..8];
        ProblemLog log = fixture.SiloB.App.Services.GetRequiredService<ProblemLog>();
        DateTimeOffset start = DateTimeOffset.UtcNow;

        // 225 of one type, over 25 rooms because a silo keeps at most 10 of one room; then 3 of another, the newest.
        for (int i = 0; i < 225; i++)
        {
            log.Add(RoomProblem.Create(start.AddMilliseconds(i), ProblemKind.Command, many, $"r{i % 25}", "inc", "move", "alice",
                new InvalidOperationException($"failure {i}")));
        }

        for (int i = 0; i < 3; i++)
        {
            log.Add(RoomProblem.Create(start.AddSeconds(1 + i), ProblemKind.Save, few, "room", null, "save", null,
                new IOException($"disk {i}")));
        }

        ISiloInspectorGrain inspector = Inspector(fixture.Client, AddressOf(fixture.SiloB));

        SiloProblems capped = await inspector.Problems(many, 1_000).WaitAsync(s_wait);
        Assert.Equal((RoomOrder.MaxProblems, 225), (capped.Problems.Count, capped.Matched));
        Assert.All(capped.Problems, problem => Assert.Equal(many, problem.RoomType));
        Assert.Equal("failure 224", capped.Problems[0].Message);

        SiloProblems one = await inspector.Problems(many, 0).WaitAsync(s_wait);
        RoomProblem latest = Assert.Single(one.Problems);
        Assert.Equal(225, one.Matched);
        Assert.Equal((ProblemKind.Command, "r24", "inc", "move", "alice", typeof(InvalidOperationException).FullName),
            (latest.Kind, latest.RoomId, latest.Incarnation, latest.Name, latest.Player, latest.ExceptionType));
        Assert.Equal(start.AddMilliseconds(224), latest.At);

        SiloProblems other = await inspector.Problems(few, 5).WaitAsync(s_wait);
        Assert.Equal(["disk 2", "disk 1", "disk 0"], other.Problems.Select(problem => problem.Message));
        Assert.Equal(3, other.Matched);
        Assert.Equal(AddressOf(fixture.SiloB), other.Silo);

        SiloProblems all = await inspector.Problems(null, 4).WaitAsync(s_wait);
        Assert.Equal(["disk 2", "disk 1", "disk 0", "failure 224"], all.Problems.Select(problem => problem.Message));
        Assert.True(all.Matched >= 228);

        // Silo A keeps none of them.
        SiloProblems elsewhere = await Inspector(fixture.Client, AddressOf(fixture.SiloA)).Problems(many, 10).WaitAsync(s_wait);
        Assert.Equal((0, 0), (elsewhere.Problems.Count, elsewhere.Matched));
    }

    [Fact]
    public async Task A_silo_that_adds_GrainWire_twice_starts_and_its_inspector_answers()
    {
        TestClusterInfo cluster = new();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(cluster.PrimarySiloPort, Ports.Next(), null, cluster.ClusterId, cluster.ClusterId);
            silo.AddGrainWire();
            silo.AddGrainWire();
        });
        using IHost host = builder.Build();
        await host.StartAsync().WaitAsync(s_wait);
        try
        {
            SiloAddress silo = host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;
            SiloOverview overview = await host.Services.GetRequiredService<IGrainFactory>()
                .GetGrain<ISiloInspectorGrain>(silo.ToParsableString()).Overview().WaitAsync(s_wait);
            Assert.Equal(silo, overview.Silo);
            Assert.Equal(new PeerSilo(silo, HasRooms: true, HasInspector: true), Assert.Single(overview.Peers));
        }
        finally
        {
            await host.StopAsync().WaitAsync(s_wait);
        }
    }

    [Fact]
    public async Task A_silo_that_hosts_a_room_without_AddGrainWire_starts_serves_the_room_and_is_reported_as_not_answering()
    {
        TestClusterInfo cluster = new();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.UseOrleans(silo => silo.UseLocalhostClustering(cluster.PrimarySiloPort, Ports.Next(), null, cluster.ClusterId, cluster.ClusterId));
        using IHost host = builder.Build();
        await host.StartAsync().WaitAsync(s_wait);
        try
        {
            IGrainFactory grains = host.Services.GetRequiredService<IGrainFactory>();
            SiloAddress silo = host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

            FakeGateway gateway = new(grains);
            RoomAddress room = Rooms.New("counter");
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1").WaitAsync(s_wait)).Status);
            RoomReply added = await gateway.Command(room, "alice", "a1", "add", new AddRequest(3)).WaitAsync(s_wait);
            Assert.Equal(ReplyStatus.Ok, added.Status);
            Assert.Equal(3, FakeGateway.Read<int>(added.Data));

            // Its manifest names the inspector, whose directory and placement only AddGrainWire registers: a question
            // fails at once, and is not left waiting.
            KeyNotFoundException refused = await Assert.ThrowsAsync<KeyNotFoundException>(
                () => grains.GetGrain<ISiloInspectorGrain>(silo.ToParsableString()).Overview().WaitAsync(s_wait));
            Assert.Contains(SiloInspectorGrain.GrainType.ToString(), refused.Message, StringComparison.Ordinal);

            // So it is asked, and named as not answering. Its clock never moves: it is named for failing, never for the limit.
            ClusterSilos silos = new(grains, host.Services.GetRequiredService<IClusterManifestProvider>());
            Assert.Equal(new PeerSilo(silo, HasRooms: true, HasInspector: true), Assert.Single(silos.Known()));
            ClusterInspector inspector = new(silos) { Time = new StoppedClock() };
            ClusterOverview overview = await inspector.OverviewAsync(CancellationToken.None).WaitAsync(s_wait);
            Assert.Empty(overview.Silos);
            Assert.Equal([silo], overview.Missing.NoAnswer);
            Assert.Empty(overview.Missing.OlderVersion);

            ClusterRoom look = await inspector.RoomAsync(room.Type, room.Id, CancellationToken.None).WaitAsync(s_wait);
            Assert.Null(look.Details);
            Assert.Equal([silo], look.Missing.NoAnswer);

            // The room still works after the questions.
            RoomReply again = await gateway.Command(room, "alice", "a1", "add", new AddRequest(2)).WaitAsync(s_wait);
            Assert.Equal(5, FakeGateway.Read<int>(again.Data));
        }
        finally
        {
            await host.StopAsync().WaitAsync(s_wait);
        }
    }

    [Fact]
    public async Task A_silo_that_is_gone_has_no_inspector()
    {
        TestNode gone = await TestNode.StartSiloOnly(fixture.Info, primary: false);
        SiloAddress address = AddressOf(gone);
        try
        {
            await fixture.UntilAllSee(address);
            SiloOverview overview = await Inspector(fixture.SiloA, address).Overview().WaitAsync(s_wait);
            Assert.Equal(address, overview.Silo);
        }
        finally
        {
            await gone.DisposeAsync();
        }

        // The client asks through silo A or silo B: both must know.
        await fixture.UntilAllSeeDead(address);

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

    /// <summary>A clock that never moves: a timer made from it never fires.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override long GetTimestamp() => 0;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NeverTimer();

        private sealed class NeverTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
