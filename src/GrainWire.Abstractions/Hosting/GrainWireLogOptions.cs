namespace GrainWire;

/// <summary>
/// How GrainWire's log lines name rooms. By default a line names a room by its type and a value that stands for its id,
/// such as <c>chess/#3f9a1c0e7b2d4a65</c>, so that whoever reads the logs does not learn the ids of private rooms, and
/// the lines of one room can still be found together. Every GrainWire part of an app reads the same options: the silo,
/// the gateway, an Orleans client and the dashboard. Set them with
/// <c>services.Configure&lt;GrainWireLogOptions&gt;(...)</c>, or bind them from configuration.
/// </summary>
/// <remarks>
/// The value is the first 8 bytes of HMAC-SHA256 over the UTF-8 text <c>type/id</c>, keyed with <see cref="IdKey"/>,
/// written as 16 lowercase hex digits after a <c>#</c>. A room id cannot contain <c>#</c>, so a value is never
/// mistaken for an id. Client ids are written as they are: they are not secret (see <c>docs/security.md</c>).
/// </remarks>
public sealed class GrainWireLogOptions
{
    /// <summary>The fewest bytes <see cref="IdKey"/> may have: 32.</summary>
    public const int MinIdKeyBytes = 32;

    /// <summary>
    /// Whether log lines name rooms by their ids, as they are. False by default. Turn it on where the logs are as
    /// private as the rooms, such as on a developer's machine, or for a while to look into a problem.
    /// </summary>
    public bool RawIds { get; set; }

    /// <summary>
    /// The key of the values that stand for room ids in log lines, at least <see cref="MinIdKeyBytes"/> random bytes
    /// (base64 in configuration). Give every silo and gateway of a cluster the same key, so that their lines of one
    /// room match. Null by default: then the key is SHA-256 of <c>GrainWire log ids/</c> and the cluster's
    /// <c>ServiceId</c>, which every server of the cluster already shares. That key is not secret, so it only hides ids
    /// that cannot be guessed, such as 128 random bits; set a secret one when ids can be guessed or are personal. The
    /// id of a user channel is its player's id.
    /// </summary>
    /// <remarks>A shorter key stops the host when it starts.</remarks>
    public byte[]? IdKey { get; set; }
}
