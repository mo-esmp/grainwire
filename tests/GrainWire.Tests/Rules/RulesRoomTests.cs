using System.Net;
using System.Text;
using System.Text.Json;
using GrainWire.Protocol;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// Rules rooms through the grain interface with the fake gateway and a scripted rules service: what each operation
/// sends, how each kind of decision is applied, and that a failed call undoes its operation.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class RulesRoomTests(ClusterFixture fixture)
{
    private FakeGateway NewGateway() => new(fixture.Cluster.Client);

    private static (RoomAddress Room, RulesScript Script) NewRoom(string type = "rules")
    {
        RoomAddress room = Rooms.New(type);
        return (room, ScriptedRulesService.For(room));
    }

    /// <summary>A room with alice ("a1") and bob ("b1"), whose state is <c>{"n":1}</c>.</summary>
    private async Task<(FakeGateway Gateway, RoomAddress Room, RulesScript Script)> AliceAndBob(string type = "rules")
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom(type);
        script.Decide = call => call.Kind == "create" ? """{"state":{"n":1}}""" : Keep(call);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false)).Status);

        // Bob's arrival, so that a test counts alice's events from here.
        await gateway.WaitFor("a1", e => e.Count == 1);
        return (gateway, room, script);
    }

    private static string Keep(RulesCall call) => $"{{\"state\":{call.State ?? "{}"}}}";

    private static string Now(RulesCall call) => call.Request.GetProperty("now").GetRawText();

    /// <summary>The view a member gets in a snapshot, read by joining again on a new connection.</summary>
    private static async Task<JsonElement> ViewOf(FakeGateway gateway, RoomAddress room, string player, string connection)
    {
        RoomReply reply = await gateway.Join(room, player, connection, create: false);
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        return FakeGateway.ReadJson(reply.Snapshot!.View);
    }

    // ---------------------------------------------------------------- the requests

    [Fact]
    public async Task Each_kind_of_input_sends_the_request_of_its_golden_file()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-presence");
        script.Decide = call =>
        {
            switch (call.Kind)
            {
                case "create":
                    return """{"state":{"white":null,"black":null}}""";
                case "join":
                    JsonElement seats = call.Request.GetProperty("state");
                    return seats.GetProperty("white").ValueKind == JsonValueKind.Null
                        ? $$"""{"state":{"white":"{{call.Player}}","black":null},"role":"white"}"""
                        : $$"""{"state":{"white":"{{seats.GetProperty("white").GetString()}}","black":"{{call.Player}}"},"role":"black"}""";
                case "command":
                    return $$"""{"state":{{call.State}},"effects":[{"kind":"schedule","name":"flag","at":{{Now(call)}}}]}""";
                default:
                    return Keep(call);
            }
        };

        RoomReply created = await gateway.Join(room, "alice", "a1", options: new { Clock = 300 }, data: new { Seat = "white" });
        Assert.Equal(Wire.Codes.Created, created.Code);
        Assert.Equal("white", created.Snapshot!.You.Role);
        Assert.Equal(RulesContractTests.Golden("request-create.json"), Assert.Single(script.CallsOf("create")).AsGolden());
        Assert.Equal(RulesContractTests.Golden("request-join.json"), Assert.Single(script.CallsOf("join")).AsGolden());

        Assert.Equal("black", (await gateway.Join(room, "bob", "b1", create: false)).Snapshot!.You.Role);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a2", create: false)).Status);
        Assert.Equal(RulesContractTests.Golden("request-rejoin.json"), Assert.Single(script.CallsOf("rejoin")).AsGolden());

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "move", new { From = "e2", To = "e4" })).Status);
        Assert.Equal(RulesContractTests.Golden("request-command.json"), Assert.Single(script.CallsOf("command")).AsGolden());
        Assert.Equal(RulesContractTests.Golden("request-deadline.json"), (await script.WaitFor("deadline")).Single().AsGolden());

        await gateway.Detach(room, "b1");
        RulesCall away = (await script.WaitFor("presence")).Single(c => c.Input.GetProperty("status").GetString() == "reconnecting");
        Assert.Equal(RulesContractTests.Golden("request-presence.json"), away.AsGolden());
        Assert.Equal(RulesContractTests.Golden("request-left.json"), (await script.WaitFor("left")).Single().AsGolden());
        Assert.All(script.Calls, call => Assert.Equal("/decide", call.Url.AbsolutePath));
    }

    [Fact]
    public async Task A_room_that_sends_members_sends_the_roster_of_the_golden_file()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-members");
        script.Decide = call => call.Kind switch
        {
            "create" => """{"state":{"white":null,"black":null}}""",
            "join" when call.Player == "alice" => """{"state":{"white":"alice","black":null},"role":"white"}""",
            "join" when call.Player == "bob" => """{"state":{"white":"alice","black":"bob"},"role":"black"}""",
            _ => Keep(call),
        };
        await gateway.Join(room, "alice", "a1");
        await gateway.Join(room, "bob", "b1", create: false);
        await gateway.Join(room, "carol", "c1", create: false);
        await gateway.Detach(room, "b1");
        await Polling.Until(() => gateway.For("c1").Any(e => e.Type == Wire.Types.Presence && e.Data.GetProperty("status").GetString() == "reconnecting"), "bob reconnecting");

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "carol", "c1", "chat", "good luck")).Status);
        Assert.Equal(RulesContractTests.Golden("request-members.json"), Assert.Single(script.CallsOf("command")).AsGolden());
    }

    [Fact]
    public async Task A_signed_room_signs_the_bytes_it_sends()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-signed");
        await gateway.Join(room, "alice", "a1");

        Assert.NotEmpty(script.Calls);
        foreach (RulesCall call in script.Calls)
        {
            string timestamp = call.Headers["GrainWire-Timestamp"];
            byte[] signed = [.. Encoding.UTF8.GetBytes(timestamp + "."), .. call.Body];
            string expected = "v1=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(RulesRooms.Secret), signed));
            Assert.Equal(expected, call.Headers["GrainWire-Signature"]);
            Assert.InRange(long.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.Equal(call.Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), call.Headers["Content-Length"]);
        }
    }

    // ---------------------------------------------------------------- decisions applied

    [Fact]
    public async Task Views_are_each_players_own_or_everyone_elses_or_the_state_and_are_kept_when_a_decision_leaves_them_out()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        await gateway.Join(room, "carol", "c1", create: false);

        // Before any decision set views, there is none.
        Assert.Equal(JsonValueKind.Null, (await ViewOf(gateway, room, "bob", "b2")).ValueKind);

        script.Decide = call => call.Name switch
        {
            "private" => """{"state":{"n":2},"views":{"alice":{"hand":"alice's"},"*":{"hand":"hidden"},"bob":null}}""",
            "public" => """{"state":{"n":3},"stateIsPublicView":true,"views":{"alice":{"hand":"alice's"},"*":{"hand":"ignored"}}}""",
            _ => Keep(call),
        };
        await gateway.Command(room, "alice", "a1", "private");
        Assert.Equal("alice's", (await ViewOf(gateway, room, "alice", "a2")).GetProperty("hand").GetString());
        Assert.Equal("hidden", (await ViewOf(gateway, room, "bob", "b2")).GetProperty("hand").GetString());

        // A decision with no views keeps the ones before it.
        await gateway.Command(room, "alice", "a1", "nothing");
        Assert.Equal("hidden", (await ViewOf(gateway, room, "carol", "c2")).GetProperty("hand").GetString());

        // The state as the public view: everyone without a view of their own gets the state, and '*' is not kept.
        await gateway.Command(room, "alice", "a1", "public");
        Assert.Equal("alice's", (await ViewOf(gateway, room, "alice", "a3")).GetProperty("hand").GetString());
        Assert.Equal(3, (await ViewOf(gateway, room, "bob", "b3")).GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task A_clock_field_of_a_view_is_set_to_the_time_the_snapshot_is_sent()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        script.Decide = call => call.Name == "clock"
            ? """{"state":{"n":2,"serverNow":"old"},"stateIsPublicView":true,"views":{},"clockField":"serverNow"}"""
            : Keep(call);
        await gateway.Command(room, "alice", "a1", "clock");

        DateTimeOffset before = DateTimeOffset.UtcNow;
        JsonElement view = await ViewOf(gateway, room, "bob", "b2");
        Assert.Equal(2, view.GetProperty("n").GetInt32());
        DateTimeOffset now = view.GetProperty("serverNow").GetDateTimeOffset();
        Assert.InRange(now, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));

        // The stored state is not changed by it: the service gets what it sent.
        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":2,"serverNow":"old"}""", script.CallsOf("command").Last().State);
    }

    [Fact]
    public async Task A_command_gets_the_reply_of_its_decision()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        script.Decide = call => call.Kind == "command"
            ? """{"state":{"n":2},"reply":{"san":"e4","list":[1, 2]}}"""
            : Keep(call);

        RoomReply reply = await gateway.Command(room, "alice", "a1", "move", new { From = "e2" }, commandId: "m1");
        Assert.Equal(ReplyStatus.Ok, reply.Status);
        Assert.Equal("""{"san":"e4","list":[1, 2]}""", Encoding.UTF8.GetString(reply.Data!));

        // A retry gets the same reply from the room's memory of the command, without a second call.
        RoomReply again = await gateway.Command(room, "alice", "a1", "move", new { From = "e2" }, commandId: "m1");
        Assert.Equal("""{"san":"e4","list":[1, 2]}""", Encoding.UTF8.GetString(again.Data!));
        Assert.Single(script.CallsOf("command"));

        // No reply: the sender gets none.
        script.Decide = Keep;
        Assert.Null((await gateway.Command(room, "alice", "a1", "move")).Data);
    }

    [Fact]
    public async Task Every_effect_is_applied_once_the_operation_commits()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        await gateway.Join(room, "carol", "c1", create: false);
        await gateway.Join(room, "dave", "d1", create: false);
        await gateway.Join(room, "mallory", "m1", create: false);
        script.Decide = call => call.Name switch
        {
            "go" => $$"""
                {"state":{"n":2},"effects":[
                  {"kind":"broadcast","name":"moved","data":{"san":"e4"},"except":"carol"},
                  {"kind":"sendTo","player":"bob","name":"secret","data":[1,2]},
                  {"kind":"setRole","player":"carol","role":"spectator"},
                  {"kind":"kick","player":"mallory","reason":"Flooding the chat."},
                  {"kind":"removeMember","player":"dave"},
                  {"kind":"schedule","name":"flag","at":{{Now(call)}}},
                  {"kind":"schedule","name":"later","at":"2099-01-01T00:00:00Z"}]}
                """,
            "cancel" => """{"state":{"n":3},"effects":[{"kind":"cancelSchedule","name":"later"}]}""",
            "end" => """{"state":{"n":4},"effects":[{"kind":"close","reason":"Game over."}]}""",
            _ => Keep(call),
        };

        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "go")).Status);
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Any(d => d.Type == "secret"));
        Assert.Equal("""{"san":"e4"}""", bob.Single(d => d.Type == "moved").Json);
        Assert.Equal("[1,2]", bob.Single(d => d.Type == "secret").Json);
        Assert.DoesNotContain(gateway.For("a1"), d => d.Type == "secret");
        await Polling.Until(() => gateway.For("a1").Any(d => d.Type == "moved"), "alice gets the broadcast");
        Assert.DoesNotContain(gateway.For("c1"), d => d.Type == "moved");
        Assert.Contains(gateway.For("m1"), d => d.Type == Wire.Types.Closed && d.Json!.Contains("Flooding the chat.", StringComparison.Ordinal));
        Assert.Contains(gateway.For("d1"), d => d.Type == Wire.Types.Closed);

        RoomReply carol = await gateway.Join(room, "carol", "c2", create: false);
        Assert.Equal("spectator", carol.Snapshot!.You.Role);
        Assert.DoesNotContain(carol.Snapshot.Members, m => m.Player is "dave" or "mallory");
        Assert.Equal("flag", (await script.WaitFor("deadline")).Single().Name);

        await gateway.Command(room, "alice", "a1", "cancel");
        await gateway.Command(room, "alice", "a1", "end");
        await Polling.Until(() => gateway.For("b1").Any(d => d.Type == Wire.Types.Closed), "the room closes");
        Assert.Contains("Game over.", gateway.For("b1").Last(d => d.Type == Wire.Types.Closed).Json, StringComparison.Ordinal);
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a3", create: false)).Code);
        Assert.Single(script.CallsOf("deadline"));
    }

    [Fact]
    public async Task Kept_broadcasts_and_sends_are_read_back_from_the_history()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        script.Decide = call => call.Name == "say"
            ? """{"state":{"n":2},"effects":[{"kind":"broadcast","name":"said","data":{"text":"hello"},"keep":true},{"kind":"sendTo","player":"bob","name":"whisper","data":{"text":"psst"},"keep":true},{"kind":"broadcast","name":"noise","data":1}]}"""
            : Keep(call);
        await gateway.Command(room, "alice", "a1", "say");
        await gateway.WaitFor("b1", e => e.Count(d => !d.Type.StartsWith('$')) == 3);

        RoomReply bob = await gateway.History(room, "bob");
        Assert.Equal(["said", "whisper"], bob.Page!.Events.Select(e => e.Type));
        Assert.Equal("""{"text":"psst"}""", Encoding.UTF8.GetString(bob.Page.Events[1].Data!));
        RoomReply alice = await gateway.History(room, "alice");
        Assert.Equal(["said"], alice.Page!.Events.Select(e => e.Type));
    }

    // ---------------------------------------------------------------- rejections

    [Fact]
    public async Task A_rejected_creation_or_join_is_refused_with_the_services_reason()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom();
        script.Decide = _ => """{"reject":{"reason":"Invitation only.","code":"closed"}}""";
        RoomReply denied = await gateway.Join(room, "alice", "a1");
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.CreateDenied, "Invitation only."), (denied.Status, denied.Code, denied.Reason));
        Assert.Equal(Wire.Codes.RoomNotFound, (await gateway.Join(room, "alice", "a1", create: false)).Code);

        script.Decide = call => call.Kind == "join" && call.Player == "bob" ? """{"reject":{"reason":"The table is full."}}""" : Keep(call);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
        RoomReply refused = await gateway.Join(room, "bob", "b1", create: false);
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.JoinRejected, "The table is full."), (refused.Status, refused.Code, refused.Reason));
        Assert.Single((await gateway.Join(room, "alice", "a2", create: false)).Snapshot!.Members);
    }

    [Fact]
    public async Task A_rejected_command_keeps_nothing_and_unknown_command_is_grainwires_own_error()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        script.Decide = call => call.Name switch
        {
            "move" => """{"reject":{"reason":"That move is not legal.","code":"illegal-move"}}""",
            "fly" => """{"reject":{"reason":"No such command.","code":"unknown-command"}}""",
            _ => Keep(call),
        };

        RoomReply illegal = await gateway.Command(room, "alice", "a1", "move");
        Assert.Equal((ReplyStatus.Rejected, "illegal-move", "That move is not legal."), (illegal.Status, illegal.Code, illegal.Reason));
        RoomReply unknown = await gateway.Command(room, "alice", "a1", "fly");
        Assert.Equal(Wire.Codes.UnknownCommand, unknown.Code);

        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":1}""", script.CallsOf("command").Last().State);
        Assert.Empty(gateway.For("b1"));
    }

    [Fact]
    public async Task A_rejected_deadline_changes_nothing_and_is_not_tried_again()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        script.Decide = call => call.Kind switch
        {
            "command" => $$"""{"state":{"n":2},"effects":[{"kind":"schedule","name":"flag","at":{{Now(call)}}}]}""",
            "deadline" => """{"reject":{"reason":"Not now."}}""",
            _ => Keep(call),
        };
        await gateway.Command(room, "alice", "a1", "start");
        await script.WaitFor("deadline");

        // A failed deadline is tried again after a second; this one is not.
        await Task.Delay(1500);
        Assert.Single(script.CallsOf("deadline"));
        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":2}""", script.CallsOf("command").Last().State);
    }

    [Fact]
    public async Task A_rejected_presence_change_or_departure_changes_nothing_and_the_departure_is_not_sent_again()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-presence");
        script.Decide = call => call.Kind is "presence" or "left" ? """{"reject":{"reason":"Not interested."}}""" : Keep(call);

        await gateway.Detach(room, "b1");
        await script.WaitFor("left");
        Assert.Contains(script.CallsOf("presence"), c => c.Player == "bob" && c.Input.GetProperty("status").GetString() == "reconnecting");

        await Task.Delay(1500);
        Assert.Single(script.CallsOf("left"));
        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":1}""", script.CallsOf("command").Last().State);
    }

    [Theory]
    [InlineData("{\"from\":")]
    [InlineData("{\"from\":\"?\"}")]
    public async Task A_payload_that_is_not_JSON_is_rejected_without_a_call(string payload)
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        RoomReply reply = await gateway.Room(room).Command(new CommandRequest
        {
            Gateway = gateway.Ref,
            Connection = new ConnectionId("a1", 1),
            Player = new PlayerId("alice"),
            Name = "move",
            Data = RulesScript.NotUtf8(payload),
        });
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.BadPayload), (reply.Status, reply.Code));
        Assert.Empty(script.CallsOf("command"));
    }

    // ---------------------------------------------------------------- failures

    public static TheoryData<string> Failures =>
    [
        "error-status", "unreachable", "slow", "stalled-body", "not-json", "no-state", "null-state", "unknown-field",
        "unknown-effect", "missing-effect-field", "reserved-deadline", "state-over-limit", "body-over-limit-with-length",
        "body-over-limit-without-length", "event-name-refused", "not-utf8-state", "not-utf8-view", "not-utf8-event-data",
        "not-utf8-reply", "duplicate-effect-field", "duplicate-reject-field", "duplicate-view", "time-without-offset",
    ];

    private static Task<HttpResponseMessage> Fail(string how, CancellationToken cancellationToken)
    {
        // Each failing decision sends something first, so that "nothing was sent" means something.
        const string Sends = """{"kind":"broadcast","name":"moved","data":1}""";
        return how switch
        {
            "error-status" => Task.FromResult(RulesScript.Answer("""{"error":"boom"}""", HttpStatusCode.InternalServerError)),
            "unreachable" => throw new HttpRequestException("Connection refused"),
            "slow" => Slow(cancellationToken),
            "stalled-body" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallAfter("{\"state\":")) }),
            "not-json" => Answer("""{"state":{"n":2},"effects":[""" + Sends),
            "no-state" => Answer("""{"effects":[""" + Sends + "]}"),
            "null-state" => Answer("""{"state":null,"effects":[""" + Sends + "]}"),
            "unknown-field" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """],"patch":{}}"""),
            "unknown-effect" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"teleport","player":"bob"}]}"""),
            "missing-effect-field" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"sendTo","name":"x"}]}"""),
            "reserved-deadline" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"schedule","name":"$departures","at":"2099-01-01T00:00:00Z"}]}"""),
            "state-over-limit" => Answer("{\"state\":{\"n\":2,\"pad\":\"" + new string('x', 64) + "\"},\"effects\":[" + Sends + "]}"),
            "body-over-limit-with-length" => Answer("""{"state":{"n":2},"effects":[""" + Sends + "],\"x\":\"" + new string('x', 3000) + "\"}"),
            "body-over-limit-without-length" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("""{"state":{"n":2},"effects":[""" + Sends + "],\"x\":\"" + new string('x', 3000) + "\"}"))),
            }),
            "event-name-refused" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"broadcast","name":"$fake"}]}"""),
            "not-utf8-state" => NotUtf8("""{"state":"?","effects":[""" + Sends + "]}"),
            "not-utf8-view" => NotUtf8("""{"state":{"n":2},"views":{"*":"?"},"effects":[""" + Sends + "]}"),
            "not-utf8-event-data" => NotUtf8("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"broadcast","name":"moved","data":"?"}]}"""),
            "not-utf8-reply" => NotUtf8("""{"state":{"n":2},"reply":"?","effects":[""" + Sends + "]}"),
            "duplicate-effect-field" => Answer("""{"state":{"n":2},"effects":[{"kind":"broadcast","name":"before","name":"moved"}]}"""),
            "duplicate-reject-field" => Answer("""{"reject":{"reason":"No.","reason":"Yes."}}"""),
            "duplicate-view" => Answer("""{"state":{"n":2},"views":{"bob":1,"bob":2},"effects":[""" + Sends + "]}"),
            "time-without-offset" => Answer("""{"state":{"n":2},"effects":[""" + Sends + """,{"kind":"schedule","name":"flag","at":"2035-01-01T00:00:00"}]}"""),
            _ => throw new ArgumentOutOfRangeException(nameof(how)),
        };

        static Task<HttpResponseMessage> NotUtf8(string json) => Task.FromResult(RulesScript.AnswerNotUtf8(json));

        static Task<HttpResponseMessage> Answer(string json) => Task.FromResult(RulesScript.Answer(json));

        static async Task<HttpResponseMessage> Slow(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return RulesScript.Answer("{}");
        }
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_call_undoes_the_operation_sends_nothing_and_the_next_request_carries_the_old_state(string how)
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-quick");
        int alicesEvents = gateway.For("a1").Count;
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
        script.Responder = (call, cancellationToken) => call.Kind == "command" ? Fail(how, cancellationToken) : normal(call, cancellationToken);

        RoomReply failed = await gateway.Command(room, "alice", "a1", "move", commandId: "c1");
        Assert.Equal((ReplyStatus.Error, Wire.Codes.HandlerError), (failed.Status, failed.Code));

        script.Responder = normal;
        script.Decide = call => call.Kind == "command" ? """{"state":{"n":3},"effects":[{"kind":"broadcast","name":"after"}]}""" : Keep(call);
        RoomReply retried = await gateway.Command(room, "alice", "a1", "move", commandId: "c1");
        Assert.Equal(ReplyStatus.Ok, retried.Status);
        Assert.Equal("""{"n":1}""", script.CallsOf("command").Last().State);

        // Only what the retry sent arrived.
        List<Delivered> bob = await gateway.WaitFor("b1", e => e.Count == 1);
        Assert.Equal("after", bob.Single().Type);
        await gateway.WaitFor("a1", e => e.Count == alicesEvents + 1);
        Assert.DoesNotContain(gateway.All(), d => d.Type == "moved");
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("rules-none")]
    [InlineData("prules-none")]
    public async Task A_decision_that_fails_while_it_is_applied_leaves_the_state_untouched_in_every_rollback_mode(string type)
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob(type);
        script.Decide = call => call.Name == "bad"
            ? """{"state":{"n":2},"views":{"*":{"v":2}},"effects":[{"kind":"broadcast","name":"moved"},{"kind":"broadcast","name":"$refused"}]}"""
            : Keep(call);

        Assert.Equal(ReplyStatus.Error, (await gateway.Command(room, "alice", "a1", "bad")).Status);
        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":1}""", script.CallsOf("command").Last().State);
        Assert.Equal(JsonValueKind.Null, (await ViewOf(gateway, room, "bob", "b2")).ValueKind);
        Assert.DoesNotContain(gateway.All(), d => d.Type == "moved");
    }

    // ---------------------------------------------------------------- departures and deadlines

    [Fact]
    public async Task A_departure_is_delivered_again_until_the_service_answers()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-grace");
        int failures = 1;
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
        script.Responder = (call, cancellationToken) => call.Kind == "left" && Interlocked.Decrement(ref failures) >= 0
            ? Task.FromResult(RulesScript.Answer("{}", HttpStatusCode.ServiceUnavailable))
            : normal(call, cancellationToken);
        script.Decide = call => call.Kind == "left" ? """{"state":{"n":2,"gone":"bob"}}""" : Keep(call);

        await gateway.Detach(room, "b1");
        List<RulesCall> lefts = await script.WaitFor("left", 2);
        Assert.All(lefts, call => Assert.Equal(("bob", "grace-expired"), (call.Player, call.Input.GetProperty("reason").GetString())));
        Assert.False(lefts[1].Input.TryGetProperty("role", out _));

        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":2,"gone":"bob"}""", script.CallsOf("command").Last().State);
        await Task.Delay(300);
        Assert.Equal(2, script.CallsOf("left").Count);
    }

    [Fact]
    public async Task Two_departures_arrive_in_order_one_per_call_and_a_failed_second_does_not_undo_the_first()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-grace");
        await gateway.Join(room, "carol", "c1", create: false);

        // The first call for each fails: bob's keeps both departures waiting, carol's comes after bob's was delivered.
        HashSet<string> failedOnce = [];
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
        script.Responder = (call, cancellationToken) =>
        {
            bool fail;
            lock (failedOnce)
            {
                fail = call.Kind == "left" && failedOnce.Add(call.Player!);
            }

            return fail ? Task.FromResult(RulesScript.Answer("{}", HttpStatusCode.InternalServerError)) : normal(call, cancellationToken);
        };
        script.Decide = call =>
        {
            if (call.Kind != "left")
            {
                return Keep(call);
            }

            List<string> gone = call.Request.GetProperty("state").TryGetProperty("gone", out JsonElement before)
                ? [.. before.EnumerateArray().Select(p => p.GetString()!)]
                : [];
            gone.Add(call.Player!);
            return "{\"state\":{\"n\":1,\"gone\":" + JsonSerializer.Serialize(gone) + "}}";
        };

        // Bob leaves first. Their grace periods are as long, so they run out in the order they began.
        await gateway.Detach(room, "b1");
        await Task.Delay(250);
        await gateway.Detach(room, "c1");
        List<RulesCall> lefts = await script.WaitFor("left", 4);
        Assert.Equal(["bob", "bob", "carol", "carol"], lefts.Select(c => c.Player));

        // The failed call for carol carried bob's departure, and so did the one that succeeded.
        Assert.Equal("""{"n":1}""", lefts[0].State);
        Assert.Equal("""{"n":1}""", lefts[1].State);
        Assert.Equal("""{"n":1,"gone":["bob"]}""", lefts[2].State);
        Assert.Equal("""{"n":1,"gone":["bob"]}""", lefts[3].State);
        await gateway.Command(room, "alice", "a1", "look");
        Assert.Equal("""{"n":1,"gone":["bob","carol"]}""", script.CallsOf("command").Last().State);
    }

    /// <summary>
    /// Whether the room exists, asked with a command of a player who is no member: it changes nothing and makes no call.
    /// </summary>
    private static async Task<bool> Exists(FakeGateway gateway, RoomAddress room)
    {
        RoomReply reply = await gateway.Command(room, "nobody", "n1", "look");
        Assert.Contains(reply.Code, new[] { Wire.Codes.NotMember, Wire.Codes.RoomNotFound });
        return reply.Code == Wire.Codes.NotMember;
    }

    private static async Task WaitUntilGone(FakeGateway gateway, RoomAddress room)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (await Exists(gateway, room))
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the room to end.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task The_last_members_departure_is_delivered_before_an_in_memory_room_ends()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-grace");
        await gateway.Join(room, "alice", "a1");

        await gateway.Detach(room, "a1");
        RulesCall left = Assert.Single(await script.WaitFor("left"));
        Assert.Equal(("alice", "grace-expired"), (left.Player, left.Input.GetProperty("reason").GetString()));
        await WaitUntilGone(gateway, room);
        Assert.Single(script.CallsOf("left"));
    }

    [Fact]
    public async Task An_in_memory_room_with_no_member_stays_until_a_failed_departure_is_delivered()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-grace");
        script.Decide = call => call.Kind == "create" ? """{"state":{"n":1}}""" : Keep(call);
        await gateway.Join(room, "alice", "a1");
        Action recover = script.FailDepartures();

        await gateway.Detach(room, "a1");
        await script.WaitFor("left");
        Assert.True(await Exists(gateway, room));

        recover();
        await script.WaitFor("left", 2);
        await WaitUntilGone(gateway, room);
        Assert.All(script.CallsOf("left"), call => Assert.Equal(("alice", """{"n":1}"""), (call.Player, call.State)));
    }

    [Fact]
    public async Task A_player_who_joins_an_in_memory_room_kept_for_a_departure_finds_its_state_and_the_room_goes_on()
    {
        FakeGateway gateway = NewGateway();
        (RoomAddress room, RulesScript script) = NewRoom("rules-grace");
        script.Decide = call => call.Kind == "create" ? """{"state":{"n":1}}""" : Keep(call);
        await gateway.Join(room, "alice", "a1");
        Action recover = script.FailDepartures();
        await gateway.Detach(room, "a1");
        await script.WaitFor("left");

        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "bob", "b1", create: false)).Status);
        Assert.Equal("""{"n":1}""", script.CallsOf("join").Last().State);

        recover();
        await script.WaitFor("left", 2);
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "bob", "b1", "look")).Status);
        Assert.All(script.CallsOf("left"), call => Assert.Equal("alice", call.Player));
    }

    [Fact]
    public async Task An_in_memory_room_whose_last_member_the_service_removes_still_delivers_an_earlier_departure()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-grace");
        script.Decide = call => call.Name == "resign"
            ? """{"state":{"n":2},"effects":[{"kind":"removeMember","player":"alice"}]}"""
            : Keep(call);
        Action recover = script.FailDepartures();
        await gateway.Detach(room, "b1");
        await script.WaitFor("left");
        Assert.Equal(ReplyStatus.Ok, (await gateway.Command(room, "alice", "a1", "resign")).Status);

        recover();
        List<RulesCall> lefts = await script.WaitFor("left", 2);
        await WaitUntilGone(gateway, room);
        Assert.All(lefts, call => Assert.Equal("bob", call.Player));
        Assert.Equal("""{"n":2}""", lefts[^1].State);
    }

    [Fact]
    public async Task Departures_that_fill_an_in_memory_room_with_no_member_arrive_in_order_once_the_service_recovers()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-pair");
        Action recover = script.FailDepartures();
        await gateway.Detach(room, "b1");
        await script.WaitFor("left");
        int before = script.CallsOf("left").Count;
        await gateway.Detach(room, "a1");

        // Alice's departure sets the deadline again, so the oldest departure is tried at once.
        await script.WaitFor("left", before + 1);
        Assert.All(script.CallsOf("left"), call => Assert.Equal("bob", call.Player));

        // Both places are taken by departures: nobody joins, not even somebody who would create the room.
        RoomReply refused = await gateway.Join(room, "carol", "c1");
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.JoinRejected), (refused.Status, refused.Code));
        Assert.DoesNotContain(script.Calls, call => call.Player == "carol");

        recover();
        await WaitUntilGone(gateway, room);
        List<string?> players = [.. script.CallsOf("left").Select(c => c.Player)];
        Assert.Equal("alice", players[^1]);
        Assert.All(players[..^1], player => Assert.Equal("bob", player));
        Assert.Equal(Wire.Codes.Created, (await gateway.Join(room, "carol", "c1")).Code);
    }

    [Fact]
    public async Task A_join_is_refused_without_a_call_while_departures_and_members_fill_the_room()
    {
        // The service goes on accepting joins and fails every departure: members come and go for ever otherwise.
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-pair");
        Action recover = script.FailDepartures();
        await gateway.Detach(room, "b1");
        await script.WaitFor("left");

        foreach (string player in new[] { "carol", "dan", "carol" })
        {
            RoomReply refused = await gateway.Join(room, player, player, create: false);
            Assert.Equal((ReplyStatus.Rejected, Wire.Codes.JoinRejected, "The room is full while a departure is still being delivered."),
                (refused.Status, refused.Code, refused.Reason));
        }

        Assert.Equal(["alice", "bob"], script.CallsOf("join").Select(c => c.Player));

        // A member still comes back: a rejoin takes no new place.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a2", create: false)).Status);

        recover();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await gateway.Join(room, "carol", "c1", create: false)).Status != ReplyStatus.Ok)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for a join to be accepted again.");
            await Task.Delay(50);
        }

        Assert.All(script.CallsOf("left"), call => Assert.Equal("bob", call.Player));
        Assert.Equal("left", script.Calls[^2].Kind);
        Assert.Equal("carol", script.Calls[^1].Player);
    }

    [Fact]
    public async Task A_player_whose_departure_waits_cannot_join_before_the_service_has_heard_that_they_left()
    {
        // Told of the join first and of the departure after it, the service would take the player who is back for gone.
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("rules-grace");
        Action recover = script.FailDepartures();
        await gateway.Detach(room, "b1");
        await script.WaitFor("left");

        RoomReply early = await gateway.Join(room, "bob", "b2", create: false);
        Assert.Equal(
            (ReplyStatus.Rejected, Wire.Codes.JoinRejected, "Your departure from the room is still being delivered. Try again in a moment."),
            (early.Status, early.Code, early.Reason));

        // Another player is not held up: the room has places left, and their own departure does not wait.
        Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "carol", "c1", create: false)).Status);
        Assert.Equal(["alice", "bob", "carol"], script.CallsOf("join").Select(c => c.Player));

        recover();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await gateway.Join(room, "bob", "b2", create: false)).Status != ReplyStatus.Ok)
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the player to be let in again.");
            await Task.Delay(50);
        }

        // The departure reached the service before the join that followed it.
        List<RulesCall> bobs = [.. script.Calls.Where(c => c.Player == "bob" && c.Kind is "left" or "join")];
        Assert.Equal("left", bobs[^2].Kind);
        Assert.Equal("join", bobs[^1].Kind);
    }

    [Fact]
    public async Task A_room_with_no_departure_waiting_holds_exactly_its_maximum_of_members()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript _) = await AliceAndBob("rules-pair");
        RoomReply full = await gateway.Join(room, "carol", "c1", create: false);
        Assert.Equal((ReplyStatus.Rejected, Wire.Codes.RoomFull), (full.Status, full.Code));
        Assert.Equal(2, (await gateway.Join(room, "alice", "a2", create: false)).Snapshot!.Members.Count);
    }

    [Fact]
    public async Task A_deadline_whose_call_fails_stays_and_is_tried_again()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob();
        int failures = 1;
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
        script.Responder = (call, cancellationToken) => call.Kind == "deadline" && Interlocked.Decrement(ref failures) >= 0
            ? Task.FromResult(RulesScript.Answer("{}", HttpStatusCode.InternalServerError))
            : normal(call, cancellationToken);
        script.Decide = call => call.Kind switch
        {
            "command" => $$"""{"state":{"n":2},"effects":[{"kind":"schedule","name":"flag","at":{{Now(call)}}}]}""",
            "deadline" => """{"state":{"n":3},"effects":[{"kind":"broadcast","name":"flagged"}]}""",
            _ => Keep(call),
        };

        await gateway.Command(room, "alice", "a1", "start");
        List<RulesCall> deadlines = await script.WaitFor("deadline", 2);
        Assert.All(deadlines, call => Assert.Equal("""{"n":2}""", call.State));
        await gateway.WaitFor("b1", e => e.Any(d => d.Type == "flagged"));
    }

    // ---------------------------------------------------------------- storage, limits

    [Fact]
    public async Task The_state_the_views_and_a_pending_departure_survive_a_deactivation()
    {
        (FakeGateway gateway, RoomAddress room, RulesScript script) = await AliceAndBob("prules");
        bool leftFails = true;
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
        script.Responder = (call, cancellationToken) => call.Kind == "left" && Volatile.Read(ref leftFails)
            ? Task.FromResult(RulesScript.Answer("{}", HttpStatusCode.InternalServerError))
            : normal(call, cancellationToken);
        script.Decide = call => call.Name == "view"
            ? """{"state":{"n":2},"views":{"*":{"seen":"by all"}}}"""
            : Keep(call);
        await gateway.Command(room, "alice", "a1", "view");
        string epoch = (await gateway.Join(room, "alice", "a1", create: false)).Snapshot!.Epoch;

        await gateway.Detach(room, "b1");
        await script.WaitFor("left");
        await gateway.Command(room, "alice", "a1", "deactivate");
        await Task.Delay(300);
        Volatile.Write(ref leftFails, false);

        // The next call activates the room from storage; its deadline is armed again and delivers the departure.
        RoomReply back = await gateway.Join(room, "alice", "a2", create: false);
        Assert.NotEqual(epoch, back.Snapshot!.Epoch);
        Assert.Equal("by all", FakeGateway.ReadJson(back.Snapshot.View).GetProperty("seen").GetString());
        List<RulesCall> lefts = await script.WaitFor("left", 2);
        Assert.Equal("""{"n":2}""", lefts[^1].State);
        Assert.Equal("bob", lefts[^1].Player);
    }

    [Fact]
    public async Task Calls_over_the_room_types_limit_wait_and_one_more_than_may_wait_fails_at_once()
    {
        FakeGateway gateway = NewGateway();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(RoomAddress Room, RulesScript Script)> rooms = [.. Enumerable.Range(0, 3).Select(_ => NewRoom("rules-busy"))];
        foreach ((RoomAddress room, RulesScript script) in rooms)
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(room, "alice", "a1")).Status);
            Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = script.Responder;
            script.Responder = async (call, cancellationToken) =>
            {
                if (call.Kind == "command")
                {
                    await release.Task.WaitAsync(cancellationToken);
                }

                return await normal(call, cancellationToken);
            };
        }

        Task<RoomReply> running = gateway.Command(rooms[0].Room, "alice", "a1", "move");
        await rooms[0].Script.WaitFor("command");
        Task<RoomReply> waiting = gateway.Command(rooms[1].Room, "alice", "a1", "move");
        RulesClient client = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<RulesClients>().Get("rules-busy");
        await Polling.Until(() => client.Waiting == 1, "the second room's call waiting for a slot");
        RoomReply refused = await gateway.Command(rooms[2].Room, "alice", "a1", "move").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ReplyStatus.Error, refused.Status);
        Assert.Empty(rooms[1].Script.CallsOf("command"));
        Assert.Empty(rooms[2].Script.CallsOf("command"));

        release.SetResult();
        Assert.Equal(ReplyStatus.Ok, (await running.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(ReplyStatus.Ok, (await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Single(rooms[1].Script.CallsOf("command"));
    }

    /// <summary>A body that sends a few bytes and then waits until it is cancelled.</summary>
    private sealed class StallAfter(string start) : MemoryStream(Encoding.UTF8.GetBytes(start))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                return read;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
