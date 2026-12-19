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
    public void A_kept_event_carries_its_history_position_after_the_sequence_number()
    {
        DeliveryItem said = new() { Type = "said", Data = Json("""{"text":"hi"}"""), History = 1007 };
        Assert.Equal(Golden("event-kept.json"), Encoding.UTF8.GetString(new EventTemplate(Batch(), said).Render(42)));

        // Also without a payload, and the length is still known without rendering.
        EventTemplate cleared = new(Batch(), new DeliveryItem { Type = "cleared", History = 12 });
        Assert.Equal("""{"t":"cleared","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":7,"h":12}""", Encoding.UTF8.GetString(cleared.Render(7)));
        Assert.Equal(cleared.Render(123_456).Length, cleared.Length(123_456));
        Assert.Equal(new EventTemplate(Batch(), said).Render(long.MaxValue).Length, new EventTemplate(Batch(), said).Length(long.MaxValue));
    }

    [Fact]
    public void A_snapshot_with_a_catch_up_matches_the_golden_file()
    {
        MemberInfo alice = new() { Player = "alice", Role = "white", Status = PresenceStatus.Online };
        SnapshotData snapshot = new()
        {
            Incarnation = "c1a0",
            Epoch = "9b21",
            At = 0,
            View = Json("""{"value":3}"""),
            Members = [alice, new MemberInfo { Player = "bob", Status = PresenceStatus.Reconnecting }],
            You = alice,
            History = 1010,
            CatchUp = new KeptCatchUp
            {
                After = 1004,
                Missed = [new KeptEvent { Type = "said", History = 1005, Data = Json("""{"text":"a"}""") }, new KeptEvent { Type = "cleared", History = 1009 }],
                Gap = true,
            },
        };
        Assert.Equal(Golden("snapshot-missed.json"), Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot)));

        // A room that keeps events names its history position in every snapshot, and nothing more when the client
        // did not say where it is. A client that missed nothing gets its place back and no events.
        snapshot.CatchUp = null;
        Assert.Contains("\"at\":0,\"h\":1010,\"d\":", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot)));
        snapshot.CatchUp = new KeptCatchUp { After = 1010 };
        Assert.Contains("\"at\":0,\"h\":1010,\"after\":1010,\"d\":", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot)));
    }

    [Fact]
    public void A_page_of_history_matches_the_golden_file()
    {
        RoomReply page = RoomReply.Ok(Wire.Codes.History);
        page.Incarnation = "c1a0";
        page.Page = new KeptPage
        {
            Events = [new KeptEvent { Type = "said", History = 998, Data = Json("""{"text":"a"}""") }, new KeptEvent { Type = "cleared", History = 1001 }],
            Next = 998,
        };
        Assert.Equal(Golden("reply-history.json"), Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", page)));

        // The last page names no next one, and an empty page is still a page.
        page.Page = new KeptPage();
        Assert.EndsWith("\"ri\":\"c1a0\",\"events\":[]}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", page)));
    }

    [Fact]
    public void A_catch_up_that_does_not_fit_the_connection_loses_its_oldest_events_and_says_so()
    {
        MemberInfo alice = new() { Player = "alice", Status = PresenceStatus.Online };
        SnapshotData Snapshot(params int[] sizes) => new()
        {
            Incarnation = "c1a0",
            Epoch = "9b21",
            At = 7,
            View = Json("\"" + new string('v', 48 * 1024) + "\""),
            Members = [alice],
            You = alice,
            History = 100 + sizes.Length,
            CatchUp = new KeptCatchUp
            {
                After = 100,
                Missed = [.. sizes.Select((size, i) => new KeptEvent { Type = "said", History = 101 + i, Data = Json("\"" + new string('m', size) + "\"") })],
            },
        };
        const int budget = 64 * 1024;

        // A view of 48 KiB fits, and so does an event of 24 KiB. Together they do not: the event is left out, the
        // snapshot says there is a gap, and it is the size of a snapshot that had nothing to catch up with.
        Assert.True(Envelopes.Snapshot(Room, Snapshot(24 * 1024)).Length > budget);
        string trimmed = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(24 * 1024), budget));
        Assert.True(trimmed.Length <= budget);
        Assert.Contains("\"at\":7,\"h\":101,\"after\":100,\"gap\":true,\"d\":", trimmed);
        Assert.DoesNotContain("\"missed\"", trimmed);

        // Of several, the newest that fit stay.
        trimmed = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(6000, 6000, 6000, 6000), budget));
        Assert.True(trimmed.Length <= budget);
        Assert.Contains("\"gap\":true", trimmed);
        Assert.DoesNotContain("\"h\":101,\"d\"", trimmed);
        Assert.DoesNotContain("\"h\":102,\"d\"", trimmed);
        Assert.Contains("\"missed\":[{\"t\":\"said\",\"h\":103,", trimmed);
        Assert.Contains("{\"t\":\"said\",\"h\":104,", trimmed);

        // A catch-up that fits is sent whole, and a snapshot that does not fit even alone is sent as it always was.
        string whole = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(1000, 1000), budget));
        Assert.DoesNotContain("\"gap\"", whole);
        Assert.Contains("\"h\":101,\"d\"", whole);
        Assert.DoesNotContain("\"missed\"", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(1000), 1024)));
    }

    [Fact]
    public void A_page_of_history_that_does_not_fit_the_connection_loses_its_oldest_events_and_names_where_to_go_on()
    {
        RoomReply Page(long? next, params int[] sizes)
        {
            RoomReply page = RoomReply.Ok(Wire.Codes.History);
            page.Page = new KeptPage
            {
                Events = [.. sizes.Select((size, i) => new KeptEvent { Type = "said", History = 50 + i, Data = Json("\"" + new string('m', size) + "\"") })],
                Next = next,
            };
            return page;
        }

        // Four events of 3,000 bytes for a connection that takes 8,192: the two newest stay, and the page before
        // this one now ends at the first of them, whatever the room had named.
        string trimmed = Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: null, 3000, 3000, 3000, 3000), 8192));
        Assert.True(trimmed.Length <= 8192);
        Assert.Contains("\"events\":[{\"t\":\"said\",\"h\":52,", trimmed);
        Assert.Contains("{\"t\":\"said\",\"h\":53,", trimmed);
        Assert.EndsWith("],\"next\":52}", trimmed);

        // An event the connection can never take is passed over, or the same request would be answered so for ever.
        trimmed = Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: 40, 9000), 8192));
        Assert.EndsWith("\"events\":[],\"next\":50}", trimmed);

        // A page that fits keeps what the room said.
        Assert.EndsWith("],\"next\":40}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: 40, 3000, 3000), 8192)));
        Assert.EndsWith("]}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: null, 3000), 8192)));
    }

    [Fact]
    public void Closure_notices_match_the_golden_file()
    {
        DeliveryItem item = new() { Type = Wire.Types.Closed, Sequenced = false, Data = FrameworkJson.Serialize(new ClosedNotice("kicked", "bye")) };
        Assert.Equal(Golden("closed.json"), Encoding.UTF8.GetString(Envelopes.Notice(Batch(), item)));
        Assert.Equal(Golden("closed.json"), Encoding.UTF8.GetString(Envelopes.Closed(Room, "c1a0", "kicked", "bye")));
    }

    [Fact]
    public void Everything_from_a_user_channel_names_it_as_the_client_does_and_never_names_its_user()
    {
        // The channel's key holds the player id, which may be anything (here an e-mail address). On the wire it is
        // always "$user/me".
        DeliveryBatch batch = new() { Room = "$user/alice@example.com", Incarnation = "c1a0", Epoch = "7f30" };
        DeliveryItem invite = new() { Type = "invite", Data = Json("""{"game":"abc123"}"""), History = 12 };
        EventTemplate template = new(batch, invite);
        Assert.Equal(Golden("event-user.json"), Encoding.UTF8.GetString(template.Render(3)));
        Assert.Equal(template.Render(3).Length, template.Length(3));

        const string key = "$user/alice@example.com";
        MemberInfo alice = new() { Player = "alice@example.com", Status = PresenceStatus.Online };
        SnapshotData snapshot = new() { Incarnation = "c1a0", Epoch = "7f30", Members = [alice], You = alice };
        Assert.Contains("\"room\":\"$user/me\"", Encoding.UTF8.GetString(Envelopes.Snapshot(key, snapshot)));
        Assert.Contains("\"room\":\"$user/me\"", Encoding.UTF8.GetString(Envelopes.Reply(key, "0b6e", RoomReply.Ok())));
        Assert.Contains("\"room\":\"$user/me\"", Encoding.UTF8.GetString(Envelopes.Closed(key, "c1a0", "ended", null)));
        DeliveryItem closed = new() { Type = Wire.Types.Closed, Sequenced = false, Data = FrameworkJson.Serialize(new ClosedNotice("ended", null)) };
        Assert.Contains("\"room\":\"$user/me\"", Encoding.UTF8.GetString(Envelopes.Notice(batch, closed)));

        // A room whose key only looks a little like one is named as it is.
        Assert.Equal(("chess/$user", "$user/me", "$user/me"), (UserChannel.WireName("chess/$user"), UserChannel.WireName("$user/x"), UserChannel.WireName("$user/")));
        Assert.Equal("$users/x", UserChannel.WireName("$users/x"));
    }

    [Theory]
    [InlineData("rooms/$user/me/sys/join", "join")]
    [InlineData("rooms/$user/me/sys/sync", "sync")]
    [InlineData("rooms/$user/me/sys/history", "history")]
    [InlineData("rooms/$user/me/sys/leave", "leave")]
    public void The_user_channel_topic_is_parsed_and_named_by_its_wire_name(string topic, string name)
    {
        Assert.True(ClientTopic.TryParse(Encoding.UTF8.GetBytes(topic), out ClientTopic parsed));
        Assert.True(parsed.IsUserChannel);
        Assert.Equal((new RoomAddress("$user", "me"), TopicKind.System, name), (parsed.Room, parsed.Kind, parsed.Name));
        Assert.True(ClientTopic.TryParse("rooms/chess/abc/sys/join"u8, out parsed));
        Assert.False(parsed.IsUserChannel);
    }

    [Theory]
    [InlineData("rooms/$user/me/cmd/notify")]   // the channel takes no commands
    [InlineData("rooms/$user/bob/sys/join")]    // nor can anyone name someone else's
    [InlineData("rooms/$user/alice@example.com/sys/join")]
    [InlineData("rooms/$room/me/sys/join")]
    [InlineData("rooms/user/$me/sys/join")]
    [InlineData("rooms/$USER/me/sys/join")]
    [InlineData("rooms/$user/me/sys/jo$n")]
    public void Other_topics_that_look_like_the_user_channel_are_refused(string topic)
    {
        Assert.False(ClientTopic.TryParse(Encoding.UTF8.GetBytes(topic), out _));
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
        Assert.Null(sync.History);

        Assert.True(ClientMessage.TryParse(Json(Golden("client-rejoin.json")), out ClientMessage? rejoin));
        Assert.False(rejoin.Create);
        Assert.Equal(("c1a0", 1004L), (rejoin.Incarnation, rejoin.History));
        Assert.False(rejoin.BadHistoryNumber);

        Assert.True(ClientMessage.TryParse(Json(Golden("client-history.json")), out ClientMessage? history));
        Assert.Equal(("c1a0", 1005L, 50), (history.Incarnation, history.Before, history.Limit));
        Assert.False(history.BadHistoryNumber);
    }

    [Theory]
    [InlineData("""{"h":0}""", false)]
    [InlineData("""{"h":null,"before":null,"limit":null}""", false)]
    [InlineData("""{"before":1,"limit":1}""", false)]
    [InlineData("""{"limit":100}""", false)]
    [InlineData("""{"h":-1}""", true)]
    [InlineData("""{"h":1.5}""", true)]
    [InlineData("""{"h":"7"}""", true)]
    [InlineData("""{"h":99999999999999999999}""", true)]
    [InlineData("""{"before":0}""", true)]
    [InlineData("""{"limit":0}""", true)]
    [InlineData("""{"limit":101}""", true)]
    [InlineData("""{"limit":true}""", true)]
    public void A_history_number_that_is_out_of_range_is_noticed(string payload, bool bad)
    {
        Assert.True(ClientMessage.TryParse(Json(payload), out ClientMessage? message));
        Assert.Equal(bad, message.BadHistoryNumber);
        if (bad)
        {
            Assert.Null(message.History);
            Assert.Null(message.Before);
            Assert.Null(message.Limit);
        }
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
    [InlineData("rooms/chess/abc/sys/history", "history")]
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
