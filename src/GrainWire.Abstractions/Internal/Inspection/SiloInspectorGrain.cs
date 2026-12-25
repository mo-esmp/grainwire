using System.Runtime.InteropServices;
using Orleans.Concurrency;
using Orleans.GrainDirectory;
using Orleans.Metadata;

namespace GrainWire.Internal;

/// <summary>
/// The inspector of one silo: it answers from the silo's <see cref="RoomTable"/> and <see cref="ProblemLog"/>, which it
/// only reads, so its questions interleave. It is placed on the silo its key names by <see cref="SiloKeyedPlacement"/>,
/// and found through <see cref="InspectorDirectory"/>, which asks no other silo; it refuses to run anywhere else.
/// </summary>
/// <param name="local">This silo.</param>
/// <param name="membership">The cluster's membership, as this silo follows it.</param>
/// <param name="manifest">The grain types of the silos, as this silo knows them.</param>
/// <param name="table">This silo's rooms.</param>
/// <param name="problems">This silo's problems.</param>
/// <param name="time">The clock of the answers' <see cref="SiloAnswer.At"/>.</param>
[GrainType(GrainTypeName)]
[SiloKeyedPlacement]
[GrainDirectory(InspectorDirectory.Name)]
[Reentrant]
internal sealed class SiloInspectorGrain(
    ILocalSiloDetails local,
    IClusterMembershipService membership,
    IClusterManifestProvider manifest,
    RoomTable table,
    ProblemLog problems,
    TimeProvider time) : Grain, ISiloInspectorGrain
{
    /// <summary>The name of the grain type.</summary>
    public const string GrainTypeName = "gw-inspector";

    /// <summary>The grain type, as the silos' manifests list it.</summary>
    public static GrainType GrainType { get; } = GrainType.Create(GrainTypeName);

    /// <summary>Refuses to run on a silo its key does not name: it would answer for the wrong rooms.</summary>
    /// <exception cref="InvalidOperationException">This silo is not the one the key names.</exception>
    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        string key = this.GetPrimaryKeyString();
        string here = local.SiloAddress.ToParsableString();
        if (!string.Equals(key, here, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The inspector of silo {key} cannot run on silo {here}.");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<SiloOverview> Overview()
    {
        long now = Environment.TickCount64;
        Dictionary<string, (int Rooms, int Online)> types = new(StringComparer.Ordinal);
        int attention = 0;
        foreach (RoomSummary summary in table.Rooms)
        {
            ref (int Rooms, int Online) count = ref CollectionsMarshal.GetValueRefOrAddDefault(types, summary.RoomType, out _);
            count = (count.Rooms + 1, count.Online + summary.Online);
            if (RoomOrder.NeedsAttention(summary, now))
            {
                attention++;
            }
        }

        List<TypeCount> counts = [.. types.Select(static type => new TypeCount(type.Key, type.Value.Rooms, type.Value.Online))];
        counts.Sort(static (x, y) => string.CompareOrdinal(x.Type, y.Type));
        List<CommandCount> commands = [.. table.ByCommand];
        commands.Sort(static (x, y) => string.CompareOrdinal(x.Type, y.Type) is var byType and not 0 ? byType : string.CompareOrdinal(x.Name, y.Name));
        return Task.FromResult(new SiloOverview
        {
            Silo = local.SiloAddress,
            At = time.GetUtcNow(),
            Peers = Peers(),
            Types = counts,
            Attention = attention,
            Commands = table.Commands,
            Rejections = table.Rejections,
            Problems = table.Problems,
            ByCommand = commands,
        });
    }

    /// <inheritdoc />
    public Task<SiloRooms> Rooms(RoomQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        (IReadOnlyList<RoomRow> rows, int matched) = RoomOrder.Select(table.Rooms, query, local.SiloAddress, Environment.TickCount64);
        return Task.FromResult(new SiloRooms
        {
            Silo = local.SiloAddress,
            At = time.GetUtcNow(),
            Peers = Peers(),
            Rooms = rows,
            Matched = matched,
        });
    }

    /// <inheritdoc />
    public Task<SiloProblems> Problems(string? type, int limit)
    {
        // All that match, to count them: the log keeps at most ProblemLog.Capacity.
        IReadOnlyList<RoomProblem> matching = problems.Latest(type, ProblemLog.Capacity);
        int take = Math.Clamp(limit, 1, RoomOrder.MaxProblems);
        return Task.FromResult(new SiloProblems
        {
            Silo = local.SiloAddress,
            At = time.GetUtcNow(),
            Peers = Peers(),
            Problems = matching.Count <= take ? matching : [.. matching.Take(take)],
            Matched = matching.Count,
        });
    }

    /// <summary>
    /// Whether <paramref name="type"/> and <paramref name="id"/> can name a room: an app's room has valid segments, and a
    /// user channel's id is the player id, whatever its characters.
    /// </summary>
    private static bool CanName(string type, string id) =>
        type == UserChannel.RoomType
            ? id is { Length: > 0 and <= UserChannel.MaxPlayerLength }
            : RoomAddress.IsValidSegment(type) && RoomAddress.IsValidSegment(id);

    /// <inheritdoc />
    public async Task<SiloRoom> Room(string type, string id)
    {
        RoomDetails? details = null;
        if (CanName(type, id)
            && table.TryGet(new RoomAddress(type, id).ToGrainId(), out RoomSummary? summary))
        {
            // Safe: TryGet returned true.
            RoomSummary found = summary!;
            try
            {
                details = await RoomLook.At(found, RoomLook.Wait);
            }
            catch (TimeoutException)
            {
                // Something has the room's turn; the look stays queued, for whoever asks next.
                details = new RoomDetails
                {
                    Room = RoomOrder.Row(found, local.SiloAddress, Environment.TickCount64), Outcome = LookOutcome.NoAnswer
                };
            }

            if (details is not null)
            {
                details = details with { Problems = problems.OfRoom(type, id) };
            }
        }

        return new SiloRoom
        {
            Silo = local.SiloAddress,
            At = time.GetUtcNow(),
            Peers = Peers(),
            Details = details,
        };
    }

    /// <summary>
    /// The silos this silo knows to be active, by the cluster's membership, with what its manifest says of each. A silo
    /// that is not in the manifest yet is listed as unknown (<see cref="PeerSilo.Unknown"/>).
    /// </summary>
    private List<PeerSilo> Peers()
    {
        ClusterManifest current = manifest.Current;
        List<PeerSilo> peers = [];
        foreach (ClusterMember member in membership.CurrentSnapshot.Members.Values)
        {
            if (member.Status != SiloStatus.Active)
            {
                continue;
            }

            current.Silos.TryGetValue(member.SiloAddress, out GrainManifest? grains);
            peers.Add(ClusterSilos.Describe(member.SiloAddress, grains));
        }

        return peers;
    }
}
