using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>OnCommand: the fallback for commands that have no [OnMessage] handler.</summary>
[Collection(ClusterCollection.Name)]
public class RoomCommandFallbackTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    /// <summary>A room with alice (owner, connection "a1") and bob (guest, connection "b1"), starting at 3.</summary>
    private async Task<(FakeGateway Gateway, RoomAddress Room, string Incarnation)> TwoPlayers(string type = "open")
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        RoomReply created = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 3));
        Assert.Equal(ReplyStatus.Ok, created.Status);
        RoomReply joined = await gateway.Join(room, "bob", "b1", create: false);
        Assert.Equal(ReplyStatus.Ok, joined.Status);
        // A successful create always carries the room's incarnation.
        return (gateway, room, created.Incarnation!);
    }

    [Fact]
    public void Only_a_room_that_overrides_OnCommand_has_a_fallback()
    {
        Assert.False(RoomTypeInfo.For(typeof(CounterRoom)).OverridesOnCommand);
        Assert.True(RoomTypeInfo.For(typeof(OpenRoom)).OverridesOnCommand);

        // A command method that shares the hook's name is a handler, not the override.
        RoomTypeInfo deferring = RoomTypeInfo.For(typeof(DeferringRoom));
        Assert.True(deferring.OverridesOnCommand);
        Assert.True(deferring.Handlers.ContainsKey("on-command"));
    }

    [Fact]
    public async Task A_command_with_no_handler_runs_in_OnCommand_and_is_committed_then_published()
    {
        (FakeGateway gateway, RoomAddress room, string incarnation) = await TwoPlayers();

        RoomReply reply = await gateway.Command(room, "alice", "a1", "double", incarnation: incarnation);
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Equal(6, FakeGateway.Read<int>(reply.Data));

        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal(("changed", 1L), (bob[0].Type, bob[0].Seq));
        Assert.Equal(6, bob[0].Data.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_declared_handler_wins_over_OnCommand()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        RoomReply reply = await gateway.Command(room, "alice", "a1", "add", new AddRequest(4));
        Assert.Equal(7, FakeGateway.Read<int>(reply.Data));
    }

    [Fact]
    public async Task UnknownCommand_gives_the_same_reply_as_a_room_without_a_fallback()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        RoomReply fallback = await gateway.Command(room, "alice", "a1", "no-such-command", commandId: "u1");

        (FakeGateway plainGateway, RoomAddress plainRoom, string _) = await TwoPlayers("counter");
        RoomReply plain = await plainGateway.Command(plainRoom, "alice", "a1", "no-such-command");

        Assert.Equal(ReplyStatus.Error, fallback.Status);
        Assert.Equal(Wire.Codes.UnknownCommand, fallback.Code);
        Assert.Equal((plain.Status, plain.Code, plain.Reason), (fallback.Status, fallback.Code, fallback.Reason));

        // Not recorded as an outcome: the same id can be used again once the room knows the command.
        RoomReply after = await gateway.Command(room, "alice", "a1", "double", commandId: "u1");
        Assert.Equal(6, FakeGateway.Read<int>(after.Data));
    }

    [Fact]
    public async Task Calling_the_base_OnCommand_means_no_such_command()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers("deferring");
        Assert.Equal(Wire.Codes.UnknownCommand, (await gateway.Command(room, "alice", "a1", "anything")).Code);
        Assert.Equal(42, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "on-command")).Data));
    }

    [Fact]
    public async Task A_rejection_or_an_exception_in_OnCommand_is_rolled_back_and_sends_nothing()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();

        RoomReply rejected = await gateway.Command(room, "alice", "a1", "double-then-reject");
        Assert.Equal(ReplyStatus.Rejected, rejected.Status);
        Assert.Equal(("custom-code", "nope"), (rejected.Code, rejected.Reason));

        RoomReply failed = await gateway.Command(room, "alice", "a1", "double-then-throw");
        Assert.Equal(ReplyStatus.Error, failed.Status);
        Assert.Equal(Wire.Codes.HandlerError, failed.Code);

        RoomReply after = await gateway.Command(room, "alice", "a1", "double");
        Assert.Equal(6, FakeGateway.Read<int>(after.Data));
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal(1, bob[0].Seq);
        Assert.Equal(6, bob[0].Data.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task A_retried_command_runs_OnCommand_once()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        RoomReply first = await gateway.Command(room, "alice", "a1", "double", commandId: "d1");
        RoomReply retry = await gateway.Command(room, "alice", "a1", "double", commandId: "d1");
        Assert.Equal(6, FakeGateway.Read<int>(first.Data));
        Assert.Equal(6, FakeGateway.Read<int>(retry.Data));

        RoomReply next = await gateway.Command(room, "alice", "a1", "double", commandId: "d2");
        Assert.Equal(12, FakeGateway.Read<int>(next.Data));
    }

    [Fact]
    public async Task The_room_still_validates_the_sender_before_OnCommand()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        Assert.Equal(Wire.Codes.StaleRoom, (await gateway.Command(room, "alice", "a1", "double", incarnation: "an-older-room")).Code);
        Assert.Equal(Wire.Codes.NotMember, (await gateway.Command(room, "mallory", "m1", "double")).Code);

        // Neither ran: the value is still 3.
        Assert.Equal(6, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "double")).Data));
    }

    [Fact]
    public async Task OnCommand_gets_the_payload_both_raw_and_typed()
    {
        (FakeGateway gateway, RoomAddress room, string _) = await TwoPlayers();
        Assert.Equal("{\"amount\":5}", FakeGateway.Read<string>((await gateway.Command(room, "alice", "a1", "raw", new AddRequest(5))).Data));
        Assert.Equal("(empty)", FakeGateway.Read<string>((await gateway.Command(room, "alice", "a1", "raw")).Data));
        Assert.Equal(5, FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "typed", new AddRequest(5))).Data));
    }
}
