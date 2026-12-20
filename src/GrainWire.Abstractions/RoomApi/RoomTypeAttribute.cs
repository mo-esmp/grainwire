using Orleans.Metadata;

namespace GrainWire;

/// <summary>
/// Marks a <see cref="RoomGrain{TState}"/> subclass and gives the room type its name (the first topic segment after <c>rooms/</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RoomTypeAttribute : Attribute, IGrainTypeProviderAttribute
{
    /// <summary>
    /// Names the room type.
    /// </summary>
    /// <param name="name">The room type name. It must be a valid address segment.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid room type name.</exception>
    public RoomTypeAttribute(string name)
    {
        if (!RoomAddress.IsValidSegment(name))
        {
            throw new ArgumentException($"'{name}' is not a valid room type name.", nameof(name));
        }

        Name = name;
    }

    /// <summary>
    /// Names a room type of the framework's own, such as the user channel. Its name starts with a dollar sign, which
    /// no app's room type can, so the two never collide.
    /// </summary>
    /// <param name="name">The reserved name: a dollar sign, then a valid address segment.</param>
    /// <param name="reserved">Always true: tells this constructor from the public one.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a reserved room type name.</exception>
    internal RoomTypeAttribute(string name, bool reserved)
    {
        if (!reserved || name is not ['$', .. string rest] || !RoomAddress.IsValidSegment(rest))
        {
            throw new ArgumentException($"'{name}' is not a reserved room type name.", nameof(name));
        }

        Name = name;
    }

    /// <summary>
    /// The room type name.
    /// </summary>
    public string Name { get; }

    /// <inheritdoc />
    GrainType IGrainTypeProviderAttribute.GetGrainType(IServiceProvider services, Type type) => RoomAddress.GrainTypeFor(Name);
}
