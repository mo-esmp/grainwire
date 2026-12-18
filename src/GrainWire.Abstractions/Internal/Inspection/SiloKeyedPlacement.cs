using Orleans.Placement;
using Orleans.Runtime.Placement;

namespace GrainWire.Internal;

/// <summary>
/// Places a grain on the silo its key names (<see cref="SiloAddress.ToParsableString"/>), and nowhere else. Registered
/// by <c>AddGrainWire</c> with <see cref="SiloKeyedPlacementDirector"/>.
/// </summary>
[GenerateSerializer, Immutable, SuppressReferenceTracking]
internal sealed class SiloKeyedPlacement : PlacementStrategy
{
    /// <summary>The one instance the attribute names.</summary>
    internal static SiloKeyedPlacement Instance { get; } = new();
}

/// <summary>Places the grain it marks with <see cref="SiloKeyedPlacement"/>.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class SiloKeyedPlacementAttribute() : PlacementAttribute(SiloKeyedPlacement.Instance);

/// <summary>
/// Decides where a grain of <see cref="SiloKeyedPlacement"/> goes: the silo its key names, when that silo is an active
/// one that has the grain. Always the same answer, and it asks no other silo.
/// </summary>
internal sealed class SiloKeyedPlacementDirector : IPlacementDirector
{
    /// <inheritdoc />
    /// <exception cref="OrleansException">
    /// The key is no silo address, or the silo it names is not among the active silos that have the grain: it is gone,
    /// or has not joined yet, or runs a version without the grain. The call to the grain fails with it.
    /// </exception>
    public Task<SiloAddress> OnAddActivation(PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string key = target.GrainIdentity.Key.ToString() ?? "";
        if (!SiloAddress.TryParse(key, null, out SiloAddress? silo))
        {
            throw new OrleansException($"Grain {target.GrainIdentity} is placed on the silo its key names, and '{key}' is no silo address.");
        }

        if (Array.IndexOf(context.GetCompatibleSilos(target), silo) < 0)
        {
            throw new OrleansException($"Grain {target.GrainIdentity} is placed on silo {key} alone, and that silo is not an active silo that has the grain.");
        }

        return Task.FromResult(silo);
    }
}
