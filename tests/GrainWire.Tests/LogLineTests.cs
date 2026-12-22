using System.Collections.Concurrent;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests;

/// <summary>
/// A room that fails in every way a log line is about, each time with its own id in the exception's text, as an
/// exception of Orleans or of an app may have it.
/// </summary>
[RoomType(LeakyRoom.Type)]
public sealed class LeakyRoom : CounterRoomBase
{
    public const string Type = "leaky";

    /// <summary>Room ids whose activation throws.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailActivations = new();

    /// <summary>Room ids whose snapshot throws.</summary>
    public static readonly ConcurrentDictionary<string, bool> FailSnapshots = new();

    public override Task OnActivateAsync(CancellationToken cancellationToken) =>
        FailActivations.ContainsKey(RoomId)
            ? throw new InvalidOperationException($"Could not activate gw-room-{RoomType}/{RoomId}.")
            : base.OnActivateAsync(cancellationToken);

    protected override object? GetSnapshot(PlayerId viewer) =>
        FailSnapshots.ContainsKey(RoomId) ? throw new InvalidOperationException($"No snapshot for {RoomId}.") : base.GetSnapshot(viewer);

    [OnMessage("throw")]
    public void Throw(PlayerId player) => throw new InvalidOperationException($"Room {RoomType}/{RoomId} broke.");

    // A payload read in the handler, not declared, so that one it cannot read is logged.
    protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) =>
        name == "read" ? Task.FromResult<object?>(data.As<AddRequest>()!.Amount) : base.OnCommand(name, player, data);
}

/// <summary>A silo with a gateway whose rooms of type "leaky" are stored, and every GrainWire line kept.</summary>
public sealed class LeakyNodeFixture : IAsyncLifetime
{
    public TestNode Node { get; private set; } = null!;

    public LogCapture Log { get; } = new("GrainWire");

    public LogCapture OrleansLog { get; } = new("Orleans");

    internal LogIds LogIds => Node.App.Services.GetRequiredService<LogIds>();

    public async Task InitializeAsync() => Node = await TestNode.StartSiloWithGateway(
        new TestClusterInfo(),
        primary: true,
        options => options.MaxOutgoingBytes = 64 * 1024,
        services =>
        {
            Log.AddTo(services);
            OrleansLog.AddTo(services);
            services.Configure<RoomOptions>(LeakyRoom.Type, o => o.StorageProvider = TestSilo.Storage);
        });

    public async Task DisposeAsync() => await Node.DisposeAsync();
}

/// <summary>
/// What the log lines of a room and of the gateway write when they fail, with the ids hidden as by default: the
/// room's type and the value that stands for its id, never the id, whether in the text, a property or the exception.
/// </summary>
public sealed class LogLineTests(LeakyNodeFixture fixture) : IClassFixture<LeakyNodeFixture>
{
    [Fact]
    public async Task A_handler_that_throws_with_the_id_in_its_text_is_logged_with_the_value_alone()
    {
        RoomAddress room = await Opened();

        Assert.Equal(ReplyStatus.Error, (await Gateway().Command(room, "alice", "a1", "throw")).Status);

        LogEntry line = await Line(room, LogLevel.Error, "throw failed in room");
        Assert.IsType<RedactedException>(line.Exception);
        Assert.Contains($"Room {room.Type}/{fixture.LogIds.Room(room)} broke.", line.Exception!.Message, StringComparison.Ordinal);
        AssertNoId(room);
    }

    [Fact]
    public async Task A_snapshot_that_fails_is_logged_with_the_value_alone()
    {
        RoomAddress room = await Opened();
        LeakyRoom.FailSnapshots[room.Id] = true;

        await Assert.ThrowsAnyAsync<Exception>(() => Gateway().Join(room, "bob", "b1", create: false));

        await Line(room, LogLevel.Error, "GetSnapshot failed");
        AssertNoId(room);
    }

    [Fact]
    public async Task A_save_that_fails_is_logged_with_the_value_alone()
    {
        RoomAddress room = await Opened();
        SharedTestStorage.FailWrites[room.Id] = true;
        SharedTestStorage.NameGrainInFailures[room.Id] = true;
        try
        {
            Assert.NotEqual(ReplyStatus.Ok, (await Gateway().Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
        }
        finally
        {
            SharedTestStorage.FailWrites.TryRemove(room.Id, out _);
            SharedTestStorage.NameGrainInFailures.TryRemove(room.Id, out _);
        }

        await Line(room, LogLevel.Error, "could not save");
        AssertNoId(room);

        // What GrainWire cannot hide: Orleans' own line for the same failure.
        Assert.Contains(fixture.Log.Entries(), e => e.Category == typeof(SharedTestStorage).FullName && e.Message.Contains(room.Id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_block_of_remembered_commands_whose_write_fails_with_the_grain_in_the_exception_is_logged_with_the_value_alone()
    {
        RoomAddress room = await Opened();
        SharedTestStorage.NameGrainInFailures[room.Id] = true;
        SharedTestStorage.FailDedupBlockWrites[room.Id] = true;
        try
        {
            // The open block holds 128 commands: the 129th is the first that would seal it.
            for (int i = 0; i <= CommandDedupLog.BlockCommands; i++)
            {
                Assert.Equal(ReplyStatus.Ok, (await Gateway().Command(room, "alice", "a1", "touch", commandId: $"c{i}")).Status);
            }
        }
        finally
        {
            SharedTestStorage.FailDedupBlockWrites.TryRemove(room.Id, out _);
            SharedTestStorage.NameGrainInFailures.TryRemove(room.Id, out _);
        }

        LogEntry line = await Line(room, LogLevel.Warning, "A block of remembered commands (0)");
        Assert.Equal(typeof(IOException).FullName, line.ExceptionType);
        Assert.Contains($"gw-room-{room.Type}/{fixture.LogIds.Room(room)}", line.Exception!.Message, StringComparison.Ordinal);
        AssertNoId(room);
    }

    [Fact]
    public async Task A_payload_the_room_cannot_read_is_logged_with_the_value_alone()
    {
        RoomAddress room = await Opened();

        Assert.Equal(ReplyStatus.Rejected, (await Gateway().Command(room, "alice", "a1", "read", "nonsense")).Status);

        await Line(room, LogLevel.Information, "rejected a payload it could not read");
        AssertNoId(room);
    }

    [Fact]
    public async Task A_call_from_the_gateway_to_a_room_that_cannot_start_is_logged_with_the_value_alone_in_the_exception_too()
    {
        RoomAddress room = Rooms.New(LeakyRoom.Type);
        LeakyRoom.FailActivations[room.Id] = true;
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");

        Assert.Equal("error", (await alice.Join(room.ToString())).Status());

        LogEntry line = await Line(room, LogLevel.Warning, "A call to room");
        Assert.Equal("GrainWire.Server.Internal.Gateway", line.Category);
        Assert.Contains($"gw-room-{room.Type}/{fixture.LogIds.Room(room)}", line.Exception!.ToString(), StringComparison.Ordinal);
        AssertNoId(room);
    }

    [Fact]
    public async Task A_message_too_large_for_a_connection_is_logged_with_the_value_alone()
    {
        RoomAddress room = Rooms.New(LeakyRoom.Type);
        await using TestClient alice = await TestClient.ConnectAsync(fixture.Node.MqttUrl, "alice");
        await alice.Join(room.ToString());

        Assert.True((await alice.Publish($"rooms/{room}/cmd/burst", """{"cmd":"big","noreply":true,"d":{"amount":1,"pad":70000}}""")).IsSuccess);

        LogEntry line = await Line(room, LogLevel.Error, "was not sent to");
        Assert.Equal(alice.ClientId, line.Property("ClientId"));
        AssertNoId(room);
    }

    private FakeGateway Gateway() => new(fixture.Node.Grains);

    private async Task<RoomAddress> Opened()
    {
        RoomAddress room = Rooms.New(LeakyRoom.Type);
        Assert.Equal(ReplyStatus.Ok, (await Gateway().Join(room, "alice", "a1")).Status);
        return room;
    }

    // The line of this room that says this, once it has been written: some are written after the reply.
    private async Task<LogEntry> Line(RoomAddress room, LogLevel level, string says)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            if (fixture.Log.Entries().FirstOrDefault(e => e.Level == level && e.Names(room, fixture.LogIds) && e.Message.Contains(says, StringComparison.Ordinal)) is { } line)
            {
                Assert.Equal($"{room.Type}/{fixture.LogIds.Room(room)}", $"{line.Property("RoomType")}/{line.Property("Room")}");
                return line;
            }

            Assert.True(DateTime.UtcNow < deadline, $"No {level} line of {room} says '{says}':\n" + string.Join("\n", fixture.Log.Entries().Select(e => e.Message)));
            await Task.Delay(20);
        }
    }

    // Nothing GrainWire wrote holds the id: not a line's text, not a property, not an exception's text. Orleans writes
    // a failed save itself, in the category of the storage provider, with the grain id; docs/security.md says so.
    private void AssertNoId(RoomAddress room)
    {
        List<LogEntry> leaks =
        [
            .. fixture.Log.Entries().Where(e => e.Category != typeof(SharedTestStorage).FullName
                && e.Everything().Contains(room.Id, StringComparison.Ordinal)),
        ];
        Assert.True(leaks.Count == 0, string.Join("\n---\n", leaks.Select(e => e.Category + "\n" + e.Everything())));
    }
}

/// <summary>What the options change, each on a cluster of its own.</summary>
public sealed class LogOptionsHostTests
{
    [Fact]
    public async Task With_raw_ids_a_line_writes_the_id_and_the_exception_as_it_was()
    {
        LogCapture log = new("GrainWire");
        await using TestNode node = await TestNode.StartSiloWithGateway(new TestClusterInfo(), primary: true, services: services =>
        {
            log.AddTo(services);
            services.Configure<GrainWireLogOptions>(o => o.RawIds = true);
        });
        RoomAddress room = Rooms.New(LeakyRoom.Type);
        FakeGateway gateway = new(node.Grains);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);

        Assert.Equal(ReplyStatus.Error, (await gateway.Command(room, "alice", "a1", "throw")).Status);

        LogEntry line = Assert.Single(log.Entries(), e => e.Message.Contains("throw failed in room", StringComparison.Ordinal));
        Assert.Contains($"room {room.Type}/{room.Id}.", line.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(line.Exception);
    }

    [Fact]
    public async Task A_standalone_gateway_names_a_room_by_the_same_value_as_the_silo_with_no_key_set()
    {
        TestClusterInfo info = new();
        LogCapture log = new("GrainWire.Server");
        await using TestNode silo = await TestNode.StartSiloOnly(info, primary: true);
        await using TestNode gateway = await TestNode.StartGatewayOnly(info, services: log.AddTo);
        RoomAddress room = Rooms.New(LeakyRoom.Type);
        LeakyRoom.FailActivations[room.Id] = true;
        await using TestClient alice = await TestClient.ConnectAsync(gateway.MqttUrl, "alice");

        Assert.Equal("error", (await alice.Join(room.ToString())).Status());

        LogIds siloIds = silo.App.Services.GetRequiredService<LogIds>();
        Assert.Contains(log.Entries(), e => e.Names(room, siloIds) && e.Message.Contains("A call to room", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries(), e => e.Everything().Contains(room.Id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_too_short_stops_the_host()
    {
        await Assert.ThrowsAnyAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => TestNode.StartSiloWithGateway(
            new TestClusterInfo(), primary: true, services: services => services.Configure<GrainWireLogOptions>(o => o.IdKey = new byte[16])));
    }
}
