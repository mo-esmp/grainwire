namespace GrainWire.Bench.Tests;

public class RoomPlacementTests
{
    public static TheoryData<int, int, int> Grid => new()
    {
        { 2000, 2, 1 },
        { 2000, 2, 5 },
        { 2000, 50, 1 },
        { 2000, 50, 5 },
        { 200, 50, 5 },
    };

    [Theory]
    [MemberData(nameof(Grid))]
    public void Every_player_is_in_exactly_M_rooms_and_every_room_has_S_distinct_members(int players, int members, int roomsPerPlayer)
    {
        int[][] rooms = RoomPlacement.Place(players, members, roomsPerPlayer);

        Assert.Equal(players * roomsPerPlayer / members, rooms.Length);
        Assert.All(rooms, room => Assert.Equal(members, room.Distinct().Count()));
        Assert.All(rooms, room => Assert.Equal(members, room.Length));
        int[] roomsOf = new int[players];
        foreach (int player in rooms.SelectMany(room => room))
        {
            roomsOf[player]++;
        }

        Assert.All(roomsOf, count => Assert.Equal(roomsPerPlayer, count));
    }

    [Theory]
    [MemberData(nameof(Grid))]
    public void Every_room_has_members_on_both_gateways(int players, int members, int roomsPerPlayer)
    {
        int[][] rooms = RoomPlacement.Place(players, members, roomsPerPlayer);

        Assert.All(rooms, room => Assert.Equal(2, room.Select(player => player % 2).Distinct().Count()));
    }

    [Fact]
    public void The_placement_is_the_same_every_time()
    {
        Assert.Equal(RoomPlacement.Place(2000, 50, 5), RoomPlacement.Place(2000, 50, 5));
    }
}
