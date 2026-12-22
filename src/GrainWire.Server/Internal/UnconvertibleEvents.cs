using System.Text.Json;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// The kept events that a message in MessagePack was made without, because one of them has no MessagePack form. The
/// default value says there were none.
/// </summary>
/// <param name="Count">
/// How many were left out for this. A catch-up also counts the events older than <paramref name="Newest"/>. Events left
/// out for the size of the message are not counted.
/// </param>
/// <param name="Newest">The newest event that cannot be converted.</param>
/// <param name="Exception">Why it cannot be. Null when there is none.</param>
internal readonly record struct UnconvertibleEvents(int Count, KeptEvent Newest, JsonException? Exception);
