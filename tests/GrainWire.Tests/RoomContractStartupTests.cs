using GrainWire.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// What a room with <see cref="ImplementsContractAttribute"/> is checked for when the silo starts. The analyzer of
/// <c>GrainWire.Contracts</c> reports the same when the room is built; this is what stops a room that was built
/// without it.
/// </summary>
public sealed class RoomContractStartupTests
{
    [Fact]
    public void A_room_that_handles_every_command_of_its_contract_starts()
    {
        RoomTypeInfo room = RoomTypeInfo.For(typeof(ScoreboardRoom));
        Assert.Equal(["add-points", "cheer", "find", "reset"], room.Handlers.Keys.Order());
        Assert.Equal("scoreboard", RoomTypeInfo.For(typeof(AnyCommandRoom)).RoomType);
    }

    [Fact]
    public void A_room_that_misses_a_command_of_its_contract_does_not_start()
    {
        InvalidOperationException missing = Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(NoResetRoom)));
        Assert.Equal(
            "NoResetRoom has no [OnMessage(\"reset\")] handler that members may send, but its contract IScoreboardRoom declares that command.",
            missing.Message);

        // A command the contract inherits, and a handler only server code may send.
        Assert.Contains("[OnMessage(\"cheer\")]", Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(NoCheerRoom))).Message);
        Assert.Contains("[OnMessage(\"reset\")]", Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(ServerResetRoom))).Message);
    }

    [Fact]
    public void A_handler_members_may_not_send_is_not_made_good_by_OnCommand()
    {
        // The handler wins over OnCommand when a command is dispatched, so a member who sends "reset" gets
        // "forbidden" and the fallback never sees it. OnCommand stands in only for a command with no handler.
        Assert.Equal(
            "AnyCommandButResetRoom has no [OnMessage(\"reset\")] handler that members may send, but its contract IScoreboardRoom declares that command.",
            Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(AnyCommandButResetRoom))).Message);
    }

    [Fact]
    public void A_room_of_another_type_than_its_contract_or_with_no_contract_at_all_does_not_start()
    {
        Assert.Equal(
            "OtherTypeRoom is the room type 'leaderboard', but its contract IScoreboardRoom is for the room type 'scoreboard'.",
            Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(OtherTypeRoom))).Message);
        Assert.Contains(
            "names System.String in [ImplementsContract], which is not a room contract",
            Assert.Throws<InvalidOperationException>(() => RoomTypeInfo.For(typeof(NoContractRoom))).Message);
    }

    // Not grains: only their reflection data is read. The analyzer says so (GW0011) and would say the rest too, which
    // is what the silo's own check is tested for here.
#pragma warning disable GW0011
    private abstract class Handlers
    {
        [OnMessage("add-points")]
        public ScoreChange? AddPoints(AddPointsRequest request) => null;

        [OnMessage("find")]
        public PlayerScore? Find(string player) => null;
    }

    [RoomType("scoreboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class NoResetRoom : Handlers
    {
        [OnMessage("cheer")]
        public void Cheer(CheerRequest request)
        {
        }
    }

    [RoomType("scoreboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class NoCheerRoom : Handlers
    {
        [OnMessage("reset")]
        public void Reset()
        {
        }
    }

    [RoomType("scoreboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class ServerResetRoom : Handlers
    {
        [OnMessage("cheer")]
        public void Cheer(CheerRequest request)
        {
        }

        [OnMessage("reset", From = CommandSenders.Server)]
        public void Reset()
        {
        }
    }

    [RoomType("leaderboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class OtherTypeRoom : Handlers;

    [RoomType("scoreboard")]
    [ImplementsContract(typeof(string))]
    private sealed class NoContractRoom : Handlers;

    /// <summary>A room that takes any command in <c>OnCommand</c> is not asked for a handler per command.</summary>
    [RoomType("scoreboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class AnyCommandRoom
    {
        private Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => Task.FromResult<object?>(null);
    }

    [RoomType("scoreboard")]
    [ImplementsContract(typeof(IScoreboardRoom))]
    private sealed class AnyCommandButResetRoom
    {
        [OnMessage("reset", From = CommandSenders.Server)]
        public void Reset()
        {
        }

        private Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => Task.FromResult<object?>(null);
    }
#pragma warning restore GW0011
}
