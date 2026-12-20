using GrainWire.Protocol;
using Orleans.Concurrency;

namespace GrainWire.Internal;

/// <summary>
/// The grain interface of a user channel: a room's, and the notices server code sends the channel's owner.
/// </summary>
internal interface IUserChannelGrain : IRoomGrain
{
    /// <summary>
    /// Sends the channel's owner a notice: to their connections when they have the channel open, and into its history
    /// when it is to be kept.
    /// </summary>
    /// <param name="request">The notice.</param>
    /// <returns>What became of it. A failed save is a result too, since an exception of the room's would not cross Orleans.</returns>
    Task<UserNoticeResult> Notify(UserNoticeRequest request);

    /// <summary>Sends the channel's owner a notice, as <see cref="Notify"/> does, and answers nothing.</summary>
    /// <param name="request">The notice.</param>
    /// <returns>A task that completes when the call is handed over.</returns>
    [OneWay]
    Task PostNotify(UserNoticeRequest request);
}

/// <summary>A notice from server code to the owner of a user channel.</summary>
[GenerateSerializer]
internal sealed class UserNoticeRequest
{
    /// <summary>The event name: not empty, and not starting with a dollar sign.</summary>
    [Id(0)] public string Name { get; set; } = "";

    /// <summary>The payload, as the caller's serializer wrote it, or null for none. It is sent as it is.</summary>
    [Id(1)] public byte[]? Data { get; set; }

    /// <summary>True to keep the notice in the channel's history.</summary>
    [Id(2)] public bool Keep { get; set; }
}

/// <summary>What became of a notice, as the channel answers it: an outcome, or a save that failed.</summary>
[GenerateSerializer]
internal enum UserNoticeResult
{
    /// <summary>See <see cref="UserNoticeOutcome.Sent"/>.</summary>
    Sent,

    /// <summary>See <see cref="UserNoticeOutcome.Kept"/>.</summary>
    Kept,

    /// <summary>See <see cref="UserNoticeOutcome.Dropped"/>.</summary>
    Dropped,

    /// <summary>The save failed, and storage was read back without the notice: nothing was kept or sent.</summary>
    NotCommitted,

    /// <summary>The save failed, and storage may hold the notice: it was not sent.</summary>
    Unknown,
}

/// <summary>The user channel's state: it has none.</summary>
[GenerateSerializer]
internal sealed class UserChannelState;

/// <summary>
/// The user channel: one room for each player, keyed by the player id, that only that player may create or join.
/// Every connection of the player that joins <c>$user/me</c> is in it, and server code sends it notices with
/// <see cref="IRoomCommands.SendToUserAsync"/>. It holds no state and takes no commands; ordering, catch-up, kept
/// notices and presence are the room's own.
/// </summary>
[RoomType(UserChannel.RoomType, reserved: true)]
internal sealed class UserChannelGrain : RoomGrain<UserChannelState>, IUserChannelGrain
{
    /// <summary>A client that comes back to a channel created anew while it was away gets the new one's notices.</summary>
    private protected override bool CatchesUpFromAnotherIncarnation => true;

    /// <inheritdoc />
    Task<UserNoticeResult> IUserChannelGrain.Notify(UserNoticeRequest request) => NotifyAsync(RoomId, request);

    /// <inheritdoc />
    // Nobody waits for the outcome, and the room has recorded a failed save as a problem already.
    Task IUserChannelGrain.PostNotify(UserNoticeRequest request) => NotifyAsync(RoomId, request);

    /// <summary>Only the owner may create the channel.</summary>
    protected override Task<CreateResult> OnCreate(CreateContext context) =>
        Task.FromResult(IsOwner(context.Creator) ? CreateResult.Allow() : CreateResult.Deny("This is not your channel."));

    /// <summary>Only the owner may join the channel.</summary>
    protected override Task<JoinResult> OnJoin(JoinContext context) =>
        Task.FromResult(IsOwner(context.Player) ? JoinResult.Accept() : JoinResult.Reject("This is not your channel."));

    /// <summary>The channel has nothing to show but its notices.</summary>
    protected override object? GetSnapshot(PlayerId viewer) => null;

    /// <summary>The channel has no state to show an operator.</summary>
    protected override object? GetInspectedState() => null;

    private bool IsOwner(PlayerId player) => string.Equals(player.Value, RoomId, StringComparison.Ordinal);
}
