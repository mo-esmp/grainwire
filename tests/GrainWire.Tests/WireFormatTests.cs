using System.Text;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// The server's envelopes must match the example files in docs/protocol-golden byte for byte, in both formats: the
/// JSON files, and the bytes in docs/protocol-golden/msgpack.
/// </summary>
public class WireFormatTests
{
    private const string Room = "chess/abc123";

    // The gateway's default. The JSON reader does not use it.
    private const int MaxPayloadBytes = 64 * 1024;
    private static readonly WireFormat[] s_formats = [WireFormat.Json, WireFormat.MessagePack];

    private static string Golden(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", name)).Trim();

    /// <summary>Holds what is rendered in each format to the example of that format.</summary>
    private static void AssertGolden(string name, Func<WireFormat, byte[]> render)
    {
        Assert.Equal(Golden(name + ".json"), Encoding.UTF8.GetString(render(WireFormat.Json)));
        Assert.Equal(Golden(Path.Combine("msgpack", name + ".hex")), Convert.ToHexStringLower(render(WireFormat.MessagePack)));
    }

    private static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    private static DeliveryBatch Batch() => new() { Room = Room, Incarnation = "c1a0", Epoch = "7f30" };

    [Fact]
    public void Events_match_the_golden_files()
    {
        DeliveryItem moved = new() { Type = "moved", Data = Json("""{"from":"e2","to":"e4"}""") };
        AssertGolden("event", format => new EventTemplate(Batch(), moved, format).Render(42));

        DeliveryItem ping = new() { Type = "ping" };
        AssertGolden("event-no-data", format => new EventTemplate(Batch(), ping, format).Render(43));

        DeliveryItem presence = new() { Type = Wire.Types.Presence, Data = FrameworkJson.Serialize(new PresenceNotice("bob", "reconnecting", "black")) };
        AssertGolden("presence", format => new EventTemplate(Batch(), presence, format).Render(44));
    }

    /// <summary>The gateway checks an event against its size limit before it makes each member's copy.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(123_456)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(uint.MaxValue)]
    [InlineData(uint.MaxValue + 1L)]
    [InlineData(long.MaxValue)]
    public void The_length_of_an_event_is_known_without_rendering_it(long seq)
    {
        foreach (WireFormat format in s_formats)
        {
            EventTemplate withData = new(Batch(), new DeliveryItem { Type = "moved", Data = Json("""{"from":"e2","to":"e4"}""") }, format);
            Assert.Equal(withData.Render(seq).Length, withData.Length(seq));

            EventTemplate withoutData = new(Batch(), new DeliveryItem { Type = "ping" }, format);
            Assert.Equal(withoutData.Render(seq).Length, withoutData.Length(seq));
        }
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
        AssertGolden("snapshot", format => Envelopes.Snapshot(Room, snapshot, format));
    }

    [Fact]
    public void Replies_match_the_golden_files()
    {
        RoomReply ok = RoomReply.Ok(data: Json("""{"accepted":true}"""));
        ok.Incarnation = "c1a0";
        AssertGolden("reply-ok", format => Envelopes.Reply(Room, "0b6e", ok, format));
        AssertGolden("reply-rejected", format => Envelopes.Reply(Room, "0b6e", RoomReply.Rejected(Wire.Codes.Rejected, "illegal move"), format));
        AssertGolden("reply-error", format => Envelopes.Reply(Room, "0b6e", RoomReply.Error(Wire.Codes.RoomNotFound), format));

        // A reply that follows a snapshot says which one: the snapshot can be lost on the way while the reply arrives.
        RoomReply resynced = RoomReply.Ok(Wire.Codes.Resynced);
        resynced.Incarnation = "c1a0";
        resynced.Snapshot = new SnapshotData { Incarnation = "c1a0", Epoch = "7f30", At = 41 };
        AssertGolden("reply-resynced", format => Envelopes.Reply(Room, "0b6e", resynced, format));
    }

    [Fact]
    public void A_kept_event_carries_its_history_position_after_the_sequence_number()
    {
        DeliveryItem said = new() { Type = "said", Data = Json("""{"text":"hi"}"""), History = 1007 };
        AssertGolden("event-kept", format => new EventTemplate(Batch(), said, format).Render(42));

        // Also without a payload, and the length is still known without rendering.
        EventTemplate cleared = new(Batch(), new DeliveryItem { Type = "cleared", History = 12 }, WireFormat.Json);
        Assert.Equal("""{"t":"cleared","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":7,"h":12}""", Encoding.UTF8.GetString(cleared.Render(7)));
        Assert.Equal(cleared.Render(123_456).Length, cleared.Length(123_456));
        Assert.Equal(new EventTemplate(Batch(), said, WireFormat.Json).Render(long.MaxValue).Length, new EventTemplate(Batch(), said, WireFormat.Json).Length(long.MaxValue));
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
        AssertGolden("snapshot-missed", format => Envelopes.Snapshot(Room, snapshot, format));

        // A room that keeps events names its history position in every snapshot, and nothing more when the client
        // did not say where it is. A client that missed nothing gets its place back and no events.
        snapshot.CatchUp = null;
        Assert.Contains("\"at\":0,\"h\":1010,\"d\":", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot, WireFormat.Json)));
        snapshot.CatchUp = new KeptCatchUp { After = 1010 };
        Assert.Contains("\"at\":0,\"h\":1010,\"after\":1010,\"d\":", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, snapshot, WireFormat.Json)));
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
        AssertGolden("reply-history", format => Envelopes.Reply(Room, "0b6e", page, format));

        // The last page names no next one, and an empty page is still a page.
        page.Page = new KeptPage();
        Assert.EndsWith("\"ri\":\"c1a0\",\"events\":[]}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", page, WireFormat.Json)));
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
        Assert.True(Envelopes.Snapshot(Room, Snapshot(24 * 1024), WireFormat.Json).Length > budget);
        string trimmed = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(24 * 1024), WireFormat.Json, budget));
        Assert.True(trimmed.Length <= budget);
        Assert.Contains("\"at\":7,\"h\":101,\"after\":100,\"gap\":true,\"d\":", trimmed);
        Assert.DoesNotContain("\"missed\"", trimmed);

        // Of several, the newest that fit stay.
        trimmed = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(6000, 6000, 6000, 6000), WireFormat.Json, budget));
        Assert.True(trimmed.Length <= budget);
        Assert.Contains("\"gap\":true", trimmed);
        Assert.DoesNotContain("\"h\":101,\"d\"", trimmed);
        Assert.DoesNotContain("\"h\":102,\"d\"", trimmed);
        Assert.Contains("\"missed\":[{\"t\":\"said\",\"h\":103,", trimmed);
        Assert.Contains("{\"t\":\"said\",\"h\":104,", trimmed);

        // A catch-up that fits is sent whole, and a snapshot that does not fit even alone is sent as it always was.
        string whole = Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(1000, 1000), WireFormat.Json, budget));
        Assert.DoesNotContain("\"gap\"", whole);
        Assert.Contains("\"h\":101,\"d\"", whole);
        Assert.DoesNotContain("\"missed\"", Encoding.UTF8.GetString(Envelopes.Snapshot(Room, Snapshot(1000), WireFormat.Json, 1024)));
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
        string trimmed = Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: null, 3000, 3000, 3000, 3000), WireFormat.Json, 8192));
        Assert.True(trimmed.Length <= 8192);
        Assert.Contains("\"events\":[{\"t\":\"said\",\"h\":52,", trimmed);
        Assert.Contains("{\"t\":\"said\",\"h\":53,", trimmed);
        Assert.EndsWith("],\"next\":52}", trimmed);

        // An event the connection can never take is passed over, or the same request would be answered so for ever.
        trimmed = Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: 40, 9000), WireFormat.Json, 8192));
        Assert.EndsWith("\"events\":[],\"next\":50}", trimmed);

        // A page that fits keeps what the room said.
        Assert.EndsWith("],\"next\":40}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: 40, 3000, 3000), WireFormat.Json, 8192)));
        Assert.EndsWith("]}", Encoding.UTF8.GetString(Envelopes.Reply(Room, "0b6e", Page(next: null, 3000), WireFormat.Json, 8192)));
    }

    /// <summary>
    /// The MessagePack of a payload can be larger than its JSON, when it is mostly fractions, or much smaller. What is
    /// left out is as little as makes the message fit in its own bytes: with one event more it would not.
    /// </summary>
    [Theory]
    [InlineData("0.5")]    // 4 bytes with its comma, and 9 in MessagePack
    [InlineData("1")]      // 2 bytes, and 1
    [InlineData("false")]  // 6 bytes, and 1
    [InlineData("\"\\u0001\"")]
    public void A_catch_up_and_a_page_are_cut_by_their_bytes_in_MessagePack_and_no_more_than_needed(string element)
    {
        byte[] data = Json("[" + string.Join(',', Enumerable.Repeat(element, 200)) + "]");
        List<KeptEvent> events = [.. Enumerable.Range(1, 20).Select(i => new KeptEvent { Type = "said", History = 120 + i, Data = data })];
        MemberInfo alice = new() { Player = "alice", Status = PresenceStatus.Online };
        SnapshotData Snapshot(int skipped) => new()
        {
            Incarnation = "c1a0",
            Epoch = "9b21",
            At = 7,
            Members = [alice],
            You = alice,
            History = 140,
            CatchUp = new KeptCatchUp { After = 120, Missed = events[skipped..], Gap = skipped > 0 },
        };
        RoomReply Page(int skipped)
        {
            RoomReply page = RoomReply.Ok(Wire.Codes.History);
            page.Page = new KeptPage { Events = events[skipped..], Next = skipped > 0 ? events[skipped].History : null };
            return page;
        }

        for (int skipped = 1; skipped < events.Count; skipped++)
        {
            // What a message with exactly this many events left out is, when nothing has to be cut.
            byte[] snapshot = Envelopes.Snapshot(Room, Snapshot(skipped), WireFormat.MessagePack);
            byte[] page = Envelopes.Reply(Room, "0b6e", Page(skipped), WireFormat.MessagePack);
            Assert.Equal(Convert.ToHexString(snapshot), Convert.ToHexString(Envelopes.Snapshot(Room, Snapshot(0), WireFormat.MessagePack, snapshot.Length + 2)));
            Assert.Equal(Convert.ToHexString(page), Convert.ToHexString(Envelopes.Reply(Room, "0b6e", Page(0), WireFormat.MessagePack, page.Length + 2)));
        }

        // Nothing fits: the snapshot is sent as it is, and the page says where the one before it ends.
        Assert.DoesNotContain("\"missed\"", OutboundText.Of(Envelopes.Snapshot(Room, Snapshot(0), WireFormat.MessagePack, 20)));
        Assert.EndsWith("\"events\":[],\"next\":140}", OutboundText.Of(Envelopes.Reply(Room, "0b6e", Page(0), WireFormat.MessagePack, 90)));
    }

    /// <summary>
    /// What MessagePack cannot carry is taken out before a message is cut to its size: a catch-up starts after the last
    /// such event, a page loses that event alone, and neither has fewer events than its size asks for.
    /// </summary>
    [Theory]
    [InlineData("1e400")]
    [InlineData("\"\\ud83d\"")]
    [InlineData("nonsense")]
    [InlineData(" ")]
    [InlineData("levels")]
    public void A_kept_event_that_MessagePack_cannot_carry_is_left_out_before_the_message_is_cut_to_its_size(string payload)
    {
        // 510 levels are fine on their own, and one too many inside the three of the message around them.
        byte[] bad = Json(payload == "levels" ? new string('[', 510) + new string(']', 510) : payload);
        byte[] good = Json("\"" + new string('m', 100) + "\"");
        MemberInfo alice = new() { Player = "alice", Status = PresenceStatus.Online };

        // Events 1 to 6, of which 2 and 4 cannot be carried.
        List<KeptEvent> events = [.. Enumerable.Range(1, 6).Select(i => new KeptEvent { Type = "said", History = i, Data = i is 2 or 4 ? bad : good })];
        List<KeptEvent> Only(params int[] positions) => [.. positions.Select(position => events[position - 1])];
        byte[] Snapshot(List<KeptEvent> missed, bool gap, int maxBytes = int.MaxValue) => Envelopes.Snapshot(
            Room,
            new SnapshotData { Members = [alice], You = alice, History = 6, View = Json("7"), CatchUp = new KeptCatchUp { Missed = missed, Gap = gap } },
            WireFormat.MessagePack,
            maxBytes);
        byte[] Page(List<KeptEvent> page, long? next, int maxBytes = int.MaxValue)
        {
            RoomReply reply = RoomReply.Ok(Wire.Codes.History);
            reply.Page = new KeptPage { Events = page, Next = next };
            return Envelopes.Reply(Room, "0b6e", reply, WireFormat.MessagePack, maxBytes);
        }

        static void AssertSame(byte[] expected, byte[] actual) => Assert.Equal(OutboundText.Of(expected), OutboundText.Of(actual));

        // Room for everything: only what cannot be carried decides.
        AssertSame(Snapshot(Only(5, 6), gap: true), Snapshot(events, gap: false));
        AssertSame(Snapshot([], gap: true), Snapshot(events[..4], gap: false));
        AssertSame(Page(Only(1, 3, 5, 6), next: null), Page(events, next: null));
        AssertSame(Page(Only(1, 3, 5, 6), next: 1), Page(events, next: 1));

        // The oldest and the newest of a page: the next page is where it was.
        AssertSame(Page(Only(3), next: 2), Page(events[1..4], next: 2));
        AssertSame(Page([], next: 4), Page(Only(4), next: 4));
        AssertSame(Page([], next: null), Page(Only(4), next: null));

        // Less room than the rest takes: the size decides from there on.
        byte[] smaller = Snapshot(Only(6), gap: true);
        AssertSame(smaller, Snapshot(events, gap: false, smaller.Length));
        AssertSame(Snapshot([], gap: true), Snapshot(events, gap: false, smaller.Length - 1));

        // A page goes on from its first event that is left, over the ones that cannot be carried.
        foreach (int[] left in new int[][] { [3, 5, 6], [5, 6], [6] })
        {
            byte[] cut = Page(Only(left), next: left[0]);
            AssertSame(cut, Page(events, next: null, cut.Length));
        }

        // Not even the newest fits: the page before this one ends before it, so that the client passes it.
        AssertSame(Page([], next: 6), Page(events, next: null, Page(Only(6), next: 6).Length - 1));
        AssertSame(Page([], next: 3), Page(events[1..4], next: 2, 90));
    }

    /// <summary>
    /// The text of this payload makes the message around it valid, so that the whole can be converted and the payload
    /// alone cannot. To cut the message to its size must not throw for it.
    /// </summary>
    [Fact]
    public void A_kept_event_that_only_the_message_around_it_makes_valid_does_not_stop_the_cut()
    {
        KeptEvent odd = new() { Type = "said", History = 1, Data = Json("1,\"x\":2") };
        KeptEvent good = new() { Type = "said", History = 2, Data = Json("\"" + new string('m', 100) + "\"") };
        RoomReply reply = RoomReply.Ok(Wire.Codes.History);
        reply.Page = new KeptPage { Events = [odd, good] };

        int whole = Envelopes.Reply(Room, "0b6e", reply, WireFormat.MessagePack).Length;
        string cut = OutboundText.Of(Envelopes.Reply(Room, "0b6e", reply, WireFormat.MessagePack, whole - 1));

        Assert.Contains("\"events\":[{\"t\":\"said\",\"h\":2,", cut);
        Assert.EndsWith("],\"next\":2}", cut);
    }

    /// <summary>Everything the gateway renders says in MessagePack what it says in JSON, whatever the texts and payloads hold.</summary>
    [Fact]
    public void Every_envelope_in_MessagePack_is_the_conversion_of_the_one_in_JSON()
    {
        Random random = new(51);
        string[] texts = ["said", "", "漢字", "a\"\\\n", new string('x', 300), "half \ud83d of a pair"];
        for (int i = 0; i < 300; i++)
        {
            string Text() => texts[random.Next(texts.Length)];
            byte[]? Data() => random.Next(4) == 0 ? null : Json(MessagePackSample.RandomJson(random));
            DeliveryBatch batch = new() { Room = "chess/" + Text(), Incarnation = Text(), Epoch = Text() };
            DeliveryItem item = new() { Type = Text(), Data = Data(), History = random.Next(3) == 0 ? 0 : random.NextInt64() };
            long seq = random.NextInt64() >> random.Next(63);
            AssertConverted(format => new EventTemplate(batch, item, format).Render(seq));
            AssertConverted(format => Envelopes.Notice(batch, item, format));
            AssertConverted(format => Envelopes.Closed(batch.Room, batch.Incarnation, "ended", item.Type, format));
        }

        static void AssertConverted(Func<WireFormat, byte[]> render) =>
            Assert.Equal(
                Convert.ToHexString(JsonToMessagePack.Convert(render(WireFormat.Json))),
                Convert.ToHexString(render(WireFormat.MessagePack)));
    }

    [Theory]
    [InlineData("{\"open\":")]
    [InlineData("1e400")]
    [InlineData("\"\\ud83d\"")]
    [InlineData("nonsense")]
    public void A_payload_that_MessagePack_cannot_carry_throws_there_and_goes_out_in_JSON_as_it_is(string payload)
    {
        DeliveryItem item = new() { Type = "said", Data = Json(payload) };
        RoomReply reply = RoomReply.Ok(data: item.Data);
        MemberInfo alice = new() { Player = "alice", Status = PresenceStatus.Online };
        SnapshotData snapshot = new() { View = item.Data, Members = [alice], You = alice };
        Func<WireFormat, byte[]>[] renders =
        [
            format => new EventTemplate(Batch(), item, format).Render(1),
            format => Envelopes.Notice(Batch(), item, format),
            format => Envelopes.Reply(Room, "0b6e", reply, format),
            format => Envelopes.Snapshot(Room, snapshot, format),
        ];
        foreach (Func<WireFormat, byte[]> render in renders)
        {
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => render(WireFormat.MessagePack));
            Assert.Contains("\"d\":" + payload, Encoding.UTF8.GetString(render(WireFormat.Json)));
        }
    }

    [Fact]
    public void Closure_notices_match_the_golden_file()
    {
        DeliveryItem item = new() { Type = Wire.Types.Closed, Sequenced = false, Data = FrameworkJson.Serialize(new ClosedNotice("kicked", "bye")) };
        AssertGolden("closed", format => Envelopes.Notice(Batch(), item, format));
        AssertGolden("closed", format => Envelopes.Closed(Room, "c1a0", "kicked", "bye", format));
    }

    [Fact]
    public void Everything_from_a_user_channel_names_it_as_the_client_does_and_never_names_its_user()
    {
        // The channel's key holds the player id, which may be anything (here an e-mail address). On the wire it is
        // always "$user/me".
        DeliveryBatch batch = new() { Room = "$user/alice@example.com", Incarnation = "c1a0", Epoch = "7f30" };
        DeliveryItem invite = new() { Type = "invite", Data = Json("""{"game":"abc123"}"""), History = 12 };
        AssertGolden("event-user", format => new EventTemplate(batch, invite, format).Render(3));

        const string key = "$user/alice@example.com";
        MemberInfo alice = new() { Player = "alice@example.com", Status = PresenceStatus.Online };
        SnapshotData snapshot = new() { Incarnation = "c1a0", Epoch = "7f30", Members = [alice], You = alice };
        foreach (WireFormat format in s_formats)
        {
            Assert.Contains("\"room\":\"$user/me\"", OutboundText.Of(Envelopes.Snapshot(key, snapshot, format)));
            Assert.Contains("\"room\":\"$user/me\"", OutboundText.Of(Envelopes.Reply(key, "0b6e", RoomReply.Ok(), format)));
            Assert.Contains("\"room\":\"$user/me\"", OutboundText.Of(Envelopes.Closed(key, "c1a0", "ended", null, format)));
        }

        DeliveryItem closed = new() { Type = Wire.Types.Closed, Sequenced = false, Data = FrameworkJson.Serialize(new ClosedNotice("ended", null)) };
        Assert.Contains("\"room\":\"$user/me\"", Encoding.UTF8.GetString(Envelopes.Notice(batch, closed, WireFormat.Json)));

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
        Assert.True(ClientMessage.TryParse(Json(Golden("client-join.json")), WireFormat.Json, MaxPayloadBytes, out ClientMessage? join));
        Assert.Equal("0b6e", join.CommandId);
        Assert.True(join.Create);
        Assert.Equal("""{"minutes":10}""", Encoding.UTF8.GetString(join.Options!));
        Assert.Equal("""{"role":"player"}""", Encoding.UTF8.GetString(join.JoinData!));

        Assert.True(ClientMessage.TryParse(Json(Golden("client-command.json")), WireFormat.Json, MaxPayloadBytes, out ClientMessage? command));
        Assert.Equal("c1a0", command.Incarnation);
        Assert.False(command.NoReply);
        Assert.Equal("""{"from":"e2","to":"e4"}""", Encoding.UTF8.GetString(command.Data!));

        Assert.True(ClientMessage.TryParse(Json(Golden("client-sync.json")), WireFormat.Json, MaxPayloadBytes, out ClientMessage? sync));
        Assert.Equal(("c1a0", "7f30", 42L), (sync.Incarnation, sync.Epoch, sync.Seq));
        Assert.Null(sync.History);

        Assert.True(ClientMessage.TryParse(Json(Golden("client-rejoin.json")), WireFormat.Json, MaxPayloadBytes, out ClientMessage? rejoin));
        Assert.False(rejoin.Create);
        Assert.Equal(("c1a0", 1004L), (rejoin.Incarnation, rejoin.History));
        Assert.False(rejoin.BadHistoryNumber);

        Assert.True(ClientMessage.TryParse(Json(Golden("client-history.json")), WireFormat.Json, MaxPayloadBytes, out ClientMessage? history));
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
        Assert.True(ClientMessage.TryParse(Json(payload), WireFormat.Json, MaxPayloadBytes, out ClientMessage? message));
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
        Assert.True(ClientMessage.TryParse(ReadOnlyMemory<byte>.Empty, WireFormat.Json, MaxPayloadBytes, out ClientMessage? empty));
        Assert.Null(empty.CommandId);
        Assert.False(ClientMessage.TryParse(Json("[1,2]"), WireFormat.Json, MaxPayloadBytes, out _));
        Assert.False(ClientMessage.TryParse(Json("{not json"), WireFormat.Json, MaxPayloadBytes, out _));
        Assert.True(ClientMessage.TryParse(Json("""{"cmd":42,"d":null,"noreply":true}"""), WireFormat.Json, MaxPayloadBytes, out ClientMessage? odd));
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
        Assert.Equal(expected, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes(payload), WireFormat.Json));

        // The same answer as the full parse gives.
        string? fromFullParse = ClientMessage.TryParse(Json(payload), WireFormat.Json, MaxPayloadBytes, out ClientMessage? message) && !message.NoReply ? message.CommandId : null;
        Assert.Equal(fromFullParse, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes(payload), WireFormat.Json));
    }

    [Fact]
    public void A_command_id_that_is_too_long_is_not_answered()
    {
        string longest = new('a', 128);
        Assert.Equal(longest, ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes($$"""{"cmd":"{{longest}}"}"""), WireFormat.Json));
        Assert.Null(ClientMessage.ReplyTarget(Encoding.UTF8.GetBytes($$"""{"cmd":"{{longest}}a"}"""), WireFormat.Json));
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
