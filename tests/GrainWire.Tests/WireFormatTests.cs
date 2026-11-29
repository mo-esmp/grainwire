using System.Text;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Server.Internal;

namespace GrainWire.Tests;

/// <summary>The server's envelopes must match the example files in docs/protocol-golden byte for byte.</summary>
public class WireFormatTests
{
    private const string Room = "chess/abc123";

    private static string Golden(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", name)).Trim();

    private static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    private static DeliveryBatch Batch() => new() { Room = Room, Incarnation = "c1a0", Epoch = "7f30" };

    [Fact]
    public void Events_match_the_golden_files()
    {
        DeliveryItem moved = new() { Type = "moved", Data = Json("""{"from":"e2","to":"e4"}""") };
        Assert.Equal(Golden("event.json"), Encoding.UTF8.GetString(new EventTemplate(Batch(), moved).Render(42)));

        DeliveryItem ping = new() { Type = "ping" };
        Assert.Equal(Golden("event-no-data.json"), Encoding.UTF8.GetString(new EventTemplate(Batch(), ping).Render(43)));

        DeliveryItem presence = new() { Type = Wire.Types.Presence, Data = FrameworkJson.Serialize(new PresenceNotice("bob", "reconnecting", "black")) };
        Assert.Equal(Golden("presence.json"), Encoding.UTF8.GetString(new EventTemplate(Batch(), presence).Render(44)));
    }

    /// <summary>The gateway checks an event against its size limit before it makes each member's copy.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(123_456)]
    [InlineData(long.MaxValue)]
    public void The_length_of_an_event_is_known_without_rendering_it(long seq)
    {
        EventTemplate withData = new(Batch(), new DeliveryItem { Type = "moved", Data = Json("""{"from":"e2","to":"e4"}""") });
        Assert.Equal(withData.Render(seq).Length, withData.Length(seq));

        EventTemplate withoutData = new(Batch(), new DeliveryItem { Type = "ping" });
        Assert.Equal(withoutData.Render(seq).Length, withoutData.Length(seq));
    }

    [Fact]
    public void Snapshots_match_the_golden_file()
    {
        MemberInfo alice = new() { Player = "alice", Role = "white", Status = PresenceStatus.Online };
        SnapshotData snapshot = new()
        {
            Incarnation = "c1a0",
            Epoch = "7f30",
            At = 41,
            View = Json("""{"value":3}"""),
            Members = [alice, new MemberInfo { Player = "bob", Status = PresenceStatus.Reconnecting }],
            You = alice,
        };
        Assert.Equal(Golden("snapshot.json"), Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot)));
    }

    [Fact]
    public void Replies_match_the_golden_files()
    {
        RoomReply ok = RoomReply.Ok(data: Json("""{"accepted":true}"""));
        ok.Incarnation = "c1a0";
        Assert.Equal(Golden("reply-ok.json"), Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", ok)));
        Assert.Equal(Golden("reply-rejected.json"), Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", RoomReply.Rejected(Wire.Codes.Rejected, "illegal move"))));
        Assert.Equal(Golden("reply-error.json"), Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", RoomReply.Error(Wire.Codes.RoomNotFound))));

        // A reply that follows a snapshot says which one: the snapshot can be lost on the way while the reply arrives.
        RoomReply resynced = RoomReply.Ok(Wire.Codes.Resynced);
        resynced.Incarnation = "c1a0";
        resynced.Snapshot = new SnapshotData { Incarnation = "c1a0", Epoch = "7f30", At = 41 };
        Assert.Equal(Golden("reply-resynced.json"), Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", resynced)));
    }

    [Fact]
    public void Closure_notices_match_the_golden_file()
    {
        DeliveryItem item = new() { Type = Wire.Types.Closed, Sequenced = false, Data = FrameworkJson.Serialize(new ClosedNotice("kicked", "bye")) };
        Assert.Equal(Golden("closed.json"), Encoding.UTF8.GetString(Envelopes.Notice(Batch(), item)));
        Assert.Equal(Golden("closed.json"), Encoding.UTF8.GetString(Envelopes.Closed(Room, "c1a0", "kicked", "bye")));
    }

    [Fact]
    public void Client_messages_in_the_golden_files_are_understood()
    {
        Assert.True(ClientMessage.TryParse(Json(Golden("client-join.json")), out ClientMessage? join));
        Assert.Equal("0b6e", join.CommandId);
        Assert.True(join.Create);
        Assert.Equal("""{"minutes":10}""", Encoding.UTF8.GetString(join.Options!));
        Assert.Equal("""{"role":"player"}""", Encoding.UTF8.GetString(join.JoinData!));

        Assert.True(ClientMessage.TryParse(Json(Golden("client-command.json")), out ClientMessage? command));
        Assert.Equal("c1a0", command.Incarnation);
        Assert.False(command.NoReply);
        Assert.Equal("""{"from":"e2","to":"e4"}""", Encoding.UTF8.GetString(command.Data!));

        Assert.True(ClientMessage.TryParse(Json(Golden("client-sync.json")), out ClientMessage? sync));
        Assert.Equal(("c1a0", "7f30", 42L), (sync.Incarnation, sync.Epoch, sync.Seq));
    }

    [Fact]
    public void Client_messages_tolerate_empty_payloads_and_refuse_non_objects()
    {
        Assert.True(ClientMessage.TryParse(ReadOnlyMemory<byte>.Empty, out ClientMessage? empty));
        Assert.Null(empty.CommandId);
        Assert.False(ClientMessage.TryParse(Json("[1,2]"), out _));
        Assert.False(ClientMessage.TryParse(Json("{not json"), out _));
        Assert.True(ClientMessage.TryParse(Json("""{"cmd":42,"d":null,"noreply":true}"""), out ClientMessage? odd));
        Assert.Null(odd.CommandId);
        Assert.Null(odd.Data);
        Assert.True(odd.NoReply);
    }

    // A request the gateway refuses itself is answered from the packet's own bytes, without the full parse. The
    // two readers must agree on whom to answer.
    [Theory]
    [InlineData("""{"cmd":"a1"}""", "a1")]
    [InlineData("""{"d":{"cmd":"inner","list":[1,{"noreply":true}]},"cmd":"a1","ri":"x"}""", "a1")]
    [InlineData("""{"cmd":"a1","noreply":true}""", null)]
    [InlineData("""{"noreply":true,"cmd":"a1"}""", null)]
    [InlineData("""{"cmd":"a1","noreply":false}""", "a1")]
    [InlineData("""{"cmd":"a1","noreply":"yes"}""", "a1")]
    [InlineData("""{"cmd":"first","cmd":"last"}""", "last")]
    [InlineData("""{"cmd":"a1","cmd":7}""", null)]
    [InlineData("""{"cmd":42}""", null)]
    [InlineData("""{"cmd":""}""", null)]
    [InlineData("""{"d":{"amount":1}}""", null)]
    [InlineData("{}", null)]
    [InlineData("", null)]
    [InlineData("[1,2]", null)]
    [InlineData("\"cmd\"", null)]
    [InlineData("{not json", null)]
    [InlineData("""{"cmd":"a1"} trailing""", null)]
    [InlineData("""{"cmd":"a1","d":[1,2""", null)]
    public void The_command_id_to_answer_is_read_without_parsing_the_whole_message(string payload, string? expected)
    {
        Assert.Equal(expected, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes(payload)));

        // The same answer as the full parse gives.
        string? fromFullParse = ClientMessage.TryParse(Json(payload), out ClientMessage? message) && !message.NoReply ? message.CommandId : null;
        Assert.Equal(fromFullParse, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes(payload)));
    }

    [Fact]
    public void A_command_id_that_is_too_long_is_not_answered()
    {
        string longest = new('a', 128);
        Assert.Equal(longest, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes($$"""{"cmd":"{{longest}}"}""")));
        Assert.Null(ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes($$"""{"cmd":"{{longest}}a"}""")));
    }

    [Theory]
    [InlineData("rooms/chess/abc/sys/join", "join")]
    [InlineData("rooms/chess/abc/sys/sync", "sync")]
    [InlineData("rooms/chess/abc/sys/leave", "leave")]
    [InlineData("rooms/chess/abc/sys/other", "other")]
    [InlineData("rooms/chess/abc/cmd/join", "join")]
    [InlineData("rooms/chess.v2/a~b_c-d/cmd/move", "move")]
    public void A_topic_is_parsed_from_its_bytes(string topic, string name)
    {
        Assert.True(ClientTopic.TryParse(Encoding.UTF8.GetBytes(topic), out ClientTopic parsed));
        string[] parts = topic.Split('/');
        Assert.Equal(new RoomAddress(parts[1], parts[2]), parsed.Room);
        Assert.Equal(parts[3] == "sys" ? TopicKind.System : TopicKind.Command, parsed.Kind);
        Assert.Equal(name, parsed.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rooms")]
    [InlineData("rooms/chess/abc/cmd/")]
    [InlineData("rooms/chess/abc/CMD/move")]
    [InlineData("Rooms/chess/abc/cmd/move")]
    [InlineData("rooms/chess/abc/cmd/mo ve")]
    [InlineData("rooms/chess/abc/cmd/möve")]
    [InlineData("rooms/chess/abc/cmd/move/")]
    [InlineData("/rooms/chess/abc/cmd/move")]
    public void A_topic_that_is_not_a_room_topic_is_refused(string topic)
    {
        Assert.False(ClientTopic.TryParse(Encoding.UTF8.GetBytes(topic), out _));
    }

    [Fact]
    public void A_topic_segment_may_be_128_characters_and_no_longer()
    {
        string longest = new('a', 128);
        Assert.True(ClientTopic.TryParse(Encoding.UTF8.GetBytes($"rooms/{longest}/{longest}/cmd/{longest}"), out ClientTopic parsed));
        Assert.Equal(longest, parsed.Name);
        Assert.False(ClientTopic.TryParse(Encoding.UTF8.GetBytes($"rooms/chess/abc/cmd/{longest}a"), out _));
    }

    [Theory]
    [InlineData("rooms/chess/abc/cmd/move", true)]
    [InlineData("rooms/chess/abc/sys/join", true)]
    [InlineData("rooms/chess/abc/evt", false)]
    [InlineData("rooms/chess/abc/cmd/move/extra", false)]
    [InlineData("rooms/chess/+/cmd/move", false)]
    [InlineData("rooms/chess/#", false)]
    [InlineData("rooms/ch ess/abc/cmd/move", false)]
    [InlineData("clients/abc/inbox", false)]
    [InlineData("rooms//abc/cmd/move", false)]
    [InlineData("$SYS/broker", false)]
    public void Only_room_command_topics_are_accepted(string topic, bool valid)
    {
        Assert.Equal(valid, ClientTopic.TryParse(Encoding.UTF8.GetBytes(topic), out ClientTopic parsed));
        if (valid)
        {
            Assert.Equal(new RoomAddress("chess", "abc"), parsed.Room);
        }
    }
}
