namespace GrainWire.Bench;

/// <summary>Places the players of <c>drops</c> in rooms. A player's gateway is <c>player % 2</c>.</summary>
public static class RoomPlacement
{
    /// <summary>
    /// Every player in <paramref name="roomsPerPlayer"/> rooms of <paramref name="members"/> players each, with
    /// players of both gateways in every room. Element <c>r</c> holds the players of room <c>r</c>. The same arguments
    /// always give the same placement.
    /// </summary>
    /// <exception cref="ArgumentException">The players are odd in number or do not fill whole rooms.</exception>
    public static int[][] Place(int players, int members, int roomsPerPlayer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(members, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(roomsPerPlayer, 1);
        if (players % 2 != 0 || players % members != 0)
        {
            throw new ArgumentException("The players must be even in number and fill whole rooms.", nameof(players));
        }

        int half = players / 2;
        int perLayer = players / members;
        int[][] rooms = new int[perLayer * roomsPerPlayer][];
        int[] order = new int[players];
        for (int layer = 0; layer < roomsPerPlayer; layer++)
        {
            // Each layer gives every player one room. Interleaving the even players (one gateway) with the odd ones
            // (the other) puts both gateways in every room; rotating the two by different amounts gives a player
            // other companions in each layer.
            int evenShift = layer;
            int oddShift = layer * ((members / 2) + 1);
            for (int i = 0; i < half; i++)
            {
                order[2 * i] = 2 * ((i + evenShift) % half);
                order[(2 * i) + 1] = (2 * ((i + oddShift) % half)) + 1;
            }

            for (int r = 0; r < perLayer; r++)
            {
                rooms[(layer * perLayer) + r] = order[(r * members)..((r + 1) * members)];
            }
        }

        return rooms;
    }
}
