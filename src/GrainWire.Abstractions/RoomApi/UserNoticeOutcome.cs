namespace GrainWire;

/// <summary>
/// What became of a notice sent with <see cref="IRoomCommands.SendToUserAsync"/>.
/// </summary>
[GenerateSerializer]
public enum UserNoticeOutcome
{
    /// <summary>
    /// The user had their channel open on at least one connection, and the notice was sent to them. A notice sent with
    /// <c>keep: true</c> was kept as well.
    /// </summary>
    Sent,

    /// <summary>
    /// The user had nothing open, and the notice was kept for them: a client of theirs that comes back gets it, and
    /// any client of theirs can read it in the channel's history.
    /// </summary>
    Kept,

    /// <summary>
    /// The user had nothing open, and the notice was not kept: it was sent without <c>keep: true</c>, or the channel has
    /// no storage provider and so nowhere to keep it for a user who is not there.
    /// </summary>
    Dropped,
}
