namespace GrainWire.Internal;

/// <summary>What went wrong in a room, as the tag <c>grainwire.problem.kind</c> reports it (in lower case).</summary>
[GenerateSerializer]
internal enum ProblemKind : byte
{
    /// <summary>A command handler or <c>OnCommand</c> threw, or its result could not be serialized.</summary>
    Command,

    /// <summary>A hook (<c>OnCreate</c>, <c>OnJoin</c>, <c>OnRejoin</c>, <c>OnPresenceChanged</c>, <c>OnPlayerLeft</c>, <c>OnDeadline</c>) threw.</summary>
    Hook,

    /// <summary>Work that the room's own code ran through <c>ExecuteAsync</c> threw.</summary>
    Execute,

    /// <summary><c>GetSnapshot</c> threw, or its result could not be serialized.</summary>
    Snapshot,

    /// <summary>The record, or a block of kept events or of remembered commands, could not be written.</summary>
    Save,

    /// <summary>The saved state could not be read back after a failure.</summary>
    Reload,
}
