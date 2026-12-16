using System.Text;
using System.Text.Json;
using GrainWire.Protocol;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// A payload the room cannot read is a rejection. The handler may have changed the state before it read the payload,
/// so, unlike a rejection of the room's own, it is not trusted to have changed nothing, whatever the RollbackMode.
/// </summary>
[Collection(ClusterCollection.Name)]
public class UnreadablePayloadTests(ClusterFixture fixture)
{
    // A JSON string, which none of the payload types of the test rooms can be read from.
    private const string Nonsense = "nonsense";

    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private static async Task<int> Get(FakeGateway gateway, RoomAddress room) =>
        FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "get")).Data);

    /// <summary>Makes the room deactivate, so that the next call runs on a fresh activation loaded from storage.</summary>
    private static async Task Reactivate(FakeGateway gateway, RoomAddress room)
    {
        await gateway.Command(room, "alice", "a1", "deactivate");
        await Task.Delay(300);
    }

    private static async Task<RoomAddress> RoomWithAliceAndBob(FakeGateway gateway, string type)
    {
        RoomAddress room = Rooms.New(type);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false)).Status);
        return room;
    }

    private static void AssertBadPayload(RoomReply reply)
    {
        Assert.Equal(ReplyStatus.Rejected, reply.Status);
        Assert.Equal(Wire.Codes.BadPayload, reply.Code);
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("payload-none")]
    public async Task An_unreadable_payload_in_OnCreate_is_rejected_and_leaves_no_room(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);

        AssertBadPayload(await gateway.Join(room, "alice", "a1", options: Nonsense));

        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("payload-none")]
    public async Task An_unreadable_payload_in_OnJoin_is_rejected_and_the_state_is_as_saved(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = Rooms.New(type);
        await gateway.Join(room, "alice", "a1");
        int before = await Get(gateway, room);

        AssertBadPayload(await gateway.Join(room, "bob", "b1", create: false, data: Nonsense));

        Assert.Equal(before, await Get(gateway, room));
        await Reactivate(gateway, room);
        Assert.Equal(before, await Get(gateway, room));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("payload-none")]
    public async Task An_unreadable_payload_in_OnRejoin_is_rejected_and_the_state_is_as_saved(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, type);
        int before = await Get(gateway, room);

        AssertBadPayload(await gateway.Join(room, "bob", "b2", create: false, data: Nonsense));

        Assert.Equal(before, await Get(gateway, room));
        await Reactivate(gateway, room);
        Assert.Equal(before, await Get(gateway, room));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("payload-none")]
    public async Task An_unreadable_payload_in_OnCommand_is_rejected_and_the_state_is_as_saved(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, type);
        int before = await Get(gateway, room);

        AssertBadPayload(await gateway.Command(room, "alice", "a1", "add", Nonsense));

        Assert.Equal(before, await Get(gateway, room));
        await Reactivate(gateway, room);
        Assert.Equal(before, await Get(gateway, room));
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("payload-none")]
    public async Task Nothing_of_a_command_with_an_unreadable_payload_is_sent(string type)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, type);

        AssertBadPayload(await gateway.Command(room, "alice", "a1", "add", Nonsense));

        // A command that can be read comes through, so that what is counted is not missing for another reason.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "add", new AddRequest(1))).Status);
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(d => d.Type == "changed"));
        Assert.Single(bob, d => d.Type == "changed");
    }

    [Fact]
    public void The_serializers_exception_is_the_inner_one()
    {
        RoomPayload payload = new(Encoding.UTF8.GetBytes("\"" + Nonsense + "\""), new JsonRoomSerializer());

        RoomRejectedException rejected = Assert.Throws<RoomRejectedException>(() => payload.As<AddRequest>());

        Assert.Equal(Wire.Codes.BadPayload, rejected.Code);
        Assert.IsType<JsonException>(rejected.InnerException);
        Assert.StartsWith("The payload could not be read: ", rejected.Message, StringComparison.Ordinal);
        Assert.True(rejected.MayHaveChangedState);
    }

    [Fact]
    public async Task A_rejection_of_the_rooms_own_is_still_trusted_with_RollbackMode_None()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, "payload-none");
        int reads = SharedTestStorage.ReadCount(room.Id);

        RoomReply reply = await gateway.Command(room, "alice", "a1", "refuse");

        Assert.Equal(ReplyStatus.Rejected, reply.Status);
        Assert.Equal("refused", reply.Code);
        Assert.Equal(reads, SharedTestStorage.ReadCount(room.Id));
    }
}
