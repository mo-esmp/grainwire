using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// A payload the room cannot read is a rejection. The handler may have changed the state before it read the payload,
/// so, unlike a rejection of the room's own, it is not trusted to have changed nothing, whatever the RollbackMode.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class UnreadablePayloadTests(ClusterFixture fixture)
{
    // A JSON string, which none of the payload types of the test rooms can be read from.
    private const string Nonsense = "nonsense";

    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private static async Task<int> Get(FakeGateway gateway, RoomAddress room) =>
        FakeGateway.Read<int>((await gateway.Command(room, "alice", "a1", "get")).Data);

    /// <summary>
    /// Makes the room deactivate and waits until a call has loaded it again from storage: its record is read.
    /// A read changes nothing, so asking for the value until then is safe.
    /// </summary>
    private static async Task Reactivate(FakeGateway gateway, RoomAddress room)
    {
        using SharedTestStorage.RecordReads reads = SharedTestStorage.CountRecordReads(room.Id);
        await gateway.Command(room, "alice", "a1", "deactivate");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            await Get(gateway, room);
            if (reads.Count > 0)
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The room was not loaded from storage again.");
            }

            await Task.Delay(20);
        }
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
        using SharedTestStorage.RecordReads reads = SharedTestStorage.CountRecordReads(room.Id);

        RoomReply reply = await gateway.Command(room, "alice", "a1", "refuse");

        Assert.Equal(ReplyStatus.Rejected, reply.Status);
        Assert.Equal("refused", reply.Code);
        Assert.Equal(0, reads.Count);

        // A payload that cannot be read does make the room reload, so a reload would have been counted.
        AssertBadPayload(await gateway.Command(room, "alice", "a1", "add", Nonsense));
        Assert.Equal(1, reads.Count);
    }

    [Fact]
    public async Task An_unreadable_payload_is_logged_with_the_serializers_exception_and_a_rejection_of_the_rooms_own_is_not()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, "payload");

        Assert.Equal(ReplyStatus.Rejected, (await gateway.Command(room, "alice", "a1", "refuse")).Status);
        Assert.Empty(LoggedBy(room));

        AssertBadPayload(await gateway.Command(room, "alice", "a1", "add", Nonsense));

        LogEntry logged = Assert.Single(LoggedBy(room));
        Assert.Equal(LogLevel.Information, logged.Level);
        Assert.Equal(typeof(JsonException).FullName, logged.ExceptionType);
        Assert.Contains("add", logged.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_in_memory_room_with_RollbackMode_None_logs_one_warning_that_its_state_may_be_inconsistent()
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, "payload-memory");

        AssertBadPayload(await gateway.Command(room, "alice", "a1", "add", Nonsense));

        LogEntry logged = Assert.Single(LoggedBy(room));
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Equal(typeof(JsonException).FullName, logged.ExceptionType);
        Assert.Contains("may be inconsistent", logged.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("payload", "hostile", HostilePayload.Huge)]
    [InlineData("payload", "hostile", HostilePayload.Throwing)]
    [InlineData("payload", "declared-hostile", HostilePayload.Huge)]
    [InlineData("payload", "declared-hostile", HostilePayload.Throwing)]
    [InlineData("payload-memory", "hostile", HostilePayload.Huge)]
    [InlineData("payload-memory", "hostile", HostilePayload.Throwing)]
    public async Task A_serializers_exception_with_a_huge_or_a_throwing_message_still_gives_a_small_rejection(string type, string command, string payload)
    {
        FakeGateway gateway = NewGateway();
        RoomAddress room = await RoomWithAliceAndBob(gateway, type);

        RoomReply reply = await gateway.Command(room, "alice", "a1", command, payload);

        AssertBadPayload(reply);
        Assert.InRange(Envelopes.Reply(room.ToString(), "c1", reply, WireFormat.Json).Length, 1, 4096);
        // Declared handlers do not log what they could not read.
        Assert.Equal(command == "hostile" ? 1 : 0, LoggedBy(room).Count);
    }

    [Fact]
    public void A_long_key_a_client_sends_does_not_come_back_whole_in_the_rejection()
    {
        // System.Text.Json names the place it could not read, and with a dictionary the client chose that name.
        string json = "{\"" + new string('k', 60_000) + "\":\"x\"}";
        RoomPayload payload = new(Encoding.UTF8.GetBytes(json), new JsonRoomSerializer());

        RoomRejectedException rejected = Assert.Throws<RoomRejectedException>(() => payload.As<Dictionary<string, int>>());

        Assert.InRange(rejected.Message.Length, 1, 600);
        Assert.Contains("kkk", rejected.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_is_not_cut_in_the_middle_of_a_character()
    {
        string cut = PayloadRejection.Reason("Unreadable", new FormatException("x" + string.Concat(Enumerable.Repeat("\U0001F600", 400))));

        Assert.EndsWith("\U0001F600\u2026", cut, StringComparison.Ordinal);
    }

    private List<LogEntry> LoggedBy(RoomAddress room) =>
        [.. ClusterFixture.PayloadRoomLog.Entries().Where(e => e.Names(room, fixture.LogIds))];
}
