using GrainWire;

namespace FeedSample.Contracts;

// What travels between a feed and its clients, declared once. The server's room and the browser client work from this
// file: a name or a shape that does not match it fails their build. On the wire these are JSON with camelCase names.

/// <summary>
/// A feed: notices that anyone who opens it can read and post. The room keeps its notices, so a reader who was away
/// is caught up and can page back through older ones.
/// </summary>
[RoomContract("feed", View = typeof(FeedView))]
public interface IFeedRoom
{
    /// <summary>
    /// Posts a notice. It is kept, and every <c>@name</c> in it (at most five) is told privately.
    /// </summary>
    [RoomCommand("post")]
    Task<Notice> Post(PostRequest request);

    /// <summary>
    /// Sets the feed's topic, or clears it with an empty one. The topic is state: it is in every snapshot, and the
    /// event that announces it is not kept.
    /// </summary>
    [RoomCommand("set-topic")]
    Task SetTopic(TopicRequest request);

    /// <summary>
    /// A notice was posted. Kept: it reaches a reader who was away when they come back, and is in pages of history.
    /// </summary>
    [RoomEvent("posted")]
    void Posted(Notice data);

    /// <summary>
    /// A notice named you. Kept for you alone, also while you are not in the feed.
    /// </summary>
    [RoomEvent("mentioned")]
    void Mentioned(Notice data);

    /// <summary>
    /// The topic changed. Not kept: a reader who was away gets the topic from the snapshot.
    /// </summary>
    [RoomEvent("topic-changed")]
    void TopicChanged(TopicChangedEvent data);
}

/// <summary>
/// What the feed shows when someone opens it. The notices are not in it: they come as kept events and pages.
/// </summary>
/// <param name="Id">The feed's id, the room id.</param>
/// <param name="Title">The title the feed was created with, or its id.</param>
/// <param name="Topic">The current topic, or null for none.</param>
public sealed record FeedView(string Id, string Title, string? Topic);

/// <summary>
/// One notice.
/// </summary>
/// <param name="Author">Who posted it: the member, or the name an announcement gave.</param>
/// <param name="Text">The text, 1 to 1,000 characters.</param>
/// <param name="At">When the room accepted it.</param>
/// <param name="Kind">"post" from a member, or "announcement" from the server's announcements endpoint.</param>
public sealed record Notice(string Author, string Text, DateTimeOffset At, string Kind);

/// <summary>
/// The body of <c>post</c>.
/// </summary>
/// <param name="Text">The notice, 1 to 1,000 characters once trimmed.</param>
public sealed record PostRequest(string Text);

/// <summary>
/// The body of <c>set-topic</c>.
/// </summary>
/// <param name="Topic">The topic, up to 120 characters on one line. Null or empty clears it.</param>
public sealed record TopicRequest(string? Topic);

/// <summary>
/// The data of <c>topic-changed</c>.
/// </summary>
/// <param name="Topic">The new topic, or null when it was cleared.</param>
/// <param name="By">The member who changed it.</param>
public sealed record TopicChangedEvent(string? Topic, string By);

/// <summary>
/// The options of a feed's creation: what <c>join</c> with <c>create</c> passes.
/// </summary>
/// <param name="Title">The feed's title, 1 to 60 characters on one line. Null or empty uses the feed's id.</param>
public sealed record CreateFeedOptions(string? Title);
