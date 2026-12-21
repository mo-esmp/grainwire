using System.Buffers;
using System.Text;
using System.Text.Json;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// The contract with a rules service (version 1): the requests and the signature match the example files in
/// docs/rules-golden byte for byte, and a decision is read and checked whole before anything is applied.
/// </summary>
public sealed class RulesContractTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
    private const string RoomId = "e31afe825def5fdb31ea2a402666498e";
    private static readonly byte[] s_empty = """{"white":null,"black":null}"""u8.ToArray();
    private static readonly byte[] s_two = """{"white":"alice","black":"bob"}"""u8.ToArray();

    internal static string Golden(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rules-golden", name)).Trim();

    private static string Write(RulesRequest request)
    {
        ArrayBufferWriter<byte> output = new();
        request.WriteTo(output);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static RulesRequest Request(byte[]? state, RulesInput input, IReadOnlyList<RoomMember>? members = null) =>
        new("chess", RoomId, s_now, state, members, input);

    private static RulesDecision Read(string json, string inputKind = "command", int maxStateBytes = RulesOptions.DefaultMaxStateBytes) =>
        Read(Encoding.UTF8.GetBytes(json), inputKind, maxStateBytes);

    private static RulesDecision Read(byte[] bytes, string inputKind = "command", int maxStateBytes = RulesOptions.DefaultMaxStateBytes)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bytes.Length);
        bytes.CopyTo(buffer, 0);
        return RulesDecision.Read(ArrayPool<byte>.Shared, buffer, bytes.Length, inputKind, maxStateBytes);
    }

    private static string Invalid(string json, string inputKind = "command", int maxStateBytes = RulesOptions.DefaultMaxStateBytes) =>
        Assert.Throws<RulesServiceException>(() => Read(json, inputKind, maxStateBytes)).Message;

    [Fact]
    public void Every_kind_of_request_matches_its_golden_file()
    {
        Assert.Equal(Golden("request-create.json"), Write(Request(null,
            new RulesInput("create") { Player = "alice", Data = """{"clock":300}"""u8.ToArray() })));
        Assert.Equal(Golden("request-join.json"), Write(Request(s_empty,
            new RulesInput("join") { Player = "alice", Data = """{"seat":"white"}"""u8.ToArray(), IsCreator = true })));
        Assert.Equal(Golden("request-rejoin.json"), Write(Request(s_two,
            new RulesInput("rejoin") { Player = "alice", Role = "white" })));
        Assert.Equal(Golden("request-command.json"), Write(Request(s_two,
            new RulesInput("command") { Player = "alice", Role = "white", Name = "move", Data = """{"from":"e2","to":"e4"}"""u8.ToArray() })));
        Assert.Equal(Golden("request-deadline.json"), Write(Request(s_two, new RulesInput("deadline") { Name = "flag" })));
        Assert.Equal(Golden("request-presence.json"), Write(Request(s_two,
            new RulesInput("presence") { Player = "bob", Role = "black", Status = "reconnecting" })));
        Assert.Equal(Golden("request-left.json"), Write(Request(s_two,
            new RulesInput("left") { Player = "bob", Reason = "grace-expired" })));
        Assert.Equal(Golden("request-members.json"), Write(Request(s_two,
            new RulesInput("command") { Player = "carol", Name = "chat", Data = "\"good luck\""u8.ToArray() },
            [
                new RoomMember(new PlayerId("alice"), "white", PresenceStatus.Online),
                new RoomMember(new PlayerId("bob"), "black", PresenceStatus.Reconnecting),
                new RoomMember(new PlayerId("carol"), null, PresenceStatus.Online),
            ])));
    }

    [Fact]
    public void A_time_with_a_fraction_of_a_second_is_written_as_System_Text_Json_writes_it()
    {
        string json = Write(new RulesRequest("chess", "r1", new DateTimeOffset(2026, 11, 19, 16, 48, 30, TimeSpan.Zero).AddTicks(1234567), null, null,
            new RulesInput("deadline") { Name = "flag" }));
        Assert.Contains("\"now\":\"2026-11-19T16:48:30.1234567+00:00\"", json, StringComparison.Ordinal);
        Assert.Contains(JsonSerializer.Serialize(new DateTimeOffset(2026, 11, 19, 16, 48, 30, TimeSpan.Zero).AddTicks(1234567)), json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_client_payload_that_is_not_JSON_is_refused_and_one_that_is_goes_in_as_sent()
    {
        RulesRequest bad = Request(null, new RulesInput("command") { Player = "alice", Name = "move", Data = "{\"from\":"u8.ToArray() });
        Assert.Throws<RulesPayloadException>(() => Write(bad));

        // A byte that is not UTF-8 inside a string, which the JSON writer's own check lets through.
        RulesRequest notUtf8 = Request(null, new RulesInput("command") { Player = "alice", Name = "move", Data = RulesScript.NotUtf8("""{"from":"?"}""") });
        Assert.Throws<RulesPayloadException>(() => Write(notUtf8));

        // Spaces and all: a payload is passed on unchanged.
        RulesRequest spaced = Request(null, new RulesInput("command") { Player = "alice", Name = "move", Data = "{ \"from\" : \"e2\" }"u8.ToArray() });
        Assert.Contains("\"data\":{ \"from\" : \"e2\" }", Write(spaced), StringComparison.Ordinal);
    }

    [Fact]
    public void The_signature_matches_the_golden_file_and_is_computed_over_the_prefix_and_the_body_in_one_buffer()
    {
        using JsonDocument golden = JsonDocument.Parse(Golden("signature.json"));
        JsonElement root = golden.RootElement;
        string secret = root.GetProperty("secret").GetString()!;
        long timestamp = long.Parse(root.GetProperty("timestamp").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        string body = root.GetProperty("body").GetString()!;
        string expected = root.GetProperty("signature").GetString()!;
        Assert.Equal(Golden("request-command.json"), body);

        RulesSigner signer = new(secret);
        Assert.Equal(expected, signer.Sign(Encoding.UTF8.GetBytes($"{timestamp}.{body}")));

        // As the client builds it: the timestamp and the dot, then the request written right after them.
        using PooledBufferWriter writer = new(ArrayPool<byte>.Shared, 64);
        int offset = RulesSigner.WritePrefix(writer, timestamp);
        Request(s_two, new RulesInput("command") { Player = "alice", Role = "white", Name = "move", Data = """{"from":"e2","to":"e4"}"""u8.ToArray() })
            .WriteTo(writer);
        Assert.Equal(body, Encoding.UTF8.GetString(writer.WrittenSpan[offset..]));
        Assert.Equal(expected, signer.Sign(writer.WrittenSpan));
    }

    [Fact]
    public void The_golden_decision_for_a_command_is_read_with_every_field_and_effect()
    {
        using RulesDecision decision = Read(Golden("decision-command.json"));
        Assert.False(decision.IsRejection);
        Assert.Equal("""{"white":"alice","black":"bob","moves":["e4"]}""", decision.State.GetRawText());
        Assert.True(decision.SetsViews);
        Assert.False(decision.StateIsPublicView);
        Assert.Equal("serverNow", decision.ClockField);
        Assert.Equal("""{"san":"e4"}""", decision.Reply.GetRawText());
        Assert.Null(decision.Role);

        RulesView[] views = RulesViews.CopyOf(decision);
        Assert.Equal(["*", "alice"], views.Select(v => v.Player));
        Assert.Equal("""{"moves":["e4"],"notes":"mine","serverNow":null}""", Encoding.UTF8.GetString(views[1].Json));

        RulesEffect[] effects = decision.Effects;
        Assert.Equal(
            [RulesEffectKind.Broadcast, RulesEffectKind.SendTo, RulesEffectKind.SetRole, RulesEffectKind.Kick, RulesEffectKind.RemoveMember,
                RulesEffectKind.Schedule, RulesEffectKind.CancelSchedule, RulesEffectKind.Close],
            effects.Select(e => e.Kind));
        Assert.Equal(("moved", "alice", true, """{"san":"e4"}"""), (effects[0].Name, effects[0].Except, effects[0].Keep, effects[0].Data.GetRawText()));
        Assert.Equal(("alice", "noted", true, "[1,2]"), (effects[1].Player, effects[1].Name, effects[1].Keep, effects[1].Data.GetRawText()));
        Assert.Equal(("carol", "spectator"), (effects[2].Player, effects[2].Role));
        Assert.Equal(("mallory", "Flooding the chat."), (effects[3].Player, effects[3].Reason));
        Assert.Equal("dave", effects[4].Player);
        Assert.Equal(("flag", new DateTimeOffset(2026, 12, 21, 10, 5, 0, TimeSpan.Zero)), (effects[5].Name, effects[5].At));
        Assert.Equal("draw-offer", effects[6].Name);
        Assert.Equal("Game over.", effects[7].Reason);
    }

    [Fact]
    public void The_golden_join_rejection_and_minimal_decisions_are_read()
    {
        using (RulesDecision join = Read(Golden("decision-join.json"), "join"))
        {
            Assert.Equal("white", join.Role);
            Assert.True(join.StateIsPublicView);
            Assert.True(join.SetsViews);
            Assert.Empty(join.Effects);
        }

        using (RulesDecision rejected = Read(Golden("decision-rejected.json")))
        {
            Assert.True(rejected.IsRejection);
            Assert.Equal(("That move is not legal.", "illegal-move"), (rejected.RejectReason, rejected.RejectCode));
        }

        using RulesDecision minimal = Read(Golden("decision-minimal.json"));
        Assert.False(minimal.SetsViews);
        Assert.Equal(JsonValueKind.Undefined, minimal.Reply.ValueKind);
        Assert.Empty(minimal.Effects);
    }

    [Fact]
    public void A_null_for_an_optional_field_counts_as_absent()
    {
        // What the Python sample sends for a command: role null, and the views of a game with nothing to hide.
        using RulesDecision decision = Read("""
            {"state":{"a":1},"role":null,"reply":null,"views":null,"clockField":null,"stateIsPublicView":null,
             "effects":[{"kind":"broadcast","name":"moved","data":null,"except":null,"keep":null},{"kind":"setRole","player":"bob","role":null}]}
            """);
        Assert.Null(decision.Role);
        Assert.False(decision.SetsViews);
        Assert.Equal(JsonValueKind.Undefined, decision.Reply.ValueKind);
        Assert.Equal(JsonValueKind.Undefined, decision.Effects[0].Data.ValueKind);
        Assert.Null(decision.Effects[1].Role);

        using RulesDecision rejected = Read("""{"reject":{"reason":"no","code":null}}""");
        Assert.Null(rejected.RejectCode);
    }

    [Theory]
    [InlineData("not json", "is not JSON")]
    [InlineData("", "is not JSON")]
    [InlineData("[1]", "it is an array, not an object")]
    [InlineData("""{"effects":[]}""", "it has no state")]
    [InlineData("""{"state":null}""", "it has no state")]
    [InlineData("""{"state":{},"extra":1}""", "it has the field 'extra', which version 1 of the contract does not have")]
    [InlineData("""{"state":{},"state":{}}""", "the field 'state' appears twice")]
    [InlineData("""{"state":{},"effects":[{"kind":"teleport"}]}""", "effects[0] is of the kind 'teleport', which version 1 of the contract does not have")]
    [InlineData("""{"state":{},"effects":[{"name":"x"}]}""", "effects[0] has no kind")]
    [InlineData("""{"state":{},"effects":[{"kind":"sendTo","name":"x"}]}""", "effects[0] (sendTo) has no player")]
    [InlineData("""{"state":{},"effects":[{"kind":"broadcast","name":"x","player":"bob"}]}""", "effects[0] (broadcast) has the field 'player', which this kind of effect does not have")]
    [InlineData("""{"state":{},"effects":[{"kind":"schedule","name":"$departures","at":"2026-12-21T10:05:00Z"}]}""", "names the deadline '$departures'; names that start with '$' are reserved for the bridge")]
    [InlineData("""{"state":{},"effects":[{"kind":"cancelSchedule","name":"$x"}]}""", "reserved for the bridge")]
    [InlineData("""{"state":{},"effects":[{"kind":"schedule","name":"flag","at":"soon"}]}""", "effects[0] (schedule).at is not an ISO 8601 date and time")]
    [InlineData("""{"state":{},"effects":[{"kind":"schedule","name":"flag"}]}""", "effects[0] (schedule) has no at")]
    [InlineData("""{"state":{},"effects":[{"kind":"broadcast","name":"x","keep":"yes"}]}""", "keep is a string, not true or false")]
    [InlineData("""{"state":{},"effects":{}}""", "effects is an object, not an array")]
    [InlineData("""{"state":{},"views":[]}""", "views is an array, not an object")]
    [InlineData("""{"state":{},"role":"white"}""", "it has a role, which only a decision for a join can have")]
    [InlineData("""{"state":{},"effects":[{"kind":"broadcast","name":"before","name":"after"}]}""", "effects[0] (broadcast) has the field 'name' twice")]
    [InlineData("""{"state":{},"effects":[{"kind":"close"},{"kind":"kick","kind":"broadcast","name":"x"}]}""", "effects[1] (broadcast) has the field 'kind' twice")]
    [InlineData("""{"state":{},"effects":[{"kind":"broadcast","name":"x","data":null,"d\u0061ta":1}]}""", "effects[0] (broadcast) has the field 'data' twice")]
    [InlineData("""{"reject":{"reason":"no","code":"a","code":"b"}}""", "reject has the field 'code' twice")]
    [InlineData("""{"state":{},"views":{"alice":1,"*":2,"alice":null}}""", "views has the player 'alice' twice")]
    [InlineData("""{"state":{},"effects":[{"kind":"broadcast","name":"\ud800"}]}""", "it has text that is not valid Unicode")]
    [InlineData("""{"state":{},"views":{"\ud800":1}}""", "it has text that is not valid Unicode")]
    [InlineData("""{"reject":{"code":"x"}}""", "reject has no reason")]
    [InlineData("""{"reject":{"reason":"no","why":"x"}}""", "reject has the field 'why'")]
    public void A_decision_that_breaks_the_contract_is_refused_whole(string json, string why)
    {
        Assert.Contains(why, Invalid(json), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"state":"?"}""")]
    [InlineData("""{"state":1,"views":{"alice":{"hand":"?"}}}""")]
    [InlineData("""{"state":1,"views":{"?":1}}""")]
    [InlineData("""{"state":1,"effects":[{"kind":"broadcast","name":"x","data":["?"]}]}""")]
    [InlineData("""{"state":1,"reply":"?"}""")]
    [InlineData("""{"reject":{"reason":"?"}}""")]
    public void An_answer_with_a_byte_that_is_not_UTF_8_is_refused_whole(string json)
    {
        string why = Assert.Throws<RulesServiceException>(() => Read(RulesScript.NotUtf8(json))).Message;
        Assert.Equal("The rules service sent an answer that is not valid UTF-8.", why);
    }

    [Theory]
    [InlineData("2035-01-01T00:00:00")]
    [InlineData("2035-01-01T00:00:00.5")]
    [InlineData("2035-01-01T00:00")]
    [InlineData("2035-01-01")]
    [InlineData("2035-01-01Z")]
    [InlineData("2035-01-01T00:00:00 Z")]
    [InlineData("")]
    public void A_time_without_an_offset_is_refused(string at)
    {
        // Read with the machine's own offset, it would be another instant on another silo.
        Assert.Contains("effects[0] (schedule).at is not an ISO 8601 date and time with an offset",
            Invalid($$"""{"state":{},"effects":[{"kind":"schedule","name":"flag","at":"{{at}}"}]}"""), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2035-01-01T00:00:00Z", "2035-01-01T00:00:00.0000000Z")]
    [InlineData("2035-01-01T00:00:00+00:00", "2035-01-01T00:00:00.0000000Z")]
    [InlineData("2035-01-01T00:00:00-05:30", "2035-01-01T05:30:00.0000000Z")]
    [InlineData("2035-01-01T00:00:00+02:00", "2034-12-31T22:00:00.0000000Z")]
    [InlineData("2035-01-01T00:00:00.1234567Z", "2035-01-01T00:00:00.1234567Z")]
    [InlineData("2035-01-01T00:00:00.25-05:30", "2035-01-01T05:30:00.2500000Z")]
    [InlineData("2035-01-01T00:00:00\\u002B02:00", "2034-12-31T22:00:00.0000000Z")]
    public void A_time_with_an_offset_is_the_instant_it_names(string at, string instant)
    {
        using RulesDecision decision = Read($$"""{"state":{},"effects":[{"kind":"schedule","name":"flag","at":"{{at}}"}]}""");
        Assert.Equal(instant, decision.Effects[0].At.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_reply_is_only_for_a_command_and_a_state_over_the_limit_is_refused()
    {
        Assert.Contains("it has a reply, which only a decision for a command can have, and this is a decision for a deadline",
            Invalid("""{"state":{},"reply":1}""", "deadline"), StringComparison.Ordinal);
        Assert.Equal(
            "The rules service sent an invalid decision: its state is 13 bytes, over MaxStateBytes (12).",
            Invalid("""{"state":"0123456789a"}""", maxStateBytes: 12));
        using RulesDecision atTheLimit = Read("""{"state":"0123456789"}""", maxStateBytes: 12);
        Assert.Equal(12, RulesDecision.Copy(atTheLimit.State).Length);
    }

    [Fact]
    public void The_clock_field_of_a_view_is_set_to_the_time_and_the_rest_is_kept_byte_for_byte()
    {
        DateTimeOffset now = new(2026, 12, 21, 10, 0, 0, 500, TimeSpan.Zero);
        byte[] view = """{"board":{"serverNow":1}, "serverNow" : null ,"tail":[1,2]}"""u8.ToArray();
        Assert.Equal("""{"board":{"serverNow":1}, "serverNow" : "2026-12-21T10:00:00.5+00:00" ,"tail":[1,2]}""",
            Encoding.UTF8.GetString(RulesViews.WithClock(view, "serverNow", now)));

        // The field nested deeper, a view that is not an object, and one without the field are sent as they are.
        byte[] nested = """{"board":{"serverNow":1}}"""u8.ToArray();
        Assert.Same(nested, RulesViews.WithClock(nested, "serverNow", now));
        byte[] array = "[1]"u8.ToArray();
        Assert.Same(array, RulesViews.WithClock(array, "serverNow", now));
        // A name that is not valid Unicode, long enough to be compared, matches nothing and does not fail the snapshot.
        byte[] surrogate = """{"\ud800aaaaaaa":1,"serverNow":1}"""u8.ToArray();
        Assert.Equal("""{"\ud800aaaaaaa":1,"serverNow":"2026-12-21T10:00:00.5+00:00"}""",
            Encoding.UTF8.GetString(RulesViews.WithClock(surrogate, "serverNow", now)));
        byte[] last = """{"a":{"b":[1,{"c":2}]},"serverNow":"old"}"""u8.ToArray();
        Assert.Equal("""{"a":{"b":[1,{"c":2}]},"serverNow":"2026-12-21T10:00:00.5+00:00"}""",
            Encoding.UTF8.GetString(RulesViews.WithClock(last, "serverNow", now)));
    }

    [Fact]
    public void Disposing_a_decision_returns_its_buffer_and_a_refused_one_returns_it_too()
    {
        RecordingPool pool = new();
        byte[] good = pool.Rent(64);
        int length = Encoding.UTF8.GetBytes("""{"state":1}""", good);
        RulesDecision decision = RulesDecision.Read(pool, good, length, "command", 100);
        Assert.DoesNotContain(good, pool.Returned);
        decision.Dispose();
        decision.Dispose();
        Assert.Single(pool.Returned, good);

        byte[] bad = pool.Rent(64);
        length = Encoding.UTF8.GetBytes("""{"nope":1}""", bad);
        Assert.Throws<RulesServiceException>(() => RulesDecision.Read(pool, bad, length, "command", 100));
        Assert.Contains(bad, pool.Returned);

        byte[] notJson = pool.Rent(64);
        Assert.Throws<RulesServiceException>(() => RulesDecision.Read(pool, notJson, 3, "command", 100));
        Assert.Contains(notJson, pool.Returned);

        byte[] notUtf8 = pool.Rent(64);
        RulesScript.NotUtf8("""{"state":"?"}""").CopyTo(notUtf8, 0);
        Assert.Throws<RulesServiceException>(() => RulesDecision.Read(pool, notUtf8, 13, "command", 100));
        Assert.Contains(notUtf8, pool.Returned);
    }
}

/// <summary>A pool that records what goes back to it; it rents new arrays.</summary>
internal sealed class RecordingPool : ArrayPool<byte>
{
    private readonly List<byte[]> _returned = [];
    private readonly List<byte[]> _rented = [];

    public List<byte[]> Returned
    {
        get
        {
            lock (_returned)
            {
                return [.. _returned];
            }
        }
    }

    public List<byte[]> Rented
    {
        get
        {
            lock (_rented)
            {
                return [.. _rented];
            }
        }
    }

    public override byte[] Rent(int minimumLength)
    {
        byte[] array = new byte[minimumLength];
        lock (_rented)
        {
            _rented.Add(array);
        }

        return array;
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        lock (_returned)
        {
            _returned.Add(array);
        }
    }
}
