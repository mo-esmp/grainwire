using GrainWire.Rules.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GrainWire.Rules;

/// <summary>
/// Adds rules services to GrainWire's silo registration.
/// </summary>
public static class RulesSiloExtensions
{
    /// <summary>
    /// Sets the rules service of a room type whose room class derives from <see cref="RulesRoomGrain"/> or
    /// <see cref="PresenceRulesRoomGrain"/>.
    /// </summary>
    /// <remarks>
    /// The silo checks, when it starts, that every rules room class has a rules service and that every rules service
    /// has valid options; it does not start otherwise. Calling this again for the same room type adds to its options.
    /// </remarks>
    /// <param name="builder">The GrainWire builder of the silo.</param>
    /// <param name="roomType">The room type (the name given to <see cref="RoomTypeAttribute"/>).</param>
    /// <param name="configure">Sets the options: <see cref="RulesOptions.Url"/> at least.</param>
    /// <returns>The same <paramref name="builder"/>, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="roomType"/> is empty.</exception>
    public static GrainWireSiloBuilder AddRules(this GrainWireSiloBuilder builder, string roomType, Action<RulesOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(roomType);
        ArgumentNullException.ThrowIfNull(configure);

        IServiceCollection services = builder.Services;
        RulesRegistrations? registrations = null;
        foreach (ServiceDescriptor descriptor in services)
        {
            if (descriptor.ServiceType == typeof(RulesRegistrations) && descriptor.ImplementationInstance is RulesRegistrations found)
            {
                registrations = found;
                break;
            }
        }

        if (registrations is null)
        {
            registrations = new RulesRegistrations();
            services.AddSingleton(registrations);
            services.AddSingleton<RulesClients>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILifecycleParticipant<ISiloLifecycle>, RulesValidator>());
        }

        registrations.Add(roomType);
        services.AddOptions<RulesOptions>(roomType).Configure(configure);
        return builder;
    }
}
