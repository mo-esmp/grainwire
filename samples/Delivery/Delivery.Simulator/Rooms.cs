using DeliverySample.Contracts;
using GrainWire.Client;

namespace DeliverySample.Simulator;

/// <summary>
/// An order as a phone uses it. The build writes the rest of the class from <see cref="IOrderRoom"/>: a method for each
/// command and an <c>On…</c> for each event.
/// </summary>
[RoomProxy(typeof(IOrderRoom))]
public sealed partial class OrderRoom;

/// <summary>The city as a courier's phone uses it. The build writes the rest from <see cref="ICityRoom"/>.</summary>
[RoomProxy(typeof(ICityRoom))]
public sealed partial class CityRoom;
