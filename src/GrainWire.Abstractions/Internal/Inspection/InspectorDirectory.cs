using Orleans.GrainDirectory;

namespace GrainWire.Internal;

/// <summary>
/// The grain directory of the silos' inspectors, which knows nothing and asks nobody. Orleans asks a grain's directory
/// where the grain is before it places it, and the default directory is spread over the silos: one that hangs could
/// hold up the first question to a healthy one. An inspector's place follows from its key, so this directory says it
/// knows of none, and <see cref="SiloKeyedPlacementDirector"/> decides each time, always the same; the silo that has
/// the activation finds it in its own catalog. Registered by <c>AddGrainWire</c> under <see cref="Name"/>, which
/// <see cref="SiloInspectorGrain"/> names.
/// </summary>
internal sealed class InspectorDirectory : IGrainDirectory
{
    /// <summary>The name the directory is registered under.</summary>
    public const string Name = "gw-inspector";

    /// <summary>Takes the activation as it is: there is only ever one, on the silo its key names.</summary>
    /// <param name="address">The activation's address.</param>
    /// <returns><paramref name="address"/>.</returns>
    public Task<GrainAddress?> Register(GrainAddress address) => Task.FromResult<GrainAddress?>(address);

    /// <summary>Takes the activation as it is, whatever was registered before it.</summary>
    /// <param name="address">The activation's address.</param>
    /// <param name="previousAddress">Ignored.</param>
    /// <returns><paramref name="address"/>.</returns>
    public Task<GrainAddress?> Register(GrainAddress address, GrainAddress? previousAddress) => Task.FromResult<GrainAddress?>(address);

    /// <summary>Knows of no activation, so that the placement director decides.</summary>
    /// <param name="grainId">The grain.</param>
    /// <returns>Null, at once.</returns>
    public Task<GrainAddress?> Lookup(GrainId grainId) => Task.FromResult<GrainAddress?>(null);

    /// <inheritdoc />
    public Task Unregister(GrainAddress address) => Task.CompletedTask;

    /// <inheritdoc />
    public Task UnregisterSilos(List<SiloAddress> siloAddresses) => Task.CompletedTask;
}
