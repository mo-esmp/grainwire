using System.Net;
using System.Text;
using System.Text.Json;
using GrainWire.Dashboard;
using GrainWire.Dashboard.Internal;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Runtime;

namespace GrainWire.Tests;

/// <summary>Shows less than its state: what the live room view shows is what GetInspectedState returns.</summary>
[RoomType("dash-shown")]
public sealed class ShownRoom : CounterRoomBase
{
    protected override object? GetInspectedState() => new { Shown = State.Value * 10, Note = "inspected" };
}

/// <summary>The dashboard's HTTP API (design 6.8), with fake silos where a cluster is not needed.</summary>
public sealed class DashboardApiTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);

    /// <summary>The situations of the table of design 6.8, and those of section 13 and the review of part 3.</summary>
    public enum Situation
    {
        /// <summary>The room was found, and looked into.</summary>
        Found,

        /// <summary>The room was found, but did not answer in time.</summary>
        FoundWithoutAnswer,

        /// <summary>The room was found after another silo failed: a found room is a complete answer.</summary>
        FoundAfterAFailure,

        /// <summary>Every silo answered, and none has it.</summary>
        Nowhere,

        /// <summary>None of those that answered has it, and a silo did not answer.</summary>
        NotAnswered,

        /// <summary>None of those that answered has it, and a silo with rooms runs an older version.</summary>
        OlderVersion,

        /// <summary>None of those that answered has it, and a silo's manifest no silo had yet (section 13).</summary>
        ManifestUnknown,
    }

    [Fact]
    public async Task Every_answer_is_JSON_marked_no_store_and_only_GET_is_mapped()
    {
        (FakeSilos silos, _) = DashboardAccessTests.OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        string[] answers =
        [
            "/grainwire/api/v1/overview", "/grainwire/api/v1/rooms", "/grainwire/api/v1/room?type=chess&id=game", "/grainwire/api/v1/room?type=chess&id=absent",
            "/grainwire/api/v1/problems", "/grainwire/api/v1/rooms?sort=oldest",
        ];
        foreach (string path in answers)
        {
            using HttpResponseMessage response = await host.Client.GetAsync(path);
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            Assert.True(mediaType is "application/json" or "application/problem+json", $"{path} answered {mediaType}.");
            Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
            Assert.True(response.Headers.CacheControl?.NoStore, $"{path} is not marked no-store.");
            using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(JsonValueKind.Object, body.RootElement.ValueKind);
        }

        foreach ((string path, _) in DashboardAccessTests.Paths())
        {
            foreach (HttpMethod method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch, HttpMethod.Head })
            {
                using HttpRequestMessage request = new(method, path);
                using HttpResponseMessage response = await host.Client.SendAsync(request);
                Assert.Equal((method, path, HttpStatusCode.MethodNotAllowed), (method, path, response.StatusCode));
            }
        }
    }

    [Fact]
    public async Task The_overview_gives_each_silo_its_attention_and_totals_as_the_silo_answered()
    {
        FakeSilos silos = new();
        FakeInspector busy = silos.Add(1);
        FakeInspector calm = silos.Add(2);
        FakeInspector gone = silos.Add(3);
        busy.Peers = [new PeerSilo(busy.Silo, true, true), new PeerSilo(calm.Silo, true, true), new PeerSilo(gone.Silo, true, true)];
        busy.Attention = 3;
        busy.Totals = (120, 7, 4);
        busy.Types = [new TypeCount("chat", 2, 30), new TypeCount("chess", 5, 9)];
        busy.ByCommand = [new CommandCount("chess", "move", 90, 7, 2, 123.5)];
        calm.Totals = (1, 0, 0);
        gone.Throws = true;
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        using JsonDocument overview = await GetJsonAsync(host, "/grainwire/api/v1/overview", HttpStatusCode.OK);

        JsonElement root = overview.RootElement;
        Assert.Equal("games", root.GetProperty("cluster").GetString());
        JsonElement[] answered = [.. root.GetProperty("silos").EnumerateArray()];
        Assert.Equal(2, answered.Length);
        JsonElement first = answered[0];
        Assert.Equal(busy.Silo.ToParsableString(), first.GetProperty("silo").GetString());
        Assert.Equal("2026-12-18T12:00:00Z", first.GetProperty("at").GetString());
        Assert.Equal(3, first.GetProperty("attention").GetInt32());
        Assert.Equal((120, 7, 4), (first.GetProperty("commands").GetInt64(), first.GetProperty("rejections").GetInt64(), first.GetProperty("problems").GetInt64()));
        Assert.Equal(
            [("chat", 2, 30), ("chess", 5, 9)],
            first.GetProperty("types").EnumerateArray().Select(type => (type.GetProperty("type").GetString(), type.GetProperty("rooms").GetInt32(), type.GetProperty("online").GetInt32())));
        JsonElement move = Assert.Single(first.GetProperty("byCommand").EnumerateArray());
        Assert.Equal(("chess", "move"), (move.GetProperty("type").GetString(), move.GetProperty("name").GetString()));
        Assert.Equal((90, 7, 2), (move.GetProperty("count").GetInt64(), move.GetProperty("rejections").GetInt64(), move.GetProperty("failures").GetInt64()));
        Assert.Equal(123.5, move.GetProperty("milliseconds").GetDouble());
        Assert.Empty(answered[1].GetProperty("byCommand").EnumerateArray());
        Assert.Equal(0, answered[1].GetProperty("attention").GetInt32());
        Assert.Equal(1, answered[1].GetProperty("commands").GetInt64());
        Assert.Equal([gone.Silo.ToParsableString()], Strings(root.GetProperty("missing").GetProperty("noAnswer")));
        Assert.Empty(Strings(root.GetProperty("missing").GetProperty("olderVersion")));
    }

    [Fact]
    public async Task The_lists_and_a_room_name_their_fields_as_the_page_reads_them()
    {
        FakeSilos silos = new();
        FakeInspector inspector = silos.Add(1);
        DateTimeOffset at = FakeSilos.Start;
        RoomRow stuck = new()
        {
            Type = "chess", Id = "stuck", Silo = inspector.Silo, Incarnation = "inc-1", CreatedAt = at.AddMinutes(-10), ActiveSince = at.AddMinutes(-5),
            Stored = true, Members = 2, Online = 1, Commands = 22, Rejections = 3, Problems = 1, LastActivity = at.AddSeconds(-14),
            Running = TurnKind.Command, RunningName = "move", RunningMs = 14_250, Stuck = true,
            LatestProblemKind = ProblemKind.Hook, LatestProblemName = "OnJoin", LatestProblemAt = at.AddSeconds(-12),
        };
        RoomRow creating = new() { Type = "chess", Id = "new", Silo = inspector.Silo, ActiveSince = at, Creating = true };
        RoomProblem problem = RoomProblem.Create(at.AddSeconds(-12), ProblemKind.Hook, "chess", "stuck", "inc-1", "OnJoin", "anna", new InvalidOperationException("No seat."));
        inspector.Rows = [stuck, creating];
        inspector.Matched = 40;
        inspector.Problems = [problem];
        inspector.ProblemsMatched = 9;
        inspector.Details = new RoomDetails
        {
            Room = stuck, Problems = [problem], Outcome = LookOutcome.NoAnswer, Members = [new MemberRow("anna", "white", PresenceStatus.Reconnecting, at.AddMinutes(-9), 0)],
            MemberCount = 2, Deadlines = [new DeadlineRow("clock", at.AddMinutes(1))], DeadlineCount = 1, Truncated = true, KeptEvents = 12,
        };
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        using JsonDocument rooms = await GetJsonAsync(host, "/grainwire/api/v1/rooms?type=chess&search=st&attention=true&sort=members&limit=2", HttpStatusCode.OK);
        Assert.Equal(new RoomQuery("chess", "st", true, RoomSort.Members, 2), inspector.LastQuery);
        Assert.Equal(40, rooms.RootElement.GetProperty("matched").GetInt32());
        JsonElement[] rows = [.. rooms.RootElement.GetProperty("rooms").EnumerateArray()];
        AssertStuckRoom(rows[0], inspector.Silo);
        Assert.True(rows[1].GetProperty("creating").GetBoolean());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("incarnation").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("createdAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("lastActivity").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("running").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("latestProblem").ValueKind);
        Assert.Empty(Strings(rooms.RootElement.GetProperty("missing").GetProperty("noAnswer")));

        using JsonDocument problems = await GetJsonAsync(host, "/grainwire/api/v1/problems?type=chess&limit=200", HttpStatusCode.OK);
        Assert.Equal(9, problems.RootElement.GetProperty("matched").GetInt32());
        AssertProblem(Assert.Single(problems.RootElement.GetProperty("problems").EnumerateArray()), problem);
        Assert.True(problems.RootElement.TryGetProperty("missing", out _));

        using JsonDocument room = await GetJsonAsync(host, "/grainwire/api/v1/room?type=chess&id=stuck", HttpStatusCode.OK);
        JsonElement details = room.RootElement;
        AssertStuckRoom(details.GetProperty("room"), inspector.Silo);
        Assert.Equal("no-answer", details.GetProperty("look").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("state").ValueKind);
        Assert.Equal(0, details.GetProperty("stateBytes").GetInt32());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("stateError").ValueKind);
        JsonElement member = Assert.Single(details.GetProperty("members").EnumerateArray());
        Assert.Equal(("anna", "white", "reconnecting", "2026-12-18T11:51:00Z", 0),
            (member.GetProperty("player").GetString(), member.GetProperty("role").GetString(), member.GetProperty("presence").GetString(),
                member.GetProperty("joinedAt").GetString(), member.GetProperty("connections").GetInt32()));
        Assert.Equal(2, details.GetProperty("memberCount").GetInt32());
        JsonElement deadline = Assert.Single(details.GetProperty("deadlines").EnumerateArray());
        Assert.Equal(("clock", "2026-12-18T12:01:00Z"), (deadline.GetProperty("name").GetString(), deadline.GetProperty("dueAt").GetString()));
        Assert.Equal(1, details.GetProperty("deadlineCount").GetInt32());
        Assert.True(details.GetProperty("truncated").GetBoolean());
        Assert.Equal(12, details.GetProperty("keptEvents").GetInt64());
        AssertProblem(Assert.Single(details.GetProperty("problems").EnumerateArray()), problem);
        Assert.Equal(host.App.Services.GetRequiredService<LogIds>().Room(new RoomAddress("chess", "stuck")), details.GetProperty("logId").GetString());
        Assert.Matches("^#[0-9a-f]{16}$", details.GetProperty("logId").GetString());
        Assert.True(details.TryGetProperty("missing", out _));
    }

    [Theory]
    [InlineData(Situation.Found, HttpStatusCode.OK, "ok")]
    [InlineData(Situation.FoundWithoutAnswer, HttpStatusCode.OK, "no-answer")]
    [InlineData(Situation.FoundAfterAFailure, HttpStatusCode.OK, "ok")]
    [InlineData(Situation.Nowhere, HttpStatusCode.NotFound, null)]
    [InlineData(Situation.NotAnswered, HttpStatusCode.ServiceUnavailable, null)]
    [InlineData(Situation.OlderVersion, HttpStatusCode.ServiceUnavailable, null)]
    [InlineData(Situation.ManifestUnknown, HttpStatusCode.ServiceUnavailable, null)]
    public async Task One_room_is_200_404_or_503(Situation situation, HttpStatusCode status, string? look)
    {
        FakeSilos silos = new();
        FakeInspector other = silos.Add(1, inspector: situation != Situation.OlderVersion);
        FakeInspector main = silos.Add(2);
        FakeInspector joined = silos.Add(3, known: false);
        PeerSilo[] peers = [new(other.Silo, true, situation != Situation.OlderVersion), new(main.Silo, true, true)];
        main.Peers = situation == Situation.ManifestUnknown ? [.. peers, new PeerSilo(joined.Silo, false, false, Unknown: true)] : peers;
        other.Peers = main.Peers;
        RoomRow row = new() { Type = "chess", Id = "game", Silo = main.Silo, ActiveSince = FakeSilos.Start };
        if (situation is Situation.Found or Situation.FoundAfterAFailure)
        {
            main.Details = new RoomDetails { Room = row, Outcome = LookOutcome.Ok, State = """{"fen":"start"}"""u8.ToArray(), StateBytes = 15 };
        }
        else if (situation == Situation.FoundWithoutAnswer)
        {
            main.Details = new RoomDetails { Room = row, Outcome = LookOutcome.NoAnswer };
        }

        // The silo that fails is asked before the one that has the room, and fails at once.
        other.Throws = situation is Situation.FoundAfterAFailure or Situation.NotAnswered;
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        using JsonDocument answer = await GetJsonAsync(host, "/grainwire/api/v1/room?type=chess&id=game", status);

        JsonElement missing = answer.RootElement.GetProperty("missing");
        if (look is not null)
        {
            Assert.Equal(look, answer.RootElement.GetProperty("look").GetString());
            Assert.Equal("game", answer.RootElement.GetProperty("room").GetProperty("id").GetString());
            Assert.Equal(main.Silo.ToParsableString(), answer.RootElement.GetProperty("room").GetProperty("silo").GetString());
        }
        else
        {
            Assert.Equal((int)status, answer.RootElement.GetProperty("status").GetInt32());
        }

        string[] noAnswer = situation switch
        {
            Situation.FoundAfterAFailure or Situation.NotAnswered => [other.Silo.ToParsableString()],
            Situation.ManifestUnknown => [joined.Silo.ToParsableString()],
            _ => [],
        };
        Assert.Equal(noAnswer, Strings(missing.GetProperty("noAnswer")));
        Assert.Equal(situation == Situation.OlderVersion ? [other.Silo.ToParsableString()] : [], Strings(missing.GetProperty("olderVersion")));
        if (situation == Situation.Found)
        {
            Assert.Equal("start", answer.RootElement.GetProperty("state").GetProperty("fen").GetString());
            Assert.Equal(15, answer.RootElement.GetProperty("stateBytes").GetInt32());
        }
    }

    [Fact]
    public async Task An_unknown_sort_or_a_limit_out_of_range_is_400()
    {
        (FakeSilos silos, FakeInspector inspector) = DashboardAccessTests.OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        string[] invalid =
        [
            "rooms?sort=oldest", "rooms?sort=Members", "rooms?limit=0", "rooms?limit=501", "rooms?limit=-1", "rooms?limit=ten", "rooms?limit=1.5",
            "rooms?attention=maybe", "rooms?sort=members&sort=newest", "problems?limit=0", "problems?limit=201", "problems?limit=x",
            "room", "room?type=chess", "room?id=game", "room?type=chess&id=", "room?type=chess&id=game&id=other",
        ];
        foreach (string question in invalid)
        {
            using HttpResponseMessage response = await host.Client.GetAsync("/grainwire/api/v1/" + question);
            Assert.Equal((question, HttpStatusCode.BadRequest), (question, response.StatusCode));
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(400, problem.RootElement.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrEmpty(problem.RootElement.GetProperty("detail").GetString()));
        }

        Assert.Equal(0, inspector.Calls);

        // The defaults and the bounds are the design's: 100 rooms and 500 at most, 50 problems and 200 at most.
        (await GetJsonAsync(host, "/grainwire/api/v1/rooms", HttpStatusCode.OK)).Dispose();
        Assert.Equal(new RoomQuery(null, null, false, RoomSort.Attention, 100), inspector.LastQuery);
        (await GetJsonAsync(host, "/grainwire/api/v1/rooms?limit=500&sort=newest&attention=false&type=&search=", HttpStatusCode.OK)).Dispose();
        Assert.Equal(new RoomQuery(null, null, false, RoomSort.Newest, 500), inspector.LastQuery);
        (await GetJsonAsync(host, "/grainwire/api/v1/rooms?limit=1&sort=commands", HttpStatusCode.OK)).Dispose();
        Assert.Equal(new RoomQuery(null, null, false, RoomSort.Commands, 1), inspector.LastQuery);
        (await GetJsonAsync(host, "/grainwire/api/v1/problems", HttpStatusCode.OK)).Dispose();
        Assert.Equal((null, 50), inspector.LastProblems);
        (await GetJsonAsync(host, "/grainwire/api/v1/problems?limit=200&type=chess", HttpStatusCode.OK)).Dispose();
        Assert.Equal(("chess", 200), inspector.LastProblems);
    }

    [Fact]
    public async Task State_that_is_not_JSON_is_state_failed()
    {
        (FakeSilos silos, FakeInspector inspector) = DashboardAccessTests.OneRoom();

        // As a serializer of another format writes it: a MessagePack map of one entry.
        byte[] state = [0x81, 0xA3, (byte)'f', (byte)'e', (byte)'n', 0xA5, (byte)'s', (byte)'t', (byte)'a', (byte)'r', (byte)'t'];
        // Safe: OneRoom gives the room details.
        inspector.Details = inspector.Details! with { State = state, StateBytes = state.Length };
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        using JsonDocument answer = await GetJsonAsync(host, "/grainwire/api/v1/room?type=chess&id=game", HttpStatusCode.OK);

        Assert.Equal("state-failed", answer.RootElement.GetProperty("look").GetString());
        Assert.Equal(JsonValueKind.Null, answer.RootElement.GetProperty("state").ValueKind);
        Assert.Equal(state.Length, answer.RootElement.GetProperty("stateBytes").GetInt32());
        string? error = answer.RootElement.GetProperty("stateError").GetString();
        Assert.NotNull(error);
        Assert.StartsWith("The state is not JSON", error, StringComparison.Ordinal);
        Assert.InRange(error.Length, 1, RoomLook.MaxStateError);
    }

    /// <summary>
    /// A real silo and a host that is only an Orleans client of it, each with the dashboard: both find the room, and
    /// show what its GetInspectedState returns rather than its state.
    /// </summary>
    [Fact]
    public async Task GetInspectedState_is_what_the_API_returns()
    {
        TestClusterInfo cluster = new();
        await using TestNode silo = await TestNode.StartSiloWithGateway(cluster, primary: true,
            services: static services => services.AddGrainWireDashboard(), app: static app => app.MapGrainWireDashboard());
        await using TestNode client = await TestNode.StartGatewayOnly(cluster,
            services: static services => services.AddGrainWireDashboard(), app: static app => app.MapGrainWireDashboard());
        RoomAddress room = Rooms.New("dash-shown");
        FakeGateway gateway = new(silo.Grains);
        RoomReply created = await gateway.Join(room, "alice", "a1", options: new CreateOptions(Start: 7)).WaitAsync(s_wait);
        Assert.Equal(ReplyStatus.Ok, created.Status);
        string siloAddress = silo.App.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress.ToParsableString();

        foreach (TestNode host in new[] { silo, client })
        {
            using HttpClient http = new() { BaseAddress = new Uri($"http://127.0.0.1:{host.HttpPort}"), Timeout = s_wait };
            using HttpResponseMessage response = await http.GetAsync($"/grainwire/api/v1/room?type={Uri.EscapeDataString(room.Type)}&id={Uri.EscapeDataString(room.Id)}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument answer = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());

            JsonElement details = answer.RootElement;
            Assert.Equal("ok", details.GetProperty("look").GetString());
            Assert.Equal("""{"shown":70,"note":"inspected"}""", details.GetProperty("state").GetRawText());
            Assert.Equal((room.Type, room.Id, siloAddress, created.Incarnation),
                (details.GetProperty("room").GetProperty("type").GetString(), details.GetProperty("room").GetProperty("id").GetString(),
                    details.GetProperty("room").GetProperty("silo").GetString(), details.GetProperty("room").GetProperty("incarnation").GetString()));
            Assert.Equal("alice", Assert.Single(details.GetProperty("members").EnumerateArray()).GetProperty("player").GetString());
            Assert.Empty(Strings(details.GetProperty("missing").GetProperty("noAnswer")));

            using HttpResponseMessage overview = await http.GetAsync("/grainwire/api/v1/overview");
            using JsonDocument overviewAnswer = JsonDocument.Parse(await overview.Content.ReadAsByteArrayAsync());
            Assert.Equal(cluster.ClusterId, overviewAnswer.RootElement.GetProperty("cluster").GetString());
            Assert.Equal(siloAddress, Assert.Single(overviewAnswer.RootElement.GetProperty("silos").EnumerateArray()).GetProperty("silo").GetString());
        }
    }

    /// <summary>
    /// A user channel's id is the player id, which can hold anything. In a path, ASP.NET Core leaves an encoded slash
    /// as it is and decodes the rest, so alice/team and alice%2Fteam would read the same; in the query string each
    /// comes back as it was. All are active at once, so a mix-up would show another player's channel.
    /// </summary>
    [Fact]
    public async Task Each_user_channel_is_opened_by_its_own_player_id_whatever_its_characters()
    {
        TestClusterInfo cluster = new();
        await using TestNode silo = await TestNode.StartSiloWithGateway(cluster, primary: true,
            services: static services => services.AddGrainWireDashboard(), app: static app => app.MapGrainWireDashboard());
        string[] players = ["alice/team", "alice%2Fteam", "..", "a+b &c=d#é"];
        FakeGateway gateway = new(silo.Grains);
        foreach (string player in players)
        {
            Assert.Equal(ReplyStatus.Ok, (await gateway.Join(UserChannel.For(player), player, "c-" + player).WaitAsync(s_wait)).Status);
        }

        using HttpClient http = new() { BaseAddress = new Uri($"http://127.0.0.1:{silo.HttpPort}"), Timeout = s_wait };
        foreach (string player in players)
        {
            using JsonDocument answer = await GetJsonAsync(http,
                $"/grainwire/api/v1/room?type={Uri.EscapeDataString(UserChannel.RoomType)}&id={Uri.EscapeDataString(player)}", HttpStatusCode.OK);
            JsonElement details = answer.RootElement;
            Assert.Equal((UserChannel.RoomType, player),
                (details.GetProperty("room").GetProperty("type").GetString(), details.GetProperty("room").GetProperty("id").GetString()));
            Assert.Equal(player, Assert.Single(details.GetProperty("members").EnumerateArray()).GetProperty("player").GetString());
        }
    }

    [Fact]
    public async Task Without_the_trailing_slash_the_page_redirects_to_it_under_a_path_base_too()
    {
        (FakeSilos silos, _) = DashboardAccessTests.OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos, map: static app =>
        {
            app.UsePathBase("/base");
            app.UseRouting();
            app.MapGrainWireDashboard();
            app.MapGrainWireDashboard("/other/ops");
        });

        (string Asked, string To)[] redirects =
        [
            ("/grainwire", "/grainwire/"),
            ("/base/grainwire", "/base/grainwire/"),
            ("/base/grainwire?tab=problems", "/base/grainwire/?tab=problems"),
            ("/base/other/ops", "/base/other/ops/"),
        ];
        foreach ((string asked, string to) in redirects)
        {
            using HttpResponseMessage response = await host.Client.GetAsync(asked);
            Assert.Equal((asked, HttpStatusCode.MovedPermanently), (asked, response.StatusCode));
            Assert.Equal(to, response.Headers.Location?.OriginalString);
        }

        foreach (string page in new[] { "/grainwire/", "/base/grainwire/", "/base/other/ops/" })
        {
            using HttpResponseMessage response = await host.Client.GetAsync(page);
            Assert.Equal((page, HttpStatusCode.OK), (page, response.StatusCode));
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task The_page_has_the_content_security_policy_and_nosniff()
    {
        (FakeSilos silos, _) = DashboardAccessTests.OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        foreach ((string path, _) in DashboardAccessTests.Paths())
        {
            using HttpResponseMessage response = await host.Client.GetAsync(path);
            Assert.Equal(
                "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        }

        using HttpResponseMessage page = await host.Client.GetAsync("/grainwire/");
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PageFiles.Embedded.Index.Content, await page.Content.ReadAsByteArrayAsync());
    }

    /// <summary>
    /// Viewers of the same thing share one question of the cluster, and one who leaves does not end it for the others: a
    /// question that took the first viewer's request as its token would be cancelled, or asked twice.
    /// </summary>
    [Fact]
    public async Task A_viewer_who_leaves_does_not_end_the_question_for_the_others()
    {
        (FakeSilos silos, FakeInspector inspector) = DashboardAccessTests.OneRoom();
        inspector.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstLeft = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrivals = 0;
        try
        {
            await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos, services: StoppedClock, map: app =>
            {
                app.Use(async (context, next) =>
                {
                    if (Interlocked.Increment(ref arrivals) == 1)
                    {
                        context.RequestAborted.Register(() => firstLeft.TrySetResult());
                    }

                    await next(context);
                });
                app.MapGrainWireDashboard();
            });
            using HttpClient leaving = new() { BaseAddress = host.Client.BaseAddress, Timeout = s_wait };
            using CancellationTokenSource leave = new();

            Task<HttpResponseMessage> first = leaving.GetAsync("/grainwire/api/v1/room?type=chess&id=game", leave.Token);
            await inspector.Asked.Task.WaitAsync(s_wait);
            Task<HttpResponseMessage> second = host.Client.GetAsync("/grainwire/api/v1/room?type=chess&id=game");
            await Polling.Until(() => Volatile.Read(ref arrivals) == 2, "the second viewer's request");
            await leave.CancelAsync();
            await firstLeft.Task.WaitAsync(s_wait);
            inspector.Gate.SetResult();

            using HttpResponseMessage answer = await second.WaitAsync(s_wait);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            using JsonDocument details = JsonDocument.Parse(await answer.Content.ReadAsByteArrayAsync());
            Assert.Equal("ok", details.RootElement.GetProperty("look").GetString());
            Assert.Equal(1, inspector.Calls);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(s_wait));
        }
        finally
        {
            silos.ReleaseAll();
        }
    }

    [Fact]
    public async Task When_100_questions_are_being_asked_another_is_503_without_being_asked()
    {
        FakeSilos silos = new();
        FakeInspector inspector = silos.Add(1);
        inspector.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos, services: StoppedClock);
            Task<HttpResponseMessage>[] running =
                [.. Enumerable.Range(0, AnswerCache.MaxAnswers).Select(i => host.Client.GetAsync($"/grainwire/api/v1/room?type=chess&id=r{i}"))];
            await Polling.Until(() => inspector.Calls == AnswerCache.MaxAnswers, "100 questions being asked");

            using (JsonDocument refused = await GetJsonAsync(host, "/grainwire/api/v1/room?type=chess&id=r100", HttpStatusCode.ServiceUnavailable))
            {
                Assert.Equal(503, refused.RootElement.GetProperty("status").GetInt32());
            }

            Assert.Equal(AnswerCache.MaxAnswers, inspector.Calls);

            // Once they have their answers, a new question is asked again.
            inspector.Gate.SetResult();
            foreach (Task<HttpResponseMessage> request in running)
            {
                using HttpResponseMessage response = await request.WaitAsync(s_wait);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            (await GetJsonAsync(host, "/grainwire/api/v1/room?type=chess&id=r100", HttpStatusCode.NotFound)).Dispose();
            Assert.Equal(AnswerCache.MaxAnswers + 1, inspector.Calls);
        }
        finally
        {
            silos.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_question_the_cluster_could_not_answer_is_503_and_logged_once()
    {
        FakeSilos silos = new();
        silos.Add(1);
        silos.KnownFailure = new InvalidOperationException("The manifest is gone.");
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage response = await host.Client.GetAsync("/grainwire/api/v1/overview");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
        }

        LogEntry warning = Assert.Single(host.Log.Entries());
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
        Assert.IsType<InvalidOperationException>(warning.Exception);

        // A failure is not kept: once the cluster can be asked, it is.
        silos.KnownFailure = null;
        (await GetJsonAsync(host, "/grainwire/api/v1/overview", HttpStatusCode.OK)).Dispose();
    }

    /// <summary>
    /// The host stops while a question is being asked: the cache it shares cancels the question, which is neither the
    /// viewer leaving nor a failure of the cluster, so it is answered 503 and uses up no warning.
    /// </summary>
    [Fact]
    public async Task A_question_ended_by_the_host_stopping_is_503_and_not_logged()
    {
        (FakeSilos silos, FakeInspector inspector) = DashboardAccessTests.OneRoom();
        inspector.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos, services: StoppedClock);
            Task<HttpResponseMessage> asking = host.Client.GetAsync("/grainwire/api/v1/room?type=chess&id=game");
            await inspector.Asked.Task.WaitAsync(s_wait);

            host.App.Services.GetRequiredService<AnswerCache>().Dispose();

            using HttpResponseMessage response = await asking.WaitAsync(s_wait);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
            Assert.Empty(host.Log.Entries());
        }
        finally
        {
            silos.ReleaseAll();
        }
    }

    /// <summary>
    /// A state in Persian or Chinese is written as its own characters, not as \u escapes three times as long, and its
    /// numbers as the room wrote them, however many digits they have.
    /// </summary>
    [Fact]
    public async Task Text_beyond_ASCII_and_long_numbers_in_a_state_are_written_as_they_are()
    {
        (FakeSilos silos, FakeInspector inspector) = DashboardAccessTests.OneRoom();
        const string State = """{"نام":"شطرنج","棋":"象棋 <b>&'","id":9007199254740993,"share":0.10000000000000000555}""";
        byte[] state = Encoding.UTF8.GetBytes(State);
        // Safe: OneRoom gives the room details.
        inspector.Details = inspector.Details! with { State = state, StateBytes = state.Length };
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        using HttpResponseMessage response = await host.Client.GetAsync("/grainwire/api/v1/room?type=chess&id=game");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string answer = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("\"state\":" + State, answer, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_aborted_write_of_a_page_file_ends_quietly()
    {
        (FakeSilos silos, _) = DashboardAccessTests.OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);
        RouteEndpoint[] endpoints = [.. ((IEndpointRouteBuilder)host.App).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>()];
        using CancellationTokenSource aborted = new();
        await aborted.CancelAsync();

        foreach (string name in new[] { "GrainWire dashboard: page", "GrainWire dashboard: " + PageFiles.IndexName })
        {
            RouteEndpoint endpoint = endpoints.Single(endpoint => endpoint.DisplayName == name);
            DefaultHttpContext context = new() { RequestAborted = aborted.Token };
            context.Request.Path = "/grainwire/";
            context.Response.Body = new AbortedStream();
            context.SetEndpoint(endpoint);

            // Safe: an endpoint that routing maps has a request delegate.
            await endpoint.RequestDelegate!(context).WaitAsync(s_wait);
        }
    }

    /// <summary>A clock that never moves, so that no silo's limit runs out while a test holds its answer.</summary>
    private static void StoppedClock(IServiceCollection services) => services.AddSingleton<TimeProvider>(new FakeTimeProvider());

    /// <summary>A response body whose viewer has left: every write is cancelled.</summary>
    private sealed class AbortedStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromCanceled(cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromCanceled(cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static Task<JsonDocument> GetJsonAsync(DashboardHost host, string path, HttpStatusCode status) => GetJsonAsync(host.Client, path, status);

    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, string path, HttpStatusCode status)
    {
        using HttpResponseMessage response = await http.GetAsync(path);
        Assert.Equal((path, status), (path, response.StatusCode));
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(static item => item.GetString() ?? "(null)")];

    private static void AssertStuckRoom(JsonElement room, SiloAddress silo)
    {
        Assert.Equal(("chess", "stuck", silo.ToParsableString(), "inc-1"),
            (room.GetProperty("type").GetString(), room.GetProperty("id").GetString(), room.GetProperty("silo").GetString(), room.GetProperty("incarnation").GetString()));
        Assert.Equal(("2026-12-18T11:50:00Z", "2026-12-18T11:55:00Z", "2026-12-18T11:59:46Z"),
            (room.GetProperty("createdAt").GetString(), room.GetProperty("activeSince").GetString(), room.GetProperty("lastActivity").GetString()));
        Assert.Equal((true, false, 2, 1, 22L, 3L, 1L, true),
            (room.GetProperty("stored").GetBoolean(), room.GetProperty("creating").GetBoolean(), room.GetProperty("members").GetInt32(),
                room.GetProperty("online").GetInt32(), room.GetProperty("commands").GetInt64(), room.GetProperty("rejections").GetInt64(),
                room.GetProperty("problems").GetInt64(), room.GetProperty("stuck").GetBoolean()));
        JsonElement running = room.GetProperty("running");
        Assert.Equal(("command", "move", 14.25), (running.GetProperty("kind").GetString(), running.GetProperty("name").GetString(), running.GetProperty("seconds").GetDouble()));
        JsonElement latest = room.GetProperty("latestProblem");
        Assert.Equal(("hook", "OnJoin", "2026-12-18T11:59:48Z"), (latest.GetProperty("kind").GetString(), latest.GetProperty("name").GetString(), latest.GetProperty("at").GetString()));
    }

    private static void AssertProblem(JsonElement json, RoomProblem problem)
    {
        Assert.Equal(("2026-12-18T11:59:48Z", "hook", "chess", "stuck", "inc-1", "OnJoin", "anna"),
            (json.GetProperty("at").GetString(), json.GetProperty("kind").GetString(), json.GetProperty("type").GetString(), json.GetProperty("id").GetString(),
                json.GetProperty("incarnation").GetString(), json.GetProperty("name").GetString(), json.GetProperty("player").GetString()));
        Assert.Equal((typeof(InvalidOperationException).FullName, "No seat.", problem.StackTrace),
            (json.GetProperty("exception").GetString(), json.GetProperty("message").GetString(), json.GetProperty("stackTrace").GetString()));
    }
}
