using FeedSample.Contracts;
using GrainWire;

namespace FeedSample.Server.Feeds;

/// <summary>
/// One feed (the room id is the feed id). Its notices are kept events: the room keeps them in its history, which a
/// reader who was away is caught up from and can page back through. Its topic is state, and the event that announces
/// a new topic is not kept. The commands and events are declared in <see cref="IFeedRoom"/> (Feed.Contracts).
/// </summary>
[RoomType("feed")]
[ImplementsContract(typeof(IFeedRoom))]
public sealed partial class FeedRoom : RoomGrain<FeedState>
{
    /// <summary>The <see cref="Notice.Kind"/> of a member's notice.</summary>
    public const string PostKind = "post";

    /// <summary>The <see cref="Notice.Kind"/> of a notice from the announcements endpoint.</summary>
    public const string AnnouncementKind = "announcement";

    private const string InvalidName = "A name is 3 to 24 characters of a-z, 0-9, _, . and -, starting and ending with a letter or digit.";

    /// <summary>Posts a member's notice, keeps it, and tells each person it mentions.</summary>
    [OnMessage("post")]
    public Notice Post(PlayerId player, PostRequest request)
    {
        // A client can send {"text": null} although the contract says otherwise; CleanText refuses it.
        string? text = FeedRules.CleanText(request.Text);
        if (text is null)
        {
            Reject("A notice is 1 to 1,000 characters of text.", "invalid-text");
        }

        return Publish(player.Value, text, PostKind);
    }

    /// <summary>
    /// Posts a notice for server code: the announcements endpoint. No client can send it. A command never creates a
    /// room, so an announcement to a feed that does not exist answers <c>room-not-found</c>.
    /// </summary>
    [OnMessage("announce", From = CommandSenders.Server)]
    public Notice Announce(AnnounceRequest request)
    {
        if (!FeedRules.IsValidName(request.Author))
        {
            Reject("An author is 3 to 24 characters of a-z, 0-9, _, . and -.", "invalid-author");
        }

        string? text = FeedRules.CleanText(request.Text);
        if (text is null)
        {
            Reject("A notice is 1 to 1,000 characters of text.", "invalid-text");
        }

        return Publish(request.Author, text, AnnouncementKind);
    }

    /// <summary>Sets the topic, or clears it. The topic is in every snapshot, so its event is not kept.</summary>
    [OnMessage("set-topic")]
    public void SetTopic(PlayerId player, TopicRequest request)
    {
        string? topic = FeedRules.CleanTopic(request.Topic);
        if (topic is null)
        {
            Reject("A topic is up to 120 characters on one line.", "invalid-topic");
        }

        State.Topic = topic.Length == 0 ? null : topic;
        BroadcastTopicChanged(new TopicChangedEvent(State.Topic, player.Value));
    }

    /// <summary>Creates the feed with the title from the options, or the feed's id when there is none.</summary>
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        // Checked here as well as in OnJoin, so that a name the feed would not let in creates no feed either: with a
        // storage provider, a created feed stays.
        if (!FeedRules.IsValidName(context.Creator.Value))
        {
            return Task.FromResult(CreateResult.Deny(InvalidName));
        }

        string? title = FeedRules.CleanTitle(context.Options.As<CreateFeedOptions>()?.Title);
        if (title is null)
        {
            return Task.FromResult(CreateResult.Deny("A title is up to 60 characters on one line."));
        }

        State.Title = title.Length == 0 ? RoomId : title;
        return Task.FromResult(CreateResult.Allow());
    }

    /// <summary>
    /// Lets in everyone whose name a mention can reach. A feed is public: whoever opens it reads every notice it keeps,
    /// also those posted before they came. That is the reading rule of a kept broadcast, and the reason a feed suits
    /// it where a chat with private membership does not.
    /// </summary>
    protected override Task<JoinResult> OnJoin(JoinContext context) => Task.FromResult(
        FeedRules.IsValidName(context.Player.Value)
            ? JoinResult.Accept()
            : JoinResult.Reject(InvalidName));

    /// <summary>The feed's id, title and topic. Everyone sees the same.</summary>
    protected override object GetSnapshot(PlayerId viewer) => new FeedView(RoomId, State.Title, State.Topic);

    private Notice Publish(string author, string text, string kind)
    {
        Notice notice = new(author, text, Now, kind);

        // Kept: a reader who was away gets it when they come back, and anyone can page back to it while it is kept.
        BroadcastPosted(notice, keep: true);

        // Kept for each person alone, also while they are not in the feed: they read it when they open it. The
        // number is bounded, so that one notice cannot fill the history (which keeps the newest events by count) with
        // private copies and push out the public ones.
        foreach (string name in FeedRules.Mentions(text, author))
        {
            SendMentionedTo(new PlayerId(name), notice, keep: true);
        }

        return notice;
    }
}

/// <summary>The feed's state: its title and topic. The notices are not here; the room keeps them as events.</summary>
[GenerateSerializer]
public sealed class FeedState
{
    /// <summary>The title, or the feed's id when it was created without one.</summary>
    [Id(0)]
    public string Title { get; set; } = "";

    /// <summary>The topic, or null for none.</summary>
    [Id(1)]
    public string? Topic { get; set; }
}

/// <summary>The body of <c>announce</c>, which only server code sends.</summary>
/// <param name="Author">Who the notice is from, by the name rule.</param>
/// <param name="Text">The notice, 1 to 1,000 characters once trimmed.</param>
public sealed record AnnounceRequest(string? Author, string? Text);
