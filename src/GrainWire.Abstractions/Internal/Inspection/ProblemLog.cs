namespace GrainWire.Internal;

/// <summary>
/// The problems of the rooms of a silo: the latest <see cref="Capacity"/> of all its rooms, and at most
/// <see cref="PerRoom"/> of one, so that one failing room cannot push out the others. A problem stays when its room
/// closes, until newer ones push it out. With <see cref="RoomProblem.MaxCharacters"/> characters each, they take at most
/// about 8 MB. One list under one lock: rooms add while others read, and a problem is rare.
/// </summary>
internal sealed class ProblemLog
{
    /// <summary>The most problems a silo keeps.</summary>
    public const int Capacity = 1_000;

    /// <summary>The most problems a silo keeps of one room.</summary>
    public const int PerRoom = 10;

    // Oldest first.
    private readonly List<RoomProblem> _problems = new(Capacity);
    private readonly Dictionary<(string Type, string Id), int> _perRoom = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// Keeps a problem. When its room has <see cref="PerRoom"/> already, that room's oldest goes; otherwise, when the
    /// silo has <see cref="Capacity"/>, the silo's oldest goes.
    /// </summary>
    /// <param name="problem">The problem.</param>
    public void Add(RoomProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        (string Type, string Id) room = (problem.RoomType, problem.RoomId);
        lock (_gate)
        {
            int count = _perRoom.GetValueOrDefault(room);
            if (count >= PerRoom)
            {
                _problems.RemoveAt(_problems.FindIndex(kept => kept.RoomType == room.Type && kept.RoomId == room.Id));
                count--;
            }
            else if (_problems.Count >= Capacity)
            {
                RoomProblem oldest = _problems[0];
                _problems.RemoveAt(0);
                (string Type, string Id) oldestRoom = (oldest.RoomType, oldest.RoomId);
                if (oldestRoom == room)
                {
                    count--;
                }
                else if (_perRoom[oldestRoom] == 1)
                {
                    _perRoom.Remove(oldestRoom);
                }
                else
                {
                    _perRoom[oldestRoom]--;
                }
            }

            _problems.Add(problem);
            _perRoom[room] = count + 1;
        }
    }

    /// <summary>The problems kept of one room, newest first.</summary>
    /// <param name="type">The room type name.</param>
    /// <param name="id">The room's id.</param>
    /// <returns>At most <see cref="PerRoom"/> problems; none when the silo keeps none of the room.</returns>
    public IReadOnlyList<RoomProblem> OfRoom(string type, string id)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(id);
        List<RoomProblem> found = [];
        lock (_gate)
        {
            if (!_perRoom.ContainsKey((type, id)))
            {
                return found;
            }

            for (int i = _problems.Count - 1; i >= 0; i--)
            {
                RoomProblem problem = _problems[i];
                if (problem.RoomType == type && problem.RoomId == id)
                {
                    found.Add(problem);
                }
            }
        }

        return found;
    }

    /// <summary>The latest problems of the silo, newest first.</summary>
    /// <param name="type">Only the problems of this room type; null for all.</param>
    /// <param name="limit">The most to return.</param>
    /// <returns>At most <paramref name="limit"/> problems.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is negative.</exception>
    public IReadOnlyList<RoomProblem> Latest(string? type, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        List<RoomProblem> found = [];
        lock (_gate)
        {
            for (int i = _problems.Count - 1; i >= 0 && found.Count < limit; i--)
            {
                RoomProblem problem = _problems[i];
                if (type is null || problem.RoomType == type)
                {
                    found.Add(problem);
                }
            }
        }

        return found;
    }
}
