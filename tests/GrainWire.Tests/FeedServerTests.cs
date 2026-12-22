using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FeedSample.Contracts;
using GrainWire.Client;
using JoinOptions = GrainWire.Client.JoinOptions;

namespace GrainWire.Tests;

/// <summary>
/// The feed sample's server, through the .NET client and its HTTP endpoint: what a feed keeps, who reads it, and what
/// it refuses. The browser tests in samples/Feed/Feed.WebClient/e2e cover catching up after a dropped connection.
/// </summary>
[Collection(FeedServerCollection.Name)]
public sealed class FeedServerTests(FeedServerFixture server) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    private readonly List<GrainWireClient> _clients = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (GrainWireClient client in _clients)
        {
            await client.DisposeAsync();
        }
    }

    private static string NewFeed() => "feed-" + Guid.NewGuid().ToString("N");

    private async Task<GrainWireClient> ConnectAsync(string name)
    {
        GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions { Url = server.MqttUrl, Username = name });
        _clients.Add(client);
        return client;
    }

    private async Task<Room<FeedView>> OpenAsync(string name, string feed, string? title = null)
    {
        GrainWireClient client = await ConnectAsync(name);
        return await client.JoinAsync<FeedView>("feed", feed, new JoinOptions { Create = true, Options = new CreateFeedOptions(title) }).WaitAsync(Wait);
    }

    private static Task<Notice> PostAsync(Room<FeedView> room, string? text) =>
        room.RequestAsync<Notice>("post", new { text }).WaitAsync(Wait);

    private static async Task<List<HistoryEvent>> AllKeptAsync(Room<FeedView> room)
    {
        List<HistoryEvent> all = [];
        // Pages that name no position continue before what the room has given this client since it joined, so a client
        // that got some notices live would miss them. Start above any position instead.
        long? before = int.MaxValue;
        while (true)
        {
            HistoryPage page = await room.GetHistoryAsync(100, before).WaitAsync(Wait);
            all.InsertRange(0, page.Events);
            if (!page.More || page.Events.Count == 0)
            {
                return all;
            }

            before = page.Events[0].Position;
        }
    }

    /// <summary>The room's view: a joined room always has one, since the join completes with its first snapshot.</summary>
    private static FeedView ViewOf(Room<FeedView> room) => room.View ?? throw new InvalidOperationException("A joined room has no view.");

    private static Notice NoticeOf(HistoryEvent kept) => kept.Data.Deserialize<Notice>(s_web)!;

    private async Task<HttpResponseMessage> AnnounceAsync(string feed, object? body, string? key = null)
    {
        HttpRequestMessage request = new(HttpMethod.Post, $"/api/feeds/{feed}/announcements") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        using HttpClient http = server.Http();
        return await http.SendAsync(request);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out JsonElement code) ? code.GetString() : null;
    }

    private static string CodeOf(Exception error) => error switch
    {
        RejectedException rejected => rejected.Code,
        RoomException room => room.Code,
        _ => error.GetType().Name,
    };

    [Fact]
    public async Task A_post_is_kept_and_a_reader_who_opens_the_feed_later_reads_it_with_its_position()
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed, "Releases");
        Notice posted = await PostAsync(alice, "  Release 1.2 is out  ");
        Assert.Equal("Release 1.2 is out", posted.Text);
        Assert.Equal(FeedRoomKinds.Post, posted.Kind);

        Room<FeedView> bob = await OpenAsync(FeedServerFixture.NewName("bob"), feed, "Ignored, the feed exists");
        Assert.Equal("Releases", ViewOf(bob).Title);
        HistoryEvent kept = Assert.Single(await AllKeptAsync(bob));
        Assert.Equal("posted", kept.Name);
        Assert.True(kept.Position > 0);
        Assert.Equal(posted, NoticeOf(kept));
    }

    [Fact]
    public async Task A_feed_created_without_a_title_is_titled_with_its_id_and_one_with_a_title_that_is_not_one_line_is_refused()
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed, "   ");
        Assert.Equal(feed, ViewOf(alice).Title);

        Exception refused = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => OpenAsync(FeedServerFixture.NewName("bob"), NewFeed(), "two\nlines"));
        Assert.Equal("create-denied", CodeOf(refused));
        Exception tooLong = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => OpenAsync(FeedServerFixture.NewName("bob"), NewFeed(), new string('t', 61)));
        Assert.Equal("create-denied", CodeOf(tooLong));
    }

    [Fact]
    public async Task A_reader_whose_name_a_mention_cannot_spell_is_not_let_in_and_creates_no_feed()
    {
        string feed = NewFeed();
        Exception denied = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => OpenAsync("Alice", feed));
        Assert.Equal("create-denied", CodeOf(denied));
        Assert.Equal(HttpStatusCode.NotFound, (await AnnounceAsync(feed, new { author = "ci-bot", text = "hello" })).StatusCode);

        // A feed that exists does not let them in either.
        await OpenAsync(FeedServerFixture.NewName("bob"), feed);
        Exception rejected = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => OpenAsync("Alice", feed));
        Assert.Equal("join-rejected", CodeOf(rejected));
    }

    [Fact]
    public async Task An_announcement_into_a_feed_nobody_has_open_is_kept_and_read_by_the_next_reader()
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        await alice.LeaveAsync();

        HttpResponseMessage response = await AnnounceAsync(feed, new { author = "ci-bot", text = "Deploy finished" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Notice announced = (await response.Content.ReadFromJsonAsync<Notice>(s_web))!;
        Assert.Equal(new Notice("ci-bot", "Deploy finished", announced.At, FeedRoomKinds.Announcement), announced);

        Room<FeedView> bob = await OpenAsync(FeedServerFixture.NewName("bob"), feed);
        Assert.Equal(announced, NoticeOf(Assert.Single(await AllKeptAsync(bob))));
    }

    [Fact]
    public async Task An_announcement_into_a_feed_that_does_not_exist_answers_404_and_creates_nothing()
    {
        string feed = NewFeed();
        HttpResponseMessage response = await AnnounceAsync(feed, new { author = "ci-bot", text = "hello" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("room-not-found", await CodeAsync(response));

        GrainWireClient client = await ConnectAsync(FeedServerFixture.NewName("alice"));
        Exception missing = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => client.JoinAsync<FeedView>("feed", feed).WaitAsync(Wait));
        Assert.Equal("room-not-found", CodeOf(missing));
    }

    [Fact]
    public async Task An_announcement_sent_twice_with_one_idempotency_key_is_posted_once_and_answered_with_the_same_notice()
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        string key = Guid.NewGuid().ToString("N");

        HttpResponseMessage first = await AnnounceAsync(feed, new { author = "ci-bot", text = "Build 41 passed" }, key);
        HttpResponseMessage second = await AnnounceAsync(feed, new { author = "ci-bot", text = "Build 41 passed" }, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(await first.Content.ReadFromJsonAsync<Notice>(s_web), await second.Content.ReadFromJsonAsync<Notice>(s_web));

        // Another key is another announcement.
        Assert.Equal(HttpStatusCode.OK, (await AnnounceAsync(feed, new { author = "ci-bot", text = "Build 41 passed" }, key + "x")).StatusCode);
        Assert.Equal(2, (await AllKeptAsync(alice)).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("del\u007fkey")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task An_idempotency_key_that_is_not_1_to_64_visible_ascii_characters_is_refused(string key)
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);

        HttpResponseMessage response = await AnnounceAsync(feed, new { author = "ci-bot", text = "hello" }, key);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid-key", await CodeAsync(response));
        Assert.Empty(await AllKeptAsync(alice));
    }

    [Fact]
    public async Task Two_idempotency_keys_on_one_request_are_refused()
    {
        string feed = NewFeed();
        await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        HttpRequestMessage request = new(HttpMethod.Post, $"/api/feeds/{feed}/announcements") { Content = JsonContent.Create(new { author = "ci-bot", text = "hello" }) };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", ["a", "b"]);
        using HttpClient http = server.Http();
        HttpResponseMessage response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("ci bot", "hello", "invalid-author")]
    [InlineData("CI-BOT", "hello", "invalid-author")]
    [InlineData(null, "hello", "invalid-author")]
    [InlineData("ci-bot", "", "invalid-text")]
    [InlineData("ci-bot", null, "invalid-text")]
    public async Task An_announcement_with_an_author_or_text_the_room_refuses_answers_400_with_its_code(string? author, string? text, string code)
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        HttpResponseMessage response = await AnnounceAsync(feed, new { author, text });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await CodeAsync(response));
        Assert.Empty(await AllKeptAsync(alice));
    }

    [Fact]
    public async Task An_announcement_with_half_of_a_surrogate_pair_is_refused_and_keeps_nothing()
    {
        // The .NET client writes a lone surrogate as U+FFFD, but JSON can spell one, and JSON.stringify in a browser does.
        // System.Text.Json refuses to read it into a string, here when the endpoint reads the body, and in the room when
        // it reads a member's payload (bad-payload); the room's own check is a second line.
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        using HttpClient http = server.Http();
        using StringContent body = new("""{"author":"ci-bot","text":"half \ud800 of a pair"}""", System.Text.Encoding.UTF8, "application/json");
        HttpResponseMessage response = await http.PostAsync($"/api/feeds/{feed}/announcements", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await AllKeptAsync(alice));
    }

    [Fact]
    public async Task An_announcement_with_no_body_or_a_feed_id_a_room_cannot_have_answers_400()
    {
        string feed = NewFeed();
        await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnnounceAsync(feed, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnnounceAsync("a%20b", new { author = "ci-bot", text = "hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnnounceAsync(new string('a', 129), new { author = "ci-bot", text = "hello" })).StatusCode);
    }

    [Fact]
    public async Task A_member_cannot_send_an_announcement()
    {
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), NewFeed());
        Exception refused = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => alice.RequestAsync<Notice>("announce", new { author = "ci-bot", text = "fake" }).WaitAsync(Wait));
        Assert.Equal("forbidden", CodeOf(refused));
        Assert.Empty(await AllKeptAsync(alice));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData(null)]
    [InlineData("bell \u0007")]
    public async Task A_post_whose_text_is_empty_or_not_text_is_refused_and_keeps_nothing(string? text)
    {
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), NewFeed());
        Exception refused = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => PostAsync(alice, text));
        Assert.Equal("invalid-text", CodeOf(refused));
        Assert.Empty(await AllKeptAsync(alice));
    }

    [Fact]
    public async Task A_post_of_1000_characters_is_kept_and_one_of_1001_is_refused()
    {
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), NewFeed());
        Exception refused = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => PostAsync(alice, new string('x', 1001)));
        Assert.Equal("invalid-text", CodeOf(refused));

        // Line breaks, tabs and a whole surrogate pair are text.
        string longest = "a\r\nb\tc 😀" + new string('x', 991);
        Assert.Equal(1000, longest.Length);
        Assert.Equal(longest, (await PostAsync(alice, longest)).Text);
        Assert.Single(await AllKeptAsync(alice));
    }

    [Fact]
    public async Task A_mention_is_kept_for_the_reader_it_names_also_one_who_never_opened_the_feed_and_no_other_reader_reads_it()
    {
        string feed = NewFeed();
        string alice = FeedServerFixture.NewName("alice");
        string bob = FeedServerFixture.NewName("bob");
        string dave = FeedServerFixture.NewName("dave");
        Room<FeedView> aliceRoom = await OpenAsync(alice, feed);
        Room<FeedView> bobRoom = await OpenAsync(bob, feed);

        TaskCompletionSource<Notice> bobMentioned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bobRoom.On<Notice>("mentioned", notice => bobMentioned.TrySetResult(notice));
        Notice posted = await PostAsync(aliceRoom, $"@{bob} and @{dave}: please review");
        Assert.Equal(posted, await bobMentioned.Task.WaitAsync(Wait));

        // Dave was never in the feed: what was kept for him is there when he opens it.
        Room<FeedView> daveRoom = await OpenAsync(dave, feed);
        Assert.Equal(["posted", "mentioned"], (await AllKeptAsync(daveRoom)).Select(kept => kept.Name));

        // Alice, who posted it, and Carol, whom it does not name, read the notice and no mention.
        Assert.Equal(["posted"], (await AllKeptAsync(aliceRoom)).Select(kept => kept.Name));
        Room<FeedView> carolRoom = await OpenAsync(FeedServerFixture.NewName("carol"), feed);
        Assert.Equal(["posted"], (await AllKeptAsync(carolRoom)).Select(kept => kept.Name));
    }

    [Fact]
    public async Task A_notice_tells_each_name_once_and_never_its_author_and_at_most_five_people()
    {
        string feed = NewFeed();
        string alice = FeedServerFixture.NewName("alice");
        Room<FeedView> aliceRoom = await OpenAsync(alice, feed);
        string[] names = [.. Enumerable.Range(0, 6).Select(_ => FeedServerFixture.NewName("reader"))];

        await PostAsync(aliceRoom, $"@{alice} @{names[0]} @{names[0].ToUpperInvariant()} {string.Join(' ', names.Select(name => "@" + name))}");

        for (int i = 0; i < names.Length; i++)
        {
            Room<FeedView> room = await OpenAsync(names[i], feed);
            int mentions = (await AllKeptAsync(room)).Count(kept => kept.Name == "mentioned");
            Assert.Equal(i < 5 ? 1 : 0, mentions);
        }

        Assert.DoesNotContain(await AllKeptAsync(aliceRoom), kept => kept.Name == "mentioned");
    }

    [Fact]
    public async Task The_topic_is_in_the_next_snapshot_and_in_no_page_of_history()
    {
        string feed = NewFeed();
        Room<FeedView> alice = await OpenAsync(FeedServerFixture.NewName("alice"), feed);
        await alice.RequestAsync("set-topic", new TopicRequest("  Freeze until Friday ")).WaitAsync(Wait);

        Room<FeedView> bob = await OpenAsync(FeedServerFixture.NewName("bob"), feed);
        Assert.Equal("Freeze until Friday", ViewOf(bob).Topic);
        Assert.Empty(await AllKeptAsync(bob));

        await alice.RequestAsync("set-topic", new TopicRequest("")).WaitAsync(Wait);
        Room<FeedView> carol = await OpenAsync(FeedServerFixture.NewName("carol"), feed);
        Assert.Null(ViewOf(carol).Topic);

        Exception refused = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => alice.RequestAsync("set-topic", new TopicRequest("two\nlines")).WaitAsync(Wait));
        Assert.Equal("invalid-topic", CodeOf(refused));
        Exception tooLong = await Assert.ThrowsAnyAsync<GrainWireClientException>(() => alice.RequestAsync("set-topic", new TopicRequest(new string('t', 121))).WaitAsync(Wait));
        Assert.Equal("invalid-topic", CodeOf(tooLong));
    }

    [Fact]
    public async Task A_feed_keeps_the_newest_notices_up_to_its_limit()
    {
        string feed = NewFeed();
        await OpenAsync(FeedServerFixture.NewName("alice"), feed);

        // Announcements, since a member's commands are held to the gateway's rate.
        int total = FeedServerFixture.MaxEvents + 30;
        for (int i = 1; i <= total; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await AnnounceAsync(feed, new { author = "ci-bot", text = $"n{i}" })).StatusCode);
        }

        Room<FeedView> bob = await OpenAsync(FeedServerFixture.NewName("bob"), feed);
        List<HistoryEvent> kept = await AllKeptAsync(bob);
        Assert.Equal(Enumerable.Range(total - FeedServerFixture.MaxEvents + 1, FeedServerFixture.MaxEvents).Select(i => $"n{i}"), kept.Select(k => NoticeOf(k).Text));
    }
}

/// <summary>The kinds of notice, as the feed room names them.</summary>
file static class FeedRoomKinds
{
    public const string Post = FeedSample.Server.Feeds.FeedRoom.PostKind;
    public const string Announcement = FeedSample.Server.Feeds.FeedRoom.AnnouncementKind;
}
