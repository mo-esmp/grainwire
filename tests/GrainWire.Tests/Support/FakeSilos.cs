using System.Net;
using GrainWire.Internal;

namespace GrainWire.Tests.Support;

/// <summary>
/// The silos a host knows by its manifest, each with a fake inspector; the inspector of any other throws. For the tests
/// of asking the cluster (<see cref="ClusterInspector"/>) and of the dashboard's API, without a cluster.
/// </summary>
internal sealed class FakeSilos : IClusterSilos
{
    /// <summary>When every fake inspector answers, by its clock.</summary>
    public static readonly DateTimeOffset Start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly List<PeerSilo> _known = [];
    private readonly Dictionary<SiloAddress, FakeInspector> _inspectors = [];

    /// <summary>The address of the silo made with <paramref name="number"/>.</summary>
    public static SiloAddress Address(int number) => SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11_000 + number), number);

    /// <summary>Adds a silo with an inspector that answers at once, with itself as its only peer.</summary>
    /// <param name="number">Makes the silo's address.</param>
    /// <param name="known">Whether the host's manifest lists it.</param>
    /// <param name="rooms">Whether the host's manifest says it has rooms.</param>
    /// <param name="inspector">Whether the host's manifest says it has the inspector.</param>
    public FakeInspector Add(int number, bool known = true, bool rooms = true, bool inspector = true)
    {
        SiloAddress silo = Address(number);
        FakeInspector fake = new(silo) { Peers = [new PeerSilo(silo, true, true)] };
        _inspectors.Add(silo, fake);
        if (known)
        {
            _known.Add(new PeerSilo(silo, rooms, inspector));
        }

        return fake;
    }

    /// <summary>What reading the host's own list of silos throws, as a fault of the host would; nothing when null.</summary>
    public Exception? KnownFailure { get; set; }

    public IReadOnlyList<PeerSilo> Known() => KnownFailure is { } failure ? throw failure : [.. _known];

    public ISiloInspectorGrain InspectorOf(SiloAddress silo) =>
        _inspectors.TryGetValue(silo, out FakeInspector? fake) ? fake : new FakeInspector(silo) { Throws = true };

    /// <summary>Lets every call that waits end, so that no test leaves one behind.</summary>
    public void ReleaseAll()
    {
        foreach (FakeInspector fake in _inspectors.Values)
        {
            fake.Gate?.TrySetResult();
        }
    }
}

/// <summary>
/// A silo's inspector that answers with what the test set, after <see cref="Gate"/> when there is one, or throws as a
/// silo that is gone does.
/// </summary>
internal sealed class FakeInspector(SiloAddress silo) : ISiloInspectorGrain
{
    private int _calls;

    public SiloAddress Silo { get; } = silo;
    public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? Gate { get; set; }
    public bool Throws { get; set; }
    public IReadOnlyList<PeerSilo> Peers { get; set; } = [];
    public IReadOnlyList<RoomRow> Rows { get; set; } = [];
    public int Matched { get; set; }
    public IReadOnlyList<RoomProblem> Problems { get; set; } = [];
    public int ProblemsMatched { get; set; }
    public RoomDetails? Details { get; set; }

    /// <summary>The overview's rooms by type; one type, "chess", with as many rooms as <see cref="Rows"/> when null.</summary>
    public IReadOnlyList<TypeCount>? Types { get; set; }

    /// <summary>The overview's rooms that need attention.</summary>
    public int Attention { get; set; }

    /// <summary>The overview's totals.</summary>
    public (long Commands, long Rejections, long Problems) Totals { get; set; }

    /// <summary>What the overview says the rooms did with each command.</summary>
    public IReadOnlyList<CommandCount> ByCommand { get; set; } = [];

    public RoomQuery? LastQuery { get; private set; }
    public (string Type, string Id)? LastRoom { get; private set; }
    public (string? Type, int Limit)? LastProblems { get; private set; }
    public int Calls => Volatile.Read(ref _calls);

    public Task<SiloOverview> Overview() =>
        AnswerAsync(() => new SiloOverview
        {
            Silo = Silo,
            At = FakeSilos.Start,
            Peers = Peers,
            Types = Types ?? [new TypeCount("chess", Rows.Count, 0)],
            Attention = Attention,
            Commands = Totals.Commands,
            Rejections = Totals.Rejections,
            Problems = Totals.Problems,
            ByCommand = ByCommand,
        });

    public Task<SiloRooms> Rooms(RoomQuery query)
    {
        LastQuery = query;
        return AnswerAsync(() => new SiloRooms { Silo = Silo, At = FakeSilos.Start, Peers = Peers, Rooms = Rows, Matched = Matched });
    }

    Task<SiloProblems> ISiloInspectorGrain.Problems(string? type, int limit)
    {
        LastProblems = (type, limit);
        return AnswerAsync(() => new SiloProblems { Silo = Silo, At = FakeSilos.Start, Peers = Peers, Problems = Problems, Matched = ProblemsMatched });
    }

    public Task<SiloRoom> Room(string type, string id)
    {
        LastRoom = (type, id);
        return AnswerAsync(() => new SiloRoom
        {
            Silo = Silo, At = FakeSilos.Start, Peers = Peers, Details = Details?.Room.Id == id ? Details : null
        });
    }

    private async Task<T> AnswerAsync<T>(Func<T> answer)
    {
        Interlocked.Increment(ref _calls);
        Asked.TrySetResult();
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Throws)
        {
            throw new OrleansException($"Silo {Silo} is not an active silo of the cluster.");
        }

        return answer();
    }
}
