using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.TestingHost;

namespace GrainWire.Tests;

/// <summary>
/// How command filters are registered and chained (<see cref="GrainWireSiloBuilder.AddCommandFilter{TFilter}()"/>),
/// without a cluster.
/// </summary>
public class CommandFilterRegistrationTests
{
    private static ServiceProvider Build(Action<GrainWireSiloBuilder> configure, Action<IServiceCollection>? services = null)
    {
        ServiceCollection collection = new();
        collection.AddOptions<RoomOptions>();
        services?.Invoke(collection);
        configure(new GrainWireSiloBuilder(collection));
        return collection.BuildServiceProvider();
    }

    private static RoomOptions OptionsOf(ServiceProvider services, string roomType) =>
        services.GetRequiredService<IOptionsMonitor<RoomOptions>>().Get(roomType);

    [Fact]
    public void Filters_run_in_the_order_they_were_added_whichever_way_and_a_type_added_twice_keeps_its_first_place()
    {
        using ServiceProvider services = Build(gw => gw
            .AddCommandFilter<InnerFilter>("chess")
            .AddCommandFilter<OuterFilter>()
            .AddCommandFilter<InnerFilter>()
            .AddCommandFilter<OuterFilter>("chess"));

        Assert.Equal([typeof(InnerFilter), typeof(OuterFilter)], OptionsOf(services, "chess").CommandFilterTypes);
        Assert.Equal([typeof(OuterFilter), typeof(InnerFilter)], OptionsOf(services, "chat").CommandFilterTypes);
        Assert.NotNull(OptionsOf(services, "chess").CommandChain);

        // The user channel is a room type too: it takes no commands, so its filters never run.
        Assert.Equal([typeof(OuterFilter), typeof(InnerFilter)], OptionsOf(services, UserChannel.RoomType).CommandFilterTypes);
    }

    [Fact]
    public void A_silo_with_no_filter_builds_its_room_options_as_before()
    {
        using ServiceProvider services = Build(gw => gw.ConfigureRoom("chess", o => o.MaxMembers = 2));

        Assert.Empty(services.GetServices<IPostConfigureOptions<RoomOptions>>());
        RoomOptions chess = OptionsOf(services, "chess");
        Assert.Null(chess.CommandFilterTypes);
        Assert.Null(chess.CommandChain);
    }

    [Fact]
    public void A_room_type_without_a_filter_has_no_chain_beside_one_that_has()
    {
        using ServiceProvider services = Build(gw => gw.AddCommandFilter<OuterFilter>("chess"));

        Assert.NotNull(OptionsOf(services, "chess").CommandChain);
        Assert.Null(OptionsOf(services, "chat").CommandChain);
    }

    [Fact]
    public async Task One_instance_of_a_filter_serves_every_room_type_and_the_apps_own_registration_wins()
    {
        CountingFilter own = new();
        using ServiceProvider services = Build(
            gw => gw.AddCommandFilter<CountingFilter>("chess").AddCommandFilter<CountingFilter>("chat"),
            collection => collection.AddSingleton(own));

        foreach (string roomType in new[] { "chess", "chat" })
        {
            Func<CommandContext, Task<object?>> chain = OptionsOf(services, roomType).CommandChain!;
            StubRoom room = new();
            Assert.Equal("handled", await chain(new CommandContext(room, new CommandRequest { Name = "move" }, handler: null, room.Scope)));
        }

        Assert.Equal(2, own.Calls);
    }

    [Fact]
    public async Task The_chain_enters_each_step_once_and_none_once_its_command_is_over()
    {
        using ServiceProvider services = Build(gw => gw.AddCommandFilter<CountingFilter>("chess"));
        Func<CommandContext, Task<object?>> chain = OptionsOf(services, "chess").CommandChain!;
        StubRoom room = new();
        CommandContext command = new(room, new CommandRequest { Name = "move" }, handler: null, room.Scope);

        Assert.False(command.MayHaveChangedState);
        Assert.Equal("handled", await chain(command));
        Assert.True(command.MayHaveChangedState);
        Assert.Null(command.Unfinished());

        // The same context cannot go through the chain again: every step has begun for it.
        InvalidOperationException twice = Assert.Throws<InvalidOperationException>(() => { _ = chain(command); });
        Assert.Contains("more than once", twice.Message, StringComparison.Ordinal);

        // Once the room has left the scope the command began in, the command is over, also for a context that never
        // went through the chain.
        CommandContext late = new(room, new CommandRequest { Name = "move" }, handler: null, room.Scope);
        room.Scope = new object();
        InvalidOperationException over = Assert.Throws<InvalidOperationException>(() => { _ = chain(late); });
        Assert.Contains("is over", over.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => late.Broadcast("late"));

        // And once the room has ended it, in whatever scope the room is.
        CommandContext ended = new(room, new CommandRequest { Name = "move" }, handler: null, room.Scope);
        ended.End();
        Assert.Contains("is over", Assert.Throws<InvalidOperationException>(() => { _ = chain(ended); }).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => ended.Broadcast("late"));
        Assert.Equal(1, room.Handled);
    }

    [Fact]
    public void A_filter_whose_service_is_missing_fails_when_its_room_types_options_are_built_and_stops_the_silo_at_startup()
    {
        using ServiceProvider services = Build(gw => gw.AddCommandFilter<DependentFilter>("filtered"));
        IOptionsMonitor<RoomOptions> options = services.GetRequiredService<IOptionsMonitor<RoomOptions>>();

        Assert.Throws<InvalidOperationException>(() => options.Get("filtered"));
        Assert.Null(options.Get("counter").CommandChain);

        // The validator builds the options of every room type of the silo when it starts.
        GrainTypeOptions grainTypes = new();
        grainTypes.Classes.Add(typeof(CounterRoom));
        grainTypes.Classes.Add(typeof(FilteredRoom));
        StartRecorder lifecycle = new();
        new RoomGrainValidator(Options.Create(grainTypes), options).Participate(lifecycle);
        ILifecycleObserver observer = Assert.Single(lifecycle.Observers);
        Assert.Throws<InvalidOperationException>(() => { _ = observer.OnStart(CancellationToken.None); });
    }

    /// <summary>Counts its calls and runs the rest.</summary>
    private sealed class CountingFilter : IRoomCommandFilter
    {
        private int _calls;

        public int Calls => _calls;

        public Task<object?> InvokeAsync(CommandContext command, Func<CommandContext, Task<object?>> next)
        {
            Interlocked.Increment(ref _calls);
            return next(command);
        }
    }

    /// <summary>A room with no step of its own, whose handler answers "handled".</summary>
    private sealed class StubRoom : ICommandRoom
    {
        public int Handled { get; private set; }

        public string RoomType => "chess";

        public string RoomId => "r1";

        public IRoomSerializer Serializer { get; } = new JsonRoomSerializer();

        public RoomMember? FindMember(PlayerId player) => null;

        public void Broadcast(string name, object? data, PlayerId? except, bool keep)
        {
        }

        public void SendTo(PlayerId player, string name, object? data, bool keep)
        {
        }

        public Task<object?> RunInnermostAsync(CommandContext command, Func<CommandContext, Task<object?>> handlerStep) => handlerStep(command);

        public Task<object?> RunHandlerAsync(CommandContext command)
        {
            Handled++;
            return Task.FromResult<object?>("handled");
        }

        public object Scope { get; set; } = new();

        public object? ActiveScope => Scope;
    }

    /// <summary>Keeps what subscribes to the silo's lifecycle, so that a test can start it.</summary>
    private sealed class StartRecorder : ISiloLifecycle
    {
        public List<ILifecycleObserver> Observers { get; } = [];

        public int HighestCompletedStage => 0;

        public int LowestStoppedStage => 0;

        public IDisposable Subscribe(string observerName, int stage, ILifecycleObserver observer)
        {
            Observers.Add(observer);
            return new Subscription();
        }

        private sealed class Subscription : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}

/// <summary>A test cluster whose silo has one command filter for every room type.</summary>
public sealed class FilteredClusterFixture : IAsyncLifetime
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
        public void Configure(ISiloBuilder siloBuilder) => TestSilo.Configure(siloBuilder, gw => gw.AddCommandFilter<OuterFilter>());
    }
}

/// <summary>A filter added for every room type, on a silo of its own.</summary>
public class CommandFilterForAllRoomsTests(FilteredClusterFixture fixture) : IClassFixture<FilteredClusterFixture>
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    [Fact]
    public async Task A_filter_for_every_room_type_runs_around_the_commands_of_any_room()
    {
        FakeGateway gateway = NewGateway();
        foreach (string type in new[] { "counter", "open", "pcounter" })
        {
            RoomAddress room = Rooms.New(type);
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
            RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(5));
            Assert.Equal(5, FakeGateway.Read<int>(reply.Data));
            Assert.Equal(["A:before:add:alice:owner::True:{\"amount\":5}", "A:after:5"], FilterScript.LogOf(room.Id));
        }
    }

    [Fact]
    public async Task A_notice_on_a_user_channel_is_no_command_and_runs_through_no_filter()
    {
        FakeGateway gateway = NewGateway();
        string alice = "user-" + Guid.NewGuid().ToString("N");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(UserChannel.For(alice), alice, "a1")).Status);

        IRoomCommands commands = new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());
        Assert.Equal(UserNoticeOutcome.Sent, await commands.SendToUserAsync(new PlayerId(alice), "invite", new { game = "g1" }));
        Assert.Equal("invite", (await gateway.WaitFor("a1", e => e.Count == 1)).Single().Type);
        Assert.Empty(FilterScript.LogOf(alice));
    }
}
