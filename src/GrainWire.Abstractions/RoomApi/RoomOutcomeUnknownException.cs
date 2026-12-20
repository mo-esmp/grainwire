namespace GrainWire;

/// <summary>
/// Thrown when a room could not save a change and cannot tell whether storage has it all the same: the provider may
/// have written it before it failed, or the room could not read its saved state back to check. Nothing was sent.
/// Sending the change again may apply it twice.
/// </summary>
public sealed class RoomOutcomeUnknownException()
    : Exception("The change could not be confirmed as saved, and it may have been saved all the same.");
