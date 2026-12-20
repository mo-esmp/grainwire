using GrainWire.Internal;
using Microsoft.Extensions.Options;
using Orleans.Configuration;

namespace GrainWire;

/// <summary>
/// Refuses to start a silo that contains a room grain which could run two operations at once, or a room type whose
/// options cannot be built: a command filter whose services are missing, for one.
/// </summary>
/// <param name="grainTypes">The grain classes registered in the silo.</param>
/// <param name="roomOptions">The options of each room type.</param>
internal sealed class RoomGrainValidator(IOptions<GrainTypeOptions> grainTypes, IOptionsMonitor<RoomOptions> roomOptions)
    : ILifecycleParticipant<ISiloLifecycle>
{
    /// <summary>
    /// Subscribes the room grain check to silo startup.
    /// </summary>
    /// <param name="lifecycle">The silo lifecycle.</param>
    public void Participate(ISiloLifecycle lifecycle)
    {
        lifecycle.Subscribe(nameof(RoomGrainValidator), ServiceLifecycleStage.RuntimeInitialize, cancellationToken =>
        {
            foreach (Type grainClass in grainTypes.Value.Classes)
            {
                if (!IsRoomGrain(grainClass) || grainClass.IsAbstract)
                {
                    continue;
                }

                RoomTypeInfo info = RoomTypeInfo.For(grainClass);

                // Built here, where a mistake stops the silo, and not at the first room of the type: this resolves the
                // room type's command filters. The first activation would build them otherwise.
                _ = roomOptions.Get(info.RoomType);
            }

            return Task.CompletedTask;
        });
    }

    private static bool IsRoomGrain(Type type)
    {
        for (Type? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(RoomGrain<>))
            {
                return true;
            }
        }

        return false;
    }
}
