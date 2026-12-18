using System.Text;
using Orleans.Metadata;

namespace GrainWire.Internal;

/// <summary>The silos a host can ask about their rooms, and the inspector of each.</summary>
internal interface IClusterSilos
{
    /// <summary>
    /// The silos this host knows, with what each has, as far as the host knows: the list can be out of date, missing a
    /// silo that joined since or naming one that is gone, which the silos' own answers then correct.
    /// </summary>
    /// <returns>The silos, never a client.</returns>
    IReadOnlyList<PeerSilo> Known();

    /// <summary>The inspector of a silo. Getting it asks nothing; a call to it fails when the silo is not active.</summary>
    /// <param name="silo">The silo.</param>
    /// <returns>The silo's inspector.</returns>
    ISiloInspectorGrain InspectorOf(SiloAddress silo);
}

/// <summary>
/// The silos of the cluster by the host's own cluster manifest, which every silo and client holds locally (design 6.4):
/// no silo is asked for the list, so no silo that hangs can withhold it. A client's manifest can be up to a minute old,
/// and a client lists itself in it, which is left out.
/// </summary>
/// <param name="grains">The host's grain factory.</param>
/// <param name="manifest">The host's cluster manifest.</param>
internal sealed class ClusterSilos(IGrainFactory grains, IClusterManifestProvider manifest) : IClusterSilos
{
    private static readonly byte[] s_roomTypePrefix = Encoding.ASCII.GetBytes(RoomAddress.GrainTypePrefix);

    /// <inheritdoc />
    public IReadOnlyList<PeerSilo> Known()
    {
        List<PeerSilo> silos = [];
        foreach (KeyValuePair<SiloAddress, GrainManifest> silo in manifest.Current.Silos)
        {
            if (!silo.Key.IsClient)
            {
                silos.Add(Describe(silo.Key, silo.Value));
            }
        }

        return silos;
    }

    /// <inheritdoc />
    public ISiloInspectorGrain InspectorOf(SiloAddress silo)
    {
        ArgumentNullException.ThrowIfNull(silo);
        return grains.GetGrain<ISiloInspectorGrain>(silo.ToParsableString());
    }

    /// <summary>A silo by the grain types of its manifest.</summary>
    /// <param name="silo">The silo.</param>
    /// <param name="grains">Its manifest, or null when it is not known yet: then what it has is not known either.</param>
    /// <returns>The silo, whether it hosts any room type, and whether it has the inspector; or that it is unknown.</returns>
    public static PeerSilo Describe(SiloAddress silo, GrainManifest? grains)
    {
        ArgumentNullException.ThrowIfNull(silo);
        if (grains is null)
        {
            return new PeerSilo(silo, HasRooms: false, HasInspector: false, Unknown: true);
        }

        bool hasRooms = false;
        foreach (GrainType grainType in grains.Grains.Keys)
        {
            if (grainType.AsSpan().StartsWith(s_roomTypePrefix))
            {
                hasRooms = true;
                break;
            }
        }

        return new PeerSilo(silo, hasRooms, grains.Grains.ContainsKey(SiloInspectorGrain.GrainType));
    }
}
