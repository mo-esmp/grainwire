namespace GrainWire.Client;

/// <summary>Facts about an event besides its data.</summary>
/// <param name="Seq">
/// The event's position in this player's stream for the room. 0 for a <paramref name="Replayed"/> event, which is
/// not part of the stream.
/// </param>
/// <param name="History">
/// The event's position in the room's history when the room keeps it (<c>keep: true</c> on the server), otherwise
/// null. The same for every member, and it only grows.
/// </param>
/// <param name="Replayed">
/// True when the event was missed while this client was away and arrives now, with the snapshot that follows it.
/// </param>
public readonly record struct EventMeta(long Seq, long? History = null, bool Replayed = false);
