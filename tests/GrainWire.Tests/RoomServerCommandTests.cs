using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>Commands from server code (<see cref="IRoomCommands"/>), through the room pipeline with a fake gateway.</summary>
[Collection(ClusterCollection.Name)]
public class RoomServerCommandTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private IRoomCommands Commands() => new RoomCommands(fixture.Cluster.Client, new JsonRoomSerializer());

    /// <summary>A room with alice (owner, connection "a1") and bob (guest, connection "b1").</summary>
    private async Task<(FakeGateway Gateway, RoomAddress Room)> TwoPlayers(string type = "counter")
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false)).Status);
        return (gateway, room);
    }

    [Fact]
    public async Task A_server_command_runs_a_handler_that_allows_the_server_commits_and_reaches_the_members()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();

        RoomCommandResult result = await Commands().SendAsync(room, "server-add", new AddRequest(5));
        Assert.Equal(ReplyStatus.Ok, result.Status);
        Assert.Null(result.Code);
        Assert.Equal(5, result.Data.As<int>());

        foreach (string connection in new[] { "a1", "b1" })
        {
            List<Delivered> seen = await gateway.WaitFor(connection, e => e.Any(x => x.Type == "changed"));
            Delivered changed = seen.Single(x => x.Type == "changed");
            Assert.Equal(5, changed.Data.GetProperty("value").GetInt32());
            Assert.Equal("$server", changed.Data.GetProperty("by").GetString());
        }

        // The handler saw PlayerId.Server, and knew it for the server.
        RoomReply carol = await gateway.Join(room, "carol", "c1", create: false);
        CounterView view = FakeGateway.Read<CounterView>(carol.Snapshot!.View);
        Assert.Equal(5, view.Value);
        Assert.Contains("server-add:$server:True", view.Log);
    }

    [Fact]
    public void The_server_player_id_is_reserved_and_known_for_the_server()
    {
        Assert.Equal("$server", PlayerId.Server.Value);
        Assert.True(PlayerId.Server.IsServer);
        Assert.True(new PlayerId("$server").IsServer);
        Assert.False(new PlayerId("server").IsServer);
        Assert.False(default(PlayerId).IsServer);
    }

    [Fact]
    public async Task A_handler_for_members_refuses_a_server_command_and_so_does_one_with_roles_that_does_not_allow_the_server()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();
        IRoomCommands commands = Commands();

        RoomCommandResult add = await commands.SendAsync(room, "add", new AddRequest(5));
        Assert.Equal(ReplyStatus.Rejected, add.Status);
        Assert.Equal(Wire.Codes.Forbidden, add.Code);

        RoomCommandResult kick = await commands.SendAsync(room, "kick", new TargetRequest("bob"));
        Assert.Equal(ReplyStatus.Rejected, kick.Status);
        Assert.Equal(Wire.Codes.Forbidden, kick.Code);

        // Nothing ran: the first change is the one below, at the start of everyone's stream.
        RoomReply after = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1));
        Assert.Equal(1, FakeGateway.Read<int>(after.Data));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal(("changed", 1L), (bob[0].Type, bob[0].Seq));
    }

    [Fact]
    public async Task A_handler_for_the_server_refuses_a_members_command()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();

        RoomReply reply = await gateway.Command(room, "alice", "a1", "server-add", new AddRequest(5));
        Assert.Equal(ReplyStatus.Rejected, reply.Status);
        Assert.Equal(Wire.Codes.Forbidden, reply.Code);

        RoomReply after = await gateway.Command(room, "alice", "a1", "any-add", new AddRequest(1));
        Assert.Equal(1, FakeGateway.Read<int>(after.Data));
        Assert.Equal(2, (await Commands().SendAsync(room, "any-add", new AddRequest(1))).Data.As<int>());
    }

    [Fact]
    public async Task Roles_are_checked_for_members_only_on_a_handler_that_also_allows_the_server()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();

        RoomReply guest = await gateway.Command(room, "bob", "b1", "server-kick", new TargetRequest("alice"));
        Assert.Equal(Wire.Codes.Forbidden, guest.Code);

        RoomCommandResult server = await Commands().SendAsync(room, "server-kick", new TargetRequest("bob"));
        Assert.Equal(ReplyStatus.Ok, server.Status);
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(x => x.Type == Wire.Types.Closed));
        Assert.Equal("kicked", bob.Single(x => x.Type == Wire.Types.Closed).Data.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_server_command_to_a_room_that_does_not_exist_is_refused_and_does_not_create_it()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("counter");

        RoomCommandResult result = await Commands().SendAsync(room, "server-add", new AddRequest(5));
        Assert.Equal(ReplyStatus.Error, result.Status);
        Assert.Equal(Wire.Codes.RoomNotFound, result.Code);

        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);

        // A later join creates the room, and OnCreate runs.
        RoomReply created = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 7));
        Assert.Equal(Wire.Codes.Created, created.Code);
        Assert.Equal(7, FakeGateway.Read<CounterView>(created.Snapshot!.View).Value);
    }

    [Fact]
    public async Task A_retried_server_command_returns_its_first_result_and_runs_once_and_its_ids_are_not_the_members()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers("pcounter");
        IRoomCommands commands = Commands();

        RoomCommandResult first = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment-1");
        RoomCommandResult retry = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment-1");
        Assert.Equal(3, first.Data.As<int>());
        Assert.Equal(ReplyStatus.Ok, retry.Status);
        Assert.Equal(3, retry.Data.As<int>());

        // The same id from a member is another command.
        RoomReply member = await gateway.Command(room, "alice", "a1", "add", new AddRequest(1), commandId: "payment-1");
        Assert.Equal(4, FakeGateway.Read<int>(member.Data));

        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count(x => x.Type == "changed") == 2);
        Assert.Equal([3, 4], bob.Where(x => x.Type == "changed").Select(x => x.Data.GetProperty("value").GetInt32()));
    }

    [Fact]
    public async Task A_rejected_or_failed_server_command_undoes_its_changes_and_sends_nothing()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();
        IRoomCommands commands = Commands();

        RoomCommandResult rejected = await commands.SendAsync(room, "server-add-then-reject", new AddRequest(50));
        Assert.Equal(ReplyStatus.Rejected, rejected.Status);
        Assert.Equal("custom-code", rejected.Code);
        Assert.Equal("nope", rejected.Reason);
        Assert.True(rejected.Data.IsEmpty);

        RoomCommandResult failed = await commands.SendAsync(room, "server-add-then-throw", new AddRequest(50));
        Assert.Equal(ReplyStatus.Error, failed.Status);
        Assert.Equal(Wire.Codes.HandlerError, failed.Code);
        Assert.DoesNotContain("boom", failed.Reason);

        RoomCommandResult badPayload = await commands.SendAsync(room, "server-add", "not an object");
        Assert.Equal(Wire.Codes.BadPayload, badPayload.Code);

        RoomCommandResult after = await commands.SendAsync(room, "server-add", new AddRequest(1));
        Assert.Equal(1, after.Data.As<int>());
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal(("changed", 1L), (bob[0].Type, bob[0].Seq));
    }

    [Fact]
    public async Task A_posted_server_command_runs_and_the_caller_gets_nothing_back()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();

        Commands().Post(room, "server-add", new AddRequest(2));

        List<Delivered> alice = await gateway.WaitFor("a1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(2, alice.Single(x => x.Type == "changed").Data.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_room_that_overrides_OnCommand_does_not_get_server_commands()
    {
        (FakeGateway _, RoomAddress room) = await TwoPlayers("open");

        RoomCommandResult result = await Commands().SendAsync(room, "double");
        Assert.Equal(ReplyStatus.Error, result.Status);
        Assert.Equal(Wire.Codes.UnknownCommand, result.Code);

        // A declared handler that allows the server still runs there.
        Assert.Equal(ReplyStatus.Ok, (await Commands().SendAsync(room, "server-add", new AddRequest(1))).Status);
    }

    [Fact]
    public async Task A_room_refuses_a_join_and_a_command_from_a_connection_that_claims_to_be_the_server()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress fresh = Rooms.New("counter");
        RoomReply create = await gateway.Join(fresh, "$server", "s1");
        Assert.Equal(ReplyStatus.Rejected, create.Status);
        Assert.Equal(Wire.Codes.JoinRejected, create.Code);
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(fresh, "alice", "a1", create: false)).Code);

        (FakeGateway _, RoomAddress room) = await TwoPlayers();
        Assert.Equal(Wire.Codes.JoinRejected, (await gateway.Join(room, "$server", "s1", create: false)).Code);

        // Through the members' entry point the server's id is no member, also for a handler that allows the server.
        RoomReply command = await gateway.Command(room, "$server", "s1", "server-add", new AddRequest(1));
        Assert.Equal(Wire.Codes.NotMember, command.Code);
    }

    [Fact]
    public async Task Sending_checks_its_arguments_and_sends_nothing_when_they_are_wrong()
    {
        IRoomCommands commands = Commands();
        RoomAddress room = Rooms.New("counter");

        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(new RoomAddress("no type", "x"), "server-add"));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(new RoomAddress("counter", ""), "server-add"));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(default, "server-add"));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, "$closed"));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, "server-add", commandId: ""));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, "server-add", commandId: new string('x', 129)));
        Assert.Throws<ArgumentException>(() => commands.Post(new RoomAddress("counter", "a/b"), "server-add"));
        Assert.Throws<ArgumentException>(() => commands.Post(room, "no name"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commands.SendAsync(room, "server-add", cancellationToken: new CancellationToken(canceled: true)));

        // The longest id is allowed.
        RoomCommandResult longest = await commands.SendAsync(room, "server-add", commandId: new string('x', 128));
        Assert.Equal(Wire.Codes.RoomNotFound, longest.Code);
    }

    [Fact]
    public async Task A_retry_bound_to_an_incarnation_never_reaches_a_room_created_again_at_the_address()
    {
        IRoomCommands commands = Commands();
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);

        RoomCommandResult first = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment");
        Assert.Equal(ReplyStatus.Ok, first.Status);
        string incarnation = Assert.IsType<string>(first.Incarnation);

        // The same retry within the room's incarnation answers the first result and does not run again.
        RoomCommandResult same = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment", incarnation: incarnation);
        Assert.Equal(3, same.Data.As<int>());

        // Closed: a retry finds no room.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);
        RoomCommandResult closed = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment", incarnation: incarnation);
        Assert.Equal(Wire.Codes.RoomNotFound, closed.Code);

        // Created again at the same address, with 100: the retry is refused and the new room is unchanged.
        FakeGateway again = NewGateway();
        Assert.Equal(ReplyStatus.Ok, (await again.Join(room, "alice", "a2")).Status);
        Assert.Equal(ReplyStatus.Ok, (await again.Command(room, "alice", "a2", "add", new AddRequest(100))).Status);
        RoomCommandResult retry = await commands.SendAsync(room, "server-add", new AddRequest(3), commandId: "payment", incarnation: incarnation);
        Assert.Equal(ReplyStatus.Error, retry.Status);
        Assert.Equal(Wire.Codes.StaleRoom, retry.Code);
        Assert.Null(retry.Incarnation);

        RoomReply carol = await again.Join(room, "carol", "c1", create: false);
        CounterView view = FakeGateway.Read<CounterView>(carol.Snapshot!.View);
        Assert.Equal(100, view.Value);
        Assert.DoesNotContain(view.Log, entry => entry.StartsWith("server-add", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_one_way_call_with_an_old_incarnation_never_changes_a_room_created_again_at_the_address()
    {
        IRoomCommands commands = Commands();
        JsonRoomSerializer serializer = new();
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New("pcounter");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        string old = Assert.IsType<string>((await commands.SendAsync(room, "server-add", new AddRequest(0))).Incarnation);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "close")).Status);

        FakeGateway again = NewGateway();
        Assert.Equal(ReplyStatus.Ok, (await again.Join(room, "alice", "a2")).Status);
        Assert.Equal(ReplyStatus.Ok, (await again.Command(room, "alice", "a2", "add", new AddRequest(100))).Status);
        RoomCommandResult current = await commands.SendAsync(room, "server-add", new AddRequest(0));

        // The grain's one-way entry point, called directly with the old incarnation, then with the current one.
        IRoomGrain grain = fixture.Cluster.Client.GetGrain<IRoomGrain>(room.ToGrainId());
        await grain.PostServerCommand(new ServerCommandRequest { Name = "server-add", Data = serializer.Serialize(new AddRequest(3)), Incarnation = old });
        await grain.PostServerCommand(new ServerCommandRequest { Name = "server-add", Data = serializer.Serialize(new AddRequest(1)), Incarnation = current.Incarnation });
        await again.WaitFor("a2", e => e.Any(x => x.Type == "changed" && x.Data.GetProperty("value").GetInt32() == 101));

        RoomReply carol = await again.Join(room, "carol", "c1", create: false);
        CounterView view = FakeGateway.Read<CounterView>(carol.Snapshot!.View);
        Assert.Equal(101, view.Value);
    }

    [Fact]
    public async Task A_one_way_call_to_a_room_that_does_not_exist_does_not_create_it()
    {
        RoomAddress room = Rooms.New("counter");
        Commands().Post(room, "server-add", new AddRequest(1));
        await fixture.Cluster.Client.GetGrain<IRoomGrain>(room.ToGrainId())
            .PostServerCommand(new ServerCommandRequest { Name = "server-add" });

        FakeGateway gateway = NewGateway();
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Fact]
    public async Task A_posted_command_runs_and_commits_without_its_result_being_written()
    {
        (FakeGateway gateway, RoomAddress room) = await TwoPlayers();
        IRoomCommands commands = Commands();

        commands.Post(room, "server-add-counted", new AddRequest(4));
        List<Delivered> seen = await gateway.WaitFor("a1", e => e.Any(x => x.Type == "changed"));
        Assert.Equal(4, seen.Single(x => x.Type == "changed").Data.GetProperty("value").GetInt32());
        Assert.False(CountedResult.Reads.ContainsKey(room.Id));

        // Sent with SendAsync, the same handler's result is written and comes back.
        RoomCommandResult sent = await commands.SendAsync(room, "server-add-counted", new AddRequest(1));
        Assert.Equal(5, Assert.IsType<CountedView>(sent.Data.As<CountedView>()).Value);
        Assert.Equal(1, CountedResult.Reads[room.Id]);
    }

    [Fact]
    public async Task A_canceled_send_writes_no_payload_and_reports_the_cancellation()
    {
        CountingSerializer serializer = new();
        IRoomCommands commands = new RoomCommands(fixture.Cluster.Client, serializer);
        RoomAddress room = Rooms.New("counter");
        CancellationToken canceled = new(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            commands.SendAsync(room, "server-add", new UnwritablePayload(), cancellationToken: canceled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            commands.SendAsync(room, "server-add", new AddRequest(1), cancellationToken: canceled));
        Assert.Equal(0, serializer.Writes);

        // An argument that is wrong is still reported first.
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, "", cancellationToken: canceled));
        await Assert.ThrowsAsync<ArgumentException>(() => commands.SendAsync(room, "server-add", incarnation: "", cancellationToken: canceled));
        Assert.Equal(0, serializer.Writes);
    }

    [Fact]
    public void A_handler_that_names_no_known_sender_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(NobodyRoom)));
        Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(UnknownSenderRoom)));
        Assert.Equal(CommandSenders.Members, RoomTypeInfo.For(typeof(CounterRoom)).Handlers["add"].Senders);
        Assert.Equal(CommandSenders.Server, RoomTypeInfo.For(typeof(CounterRoom)).Handlers["server-add"].Senders);
    }

    /// <summary>What a <see cref="CountedResult"/> is written as.</summary>
    private sealed record CountedView(int Value);

    /// <summary>A payload the JSON serializer cannot write.</summary>
    private sealed class UnwritablePayload
    {
        public int Value => throw new NotSupportedException("This payload cannot be written.");
    }

    /// <summary>Counts the payloads it writes.</summary>
    private sealed class CountingSerializer : IRoomSerializer
    {
        private readonly JsonRoomSerializer _inner = new();
        private int _writes;

        public int Writes => Volatile.Read(ref _writes);

        public byte[]? Serialize(object? value)
        {
            Interlocked.Increment(ref _writes);
            return _inner.Serialize(value);
        }

        public object? Deserialize(byte[] data, Type type) => _inner.Deserialize(data, type);
    }

    // Not grains: only their reflection data is read.
    [RoomType("nobody")]
    private sealed class NobodyRoom
    {
        [OnMessage("x", From = 0)]
        public void X()
        {
        }
    }

    [RoomType("unknown-sender")]
    private sealed class UnknownSenderRoom
    {
        [OnMessage("x", From = (CommandSenders)4)]
        public void X()
        {
        }
    }
}
