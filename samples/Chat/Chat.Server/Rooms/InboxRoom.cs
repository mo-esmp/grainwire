using ChatSample.Server.Data;
using GrainWire;

namespace ChatSample.Server.Rooms;

/// <summary>
/// One per user (the room id is the username). It holds no data: it tells the user's connections about chats
/// they do not have open.
/// </summary>
[RoomType("inbox")]
public sealed class InboxRoom : RoomGrain<InboxState>
{
    /// <summary>
    /// Sent by the API and the chat rooms, never by a client: passes the notice on to the user's open connections.
    /// An inbox nobody has open has no room, and the notice is dropped without starting one.
    /// </summary>
    [OnMessage("notify", From = CommandSenders.Server)]
    public void Notify(InboxNotice notice) =>
        Broadcast(notice.Event, new { chatId = notice.ChatId, message = notice.Message });

    /// <summary>Only the user the inbox belongs to may create it.</summary>
    protected override Task<CreateResult> OnCreate(CreateContext context) =>
        Task.FromResult(context.Creator.Value == RoomId ? CreateResult.Allow() : CreateResult.Deny("This is not your inbox."));

    /// <summary>Only the user the inbox belongs to may join it.</summary>
    protected override Task<JoinResult> OnJoin(JoinContext context) => Task.FromResult(OwnerOnly(context));

    /// <summary>Only the user the inbox belongs to may come back.</summary>
    protected override Task<JoinResult> OnRejoin(JoinContext context) => Task.FromResult(OwnerOnly(context));

    /// <summary>The inbox has nothing to show. The client reloads its chat list from the API on every snapshot.</summary>
    protected override object GetSnapshot(PlayerId viewer) => new { };

    private JoinResult OwnerOnly(JoinContext context) =>
        context.Player.Value == RoomId ? JoinResult.Accept() : JoinResult.Reject("This is not your inbox.");
}

/// <summary>
/// Something a user should hear about in a chat they may not have open. <paramref name="Event"/> is
/// <c>activity</c> (a new message), <c>added</c> or <c>removed</c>. <paramref name="Message"/> is set only for
/// <c>activity</c>. It is the payload of the inbox's <c>notify</c> command.
/// </summary>
public sealed record InboxNotice(string Event, string ChatId, MessageDto? Message);

/// <summary>The inbox room's state: it has none.</summary>
[GenerateSerializer]
public sealed class InboxState;
