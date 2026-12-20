using ChatSample.Server.Rooms;
using GrainWire.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>How the chat sample's <see cref="RoomNotifier"/> treats the outcomes of telling a chat room about a member change.</summary>
public sealed class ChatRoomNotifierTests
{
    [Fact]
    public async Task An_error_from_the_room_is_tried_once_more_and_an_ok_after_it_ends_the_calls()
    {
        ScriptedCommands rooms = new(RoomReply.Error(Wire.Codes.HandlerError), RoomReply.Ok());
        await new RoomNotifier(rooms, NullLogger<RoomNotifier>.Instance).ChatMembersChangedAsync("c1");
        Assert.Equal(2, rooms.Calls);
    }

    [Fact]
    public async Task Two_errors_from_the_room_end_after_the_second_attempt()
    {
        ScriptedCommands rooms = new(RoomReply.Error(Wire.Codes.NotCommitted), RoomReply.Error(Wire.Codes.HandlerError), RoomReply.Ok());
        await new RoomNotifier(rooms, NullLogger<RoomNotifier>.Instance).ChatMembersChangedAsync("c1");
        Assert.Equal(2, rooms.Calls);
    }

    [Fact]
    public async Task A_room_that_is_not_open_and_a_rejection_are_final()
    {
        ScriptedCommands notOpen = new(RoomReply.Error(Wire.Codes.RoomNotFound), RoomReply.Ok());
        await new RoomNotifier(notOpen, NullLogger<RoomNotifier>.Instance).ChatMembersChangedAsync("c1");
        Assert.Equal(1, notOpen.Calls);

        ScriptedCommands rejected = new(RoomReply.Rejected(Wire.Codes.Forbidden), RoomReply.Ok());
        await new RoomNotifier(rejected, NullLogger<RoomNotifier>.Instance).ChatMembersChangedAsync("c1");
        Assert.Equal(1, rejected.Calls);
    }

    [Fact]
    public async Task A_call_that_throws_is_tried_once_more()
    {
        ScriptedCommands rooms = new(null, RoomReply.Ok());
        await new RoomNotifier(rooms, NullLogger<RoomNotifier>.Instance).ChatMembersChangedAsync("c1");
        Assert.Equal(2, rooms.Calls);
    }

    /// <summary>Answers each call with the next reply of its script; a null reply throws, as a failed Orleans call does.</summary>
    private sealed class ScriptedCommands(params RoomReply?[] replies) : IRoomCommands
    {
        private static readonly JsonRoomSerializer s_serializer = new();

        public int Calls { get; private set; }

        public Task<RoomCommandResult> SendAsync(
            RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null,
            CancellationToken cancellationToken = default)
        {
            RoomReply? reply = replies[Calls++];
            return reply is null
                ? Task.FromException<RoomCommandResult>(new TimeoutException("The call timed out."))
                : Task.FromResult(new RoomCommandResult(reply, s_serializer));
        }

        public void Post(RoomAddress room, string name, object? data = null) => throw new NotSupportedException();

        public Task<UserNoticeOutcome> SendToUserAsync(
            PlayerId player, string name, object? data = null, bool keep = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void PostToUser(PlayerId player, string name, object? data = null, bool keep = false) =>
            throw new NotSupportedException();
    }
}
