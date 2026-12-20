using ChatSample.Server.Data;
using GrainWire;
using GrainWire.Protocol;

namespace ChatSample.Server.Rooms;

/// <summary>
/// Tells users and rooms about changes made elsewhere: users about new messages and memberships, on their user
/// channel; open chat rooms about members who came or went, with a command from the server, which only the room's
/// handler marked <c>From = CommandSenders.Server</c> accepts. A failed call is logged and never fails the caller,
/// because the database change it reports is already saved and the clients and rooms catch up from the database on
/// their own.
/// </summary>
public sealed class RoomNotifier(IRoomCommands rooms, ILogger<RoomNotifier> log)
{
    /// <summary>Sends a notice to the user's channel without waiting for it. Never throws.</summary>
    public void Inbox(string username, InboxNotice notice)
    {
        try
        {
            // One-way: the call returns as soon as it is sent. A user who has nothing open misses it, and their chat
            // list is loaded from the database when they come back.
            rooms.PostToUser(new PlayerId(username), notice.Event, new { chatId = notice.ChatId, message = notice.Message });
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Could not tell {User}'s inbox about {Event} in chat {Chat}.", username, notice.Event, notice.ChatId);
        }
    }

    /// <summary>
    /// Tells the chat's room, if it is open, that its members changed. A call that fails, or a room that answers with
    /// an error (it could not read the database, or could not save), is tried once more; <c>room-not-found</c> and a
    /// rejection are final. If both attempts fail, the room still catches up: it reads the member list from the
    /// database again on the next message and the next join.
    /// </summary>
    public async Task ChatMembersChangedAsync(string chatId)
    {
        for (int attempt = 1; ; attempt++)
        {
            RoomCommandResult result;
            try
            {
                result = await rooms.SendAsync(new RoomAddress("chat", chatId), "members-changed");
            }
            catch (Exception e) when (attempt < 2)
            {
                log.LogInformation(e, "Telling chat {Chat} about a member change failed; trying again.", chatId);
                continue;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Could not tell chat {Chat} about a member change.", chatId);
                return;
            }

            // room-not-found is the usual answer: nobody has the chat open, and there is nobody to tell.
            if (result.Status == ReplyStatus.Ok || result.Code == Wire.Codes.RoomNotFound)
            {
                return;
            }

            if (result.Status == ReplyStatus.Error && attempt < 2)
            {
                log.LogInformation("Chat {Chat} failed to take a member change ({Code}); trying again.", chatId, result.Code);
                continue;
            }

            log.LogWarning("Chat {Chat} did not take a member change: {Code} {Reason}", chatId, result.Code, result.Reason);
            return;
        }
    }
}

/// <summary>
/// Something a user should hear about in a chat they may not have open. <paramref name="Event"/> is
/// <c>activity</c> (a new message), <c>added</c> or <c>removed</c>, and is the name of the notice on the user's channel.
/// <paramref name="Message"/> is set only for <c>activity</c>.
/// </summary>
public sealed record InboxNotice(string Event, string ChatId, MessageDto? Message);
