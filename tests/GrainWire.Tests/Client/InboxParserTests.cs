using System.Text;
using System.Text.Json;
using GrainWire.Client;
using GrainWire.Client.Internal;
using GrainWire.Client.Protocol;

namespace GrainWire.Tests.Client;

/// <summary>
/// How the .NET client reads an inbox message from a buffer it does not own: the connection hands it a payload that is
/// valid only during the call. The example messages of docs/protocol-golden are covered by <see cref="ClientGoldenTests"/>.
/// </summary>
public class InboxParserTests
{
    private static InboxEnvelope Parse(string json)
    {
        Assert.True(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes(json), out InboxEnvelope? envelope), $"The client could not read {json}");
        return envelope;
    }

    [Fact]
    public void What_an_envelope_keeps_stays_valid_after_the_payload_is_overwritten()
    {
        byte[] snapshotBytes = Encoding.UTF8.GetBytes(
            """{"t":"$snapshot","room":"chess/abc123","ri":"c1a0","se":"7f30","at":41,"d":{"board":[1,2,3],"turn":"white"},"members":[{"player":"alice","role":"white","status":"online"},{"player":"bob","status":"reconnecting"}],"you":{"player":"alice","role":"white","status":"online"}}""");
        byte[] eventBytes = Encoding.UTF8.GetBytes("""{"t":"moved","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":42,"d":{"from":"e2","to":"e4"}}""");
        byte[] replyBytes = Encoding.UTF8.GetBytes("""{"t":"$reply","room":"chess/abc123","cmd":"0b6e","status":"rejected","code":"rejected","reason":"illegal move","ri":"c1a0","se":"7f30","at":41,"d":[1,"two"]}""");
        byte[] closedBytes = Encoding.UTF8.GetBytes("""{"t":"$closed","room":"chess/abc123","ri":"c1a0","d":{"reason":"kicked","message":"bye"}}""");
        Assert.True(InboxEnvelope.TryParse(snapshotBytes, out InboxEnvelope? first));
        Assert.True(InboxEnvelope.TryParse(eventBytes, out InboxEnvelope? second));
        Assert.True(InboxEnvelope.TryParse(replyBytes, out InboxEnvelope? third));
        Assert.True(InboxEnvelope.TryParse(closedBytes, out InboxEnvelope? fourth));

        // The connection reuses its buffer for the next packet as soon as the handler returns.
        foreach (byte[] buffer in (byte[][])[snapshotBytes, eventBytes, replyBytes, closedBytes])
        {
            Array.Fill(buffer, (byte)'#');
        }

        SnapshotEnvelope snapshot = Assert.IsType<SnapshotEnvelope>(first);
        Assert.Equal(("$snapshot", "chess/abc123", "c1a0", "7f30", 41L), (snapshot.Type, snapshot.Room, snapshot.Incarnation, snapshot.Epoch, snapshot.At));
        Assert.Equal("""{"board":[1,2,3],"turn":"white"}""", snapshot.Data.GetRawText());
        Assert.Equal<Member>([new Member("alice", "white", MemberStatus.Online), new Member("bob", null, MemberStatus.Reconnecting)], snapshot.Members);
        Assert.Equal(new Member("alice", "white", MemberStatus.Online), snapshot.You);

        EventEnvelope @event = Assert.IsType<EventEnvelope>(second);
        Assert.Equal(("moved", "chess/abc123", "c1a0", "7f30", 42L), (@event.Type, @event.Room, @event.Incarnation, @event.Epoch, @event.Seq));
        Assert.Equal("""{"from":"e2","to":"e4"}""", @event.Data.GetRawText());

        ReplyEnvelope reply = Assert.IsType<ReplyEnvelope>(third);
        Assert.Equal(
            ("0b6e", ReplyStatus.Rejected, "rejected", "illegal move", "c1a0", "7f30", (long?)41L),
            (reply.CommandId, reply.Status, reply.Code, reply.Reason, reply.Incarnation, reply.Epoch, reply.At));
        Assert.Equal("""[1,"two"]""", reply.Data.GetRawText());

        ClosedEnvelope closed = Assert.IsType<ClosedEnvelope>(fourth);
        Assert.Equal(("c1a0", RoomClosedReason.Kicked, "bye"), (closed.Incarnation, closed.Reason, closed.Message));
    }

    [Fact]
    public void A_message_is_read_whatever_the_order_of_its_fields_and_unknown_fields_are_skipped()
    {
        EventEnvelope @event = Assert.IsType<EventEnvelope>(Parse(
            """{"x":{"t":"nested","room":["a",{"seq":9}]},"d":{"value":1},"seq":7,"y":[1,[2,{"ri":"no"}]],"se":"e1","ri":"i1","room":"counter/r1","z":null,"t":"changed","last":true}"""));

        Assert.Equal(("changed", "counter/r1", "i1", "e1", 7L), (@event.Type, @event.Room, @event.Incarnation, @event.Epoch, @event.Seq));
        Assert.Equal("""{"value":1}""", @event.Data.GetRawText());

        // The type comes last here, after every field a snapshot needs.
        SnapshotEnvelope snapshot = Assert.IsType<SnapshotEnvelope>(Parse(
            """{"you":{"extra":[1],"status":"left","player":"alice"},"members":[],"at":3,"se":"e1","ri":"i1","room":"counter/r1","t":"$snapshot"}"""));
        Assert.Equal(new Member("alice", null, MemberStatus.Left), snapshot.You);
        Assert.Empty(snapshot.Members);
        Assert.Equal(JsonValueKind.Undefined, snapshot.Data.ValueKind);
    }

    [Fact]
    public void Escaped_names_and_values_are_read_as_what_they_stand_for()
    {
        EventEnvelope @event = Assert.IsType<EventEnvelope>(Parse(
            """{"t":"$presence","room":"counter\/r1","ri":"i1","se":"e1","seq":1,"d":{"player":"böb","status":"left"}}"""));

        Assert.Equal(("$presence", "counter/r1", "i1"), (@event.Type, @event.Room, @event.Incarnation));
        Assert.Equal(new PresenceChange("böb", MemberStatus.Left, null), InboxParser.Presence(@event.Data));
    }

    [Fact]
    public void When_a_field_appears_twice_the_last_one_counts()
    {
        EventEnvelope @event = Assert.IsType<EventEnvelope>(Parse(
            """{"t":"old","t":"changed","room":"counter/r0","room":"counter/r1","ri":"i0","ri":"i1","se":"e1","seq":1,"seq":2,"d":{"value":1},"d":{"value":2}}"""));

        Assert.Equal(("changed", "counter/r1", "i1", 2L), (@event.Type, @event.Room, @event.Incarnation, @event.Seq));
        Assert.Equal("""{"value":2}""", @event.Data.GetRawText());

        // A later field of the wrong kind hides an earlier good one, so the message cannot be placed.
        Assert.False(InboxEnvelope.TryParse("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"seq":"2"}"""u8, out _));
    }

    [Fact]
    public void A_field_of_the_wrong_kind_counts_as_missing()
    {
        // A reply needs only its type and room: everything else is optional, and an unknown status is an error.
        ReplyEnvelope reply = Assert.IsType<ReplyEnvelope>(Parse(
            """{"t":"$reply","room":"counter/r1","cmd":5,"status":{"ok":true},"code":["x"],"reason":null,"ri":1,"se":false,"at":"41","d":null}"""));
        Assert.Equal(
            ((string?)null, ReplyStatus.Error, (string?)null, (string?)null, (string?)null, (string?)null, (long?)null),
            (reply.CommandId, reply.Status, reply.Code, reply.Reason, reply.Incarnation, reply.Epoch, reply.At));
        Assert.Equal(JsonValueKind.Null, reply.Data.ValueKind);
        Assert.Equal(ReplyStatus.Error, Assert.IsType<ReplyEnvelope>(Parse("""{"t":"$reply","room":"counter/r1"}""")).Status);
        Assert.Equal(ReplyStatus.Error, Assert.IsType<ReplyEnvelope>(Parse("""{"t":"$reply","room":"counter/r1","status":"later"}""")).Status);
        Assert.Equal(ReplyStatus.Ok, Assert.IsType<ReplyEnvelope>(Parse("""{"t":"$reply","room":"counter/r1","status":"ok"}""")).Status);

        // In a snapshot, entries that are not members are left out, and a member list that is not a list is empty.
        SnapshotEnvelope snapshot = Assert.IsType<SnapshotEnvelope>(Parse(
            """{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":0,"members":[1,"x",null,[{"player":"no"}],{"role":"none"},{"player":7},{"player":"bob","role":3,"status":4}],"you":{"player":"alice"}}"""));
        Assert.Equal<Member>([new Member("bob", null, MemberStatus.Online)], snapshot.Members);
        Assert.Empty(Assert.IsType<SnapshotEnvelope>(Parse(
            """{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":0,"members":{"player":"bob"},"you":{"player":"alice"}}""")).Members);

        // A closure notice without usable details is still a closure.
        ClosedEnvelope closed = Assert.IsType<ClosedEnvelope>(Parse("""{"t":"$closed","room":"counter/r1","d":"gone"}"""));
        Assert.Equal((RoomClosedReason.Closed, (string?)null), (closed.Reason, closed.Message));
    }

    [Theory]
    [InlineData("""{"t":5,"room":"counter/r1","ri":"i1","se":"e1","seq":1}""")]
    [InlineData("""{"t":"changed","room":["counter/r1"],"ri":"i1","se":"e1","seq":1}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":"1"}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1.5}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":99999999999999999999}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":{"v":"i1"},"se":"e1","seq":1}""")]
    [InlineData("""{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":1,"you":"alice"}""")]
    [InlineData("""{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":1,"you":{"role":"owner"}}""")]
    [InlineData("""{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":null,"you":{"player":"alice"}}""")]
    [InlineData("\"changed\"")]
    [InlineData("null")]
    [InlineData("7")]
    public void A_message_without_a_usable_field_its_type_requires_is_refused(string payload) =>
        Assert.False(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes(payload), out _));

    [Theory]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"d":{"value":}}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"x":[1,2}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1 /* comment */}""")]
    [InlineData("""{'t':'changed'}""")]
    [InlineData("""{"t":"$snapshot","room":"counter/r1","ri":"i1","se":"e1","at":1,"you":{"player":"alice"},"members":[{"player":"bob"}""")]
    [InlineData("""{"t":"changed","room":"counter\qr1","ri":"i1","se":"e1","seq":1}""")]
    public void Malformed_json_is_refused_without_an_exception(string payload) =>
        Assert.False(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes(payload), out _));

    [Theory]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1}{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":2}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1} 2""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1}}""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1},""")]
    [InlineData("""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1}x""")]
    [InlineData("""{"t":"$reply","room":"counter/r1","cmd":"c1","status":"ok"}[]""")]
    public void A_message_with_anything_after_its_object_is_refused_as_the_browser_client_refuses_it(string payload) =>
        Assert.False(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes(payload), out _));

    [Fact]
    public void White_space_around_a_message_is_not_part_of_it()
    {
        EventEnvelope @event = Assert.IsType<EventEnvelope>(Parse(" \r\n\t" + """{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1}""" + " \r\n\t"));

        Assert.Equal(1L, @event.Seq);
    }

    [Fact]
    public void Text_that_is_not_valid_utf8_and_nesting_that_is_too_deep_are_refused_without_an_exception()
    {
        // 0xFF never appears in UTF-8.
        byte[] head = Encoding.UTF8.GetBytes("""{"t":"changed","ri":"i1","se":"e1","seq":1,"room":"counter/r""");
        byte[] badRoom = [.. head, 0xFF, .. "\"}"u8];
        Assert.False(InboxEnvelope.TryParse(badRoom, out _));

        // A lone surrogate, written as an escape, stands for no character.
        Assert.False(InboxEnvelope.TryParse("""{"t":"changed","room":"counter/\ud800","ri":"i1","se":"e1","seq":1}"""u8, out _));

        string deep = new string('[', 200) + new string(']', 200);
        Assert.False(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes($$"""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"d":{{deep}}}"""), out _));
        Assert.False(InboxEnvelope.TryParse(Encoding.UTF8.GetBytes($$"""{"t":"changed","room":"counter/r1","ri":"i1","se":"e1","seq":1,"unknown":{{deep}}}"""), out _));
    }

    [Fact]
    public void The_types_of_the_framework_are_not_allocated_again_for_every_message()
    {
        string first = Parse("""{"t":"$reply","room":"counter/r1"}""").Type;
        string second = Parse("""{"t":"$reply","room":"counter/r1"}""").Type;

        Assert.Same(first, second);
        Assert.Same(
            Parse("""{"t":"$presence","room":"counter/r1","ri":"i1","se":"e1","seq":1}""").Type,
            Parse("""{"t":"$presence","room":"counter/r1","ri":"i1","se":"e1","seq":2}""").Type);
    }
}
