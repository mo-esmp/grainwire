using System.Text.Json;

namespace GrainWire.Client;

/// <summary>An event the room keeps, as it is sent again: before a snapshot, or in a page of history.</summary>
/// <param name="Name">The event name.</param>
/// <param name="Position">The event's position in the room's history.</param>
/// <param name="Data">The event payload. <see cref="JsonValueKind.Undefined"/> when the event has none.</param>
public sealed record HistoryEvent(string Name, long Position, JsonElement Data);
