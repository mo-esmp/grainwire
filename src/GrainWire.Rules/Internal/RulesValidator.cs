using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;

namespace GrainWire.Rules.Internal;

/// <summary>
/// Refuses to start a silo with a rules room whose room type has no rules service, or with a rules service whose
/// options are not valid; and warns about a service that is called unsigned over the network.
/// </summary>
/// <param name="grainTypes">The grain classes registered in the silo.</param>
/// <param name="options">The options of each room type.</param>
/// <param name="registrations">The room types that have a rules service.</param>
/// <param name="log">Where the warning goes.</param>
internal sealed class RulesValidator(
    IOptions<GrainTypeOptions> grainTypes,
    IOptionsMonitor<RulesOptions> options,
    RulesRegistrations registrations,
    ILogger<RulesValidator> log)
    : ILifecycleParticipant<ISiloLifecycle>
{
    /// <summary>Subscribes the check to silo startup.</summary>
    /// <param name="lifecycle">The silo lifecycle.</param>
    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(RulesValidator), ServiceLifecycleStage.RuntimeInitialize, _ =>
        {
            Check();
            return Task.CompletedTask;
        });

    /// <summary>
    /// Checks every rules room class and every room type that has a rules service.
    /// </summary>
    /// <exception cref="InvalidOperationException">Something is wrong; the message says all of it.</exception>
    internal void Check()
    {
        List<string> problems = [];
        foreach (Type grainClass in grainTypes.Value.Classes)
        {
            if (grainClass.IsAbstract || !typeof(RulesRoomGrain).IsAssignableFrom(grainClass)
                || grainClass.GetCustomAttribute<RoomTypeAttribute>(inherit: false) is not { } roomType)
            {
                // A room class with no [RoomType] is refused by GrainWire's own check.
                continue;
            }

            if (!registrations.Contains(roomType.Name))
            {
                problems.Add($"{grainClass.Name} is a rules room of the room type '{roomType.Name}', which has no rules service: add one with AddRules(\"{roomType.Name}\", ...) in AddGrainWire.");
            }
        }

        foreach (string roomType in registrations.RoomTypes.Order(StringComparer.Ordinal))
        {
            RulesOptions settings = options.Get(roomType);
            problems.AddRange(settings.Validate(roomType));
            if (settings.SigningSecret is null && settings.Url is { IsAbsoluteUri: true } && !settings.IsLoopback)
            {
                log.LogWarning(
                    "The rules service of room type {RoomType} at {Url} is called without a signature: anyone who can reach it can send it requests. Set RulesOptions.SigningSecret.",
                    roomType, settings.Url);
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
    }
}
