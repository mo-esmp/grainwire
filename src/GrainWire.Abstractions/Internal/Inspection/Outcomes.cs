using GrainWire.Protocol;

namespace GrainWire.Internal;

/// <summary>
/// The values of the tag <c>grainwire.outcome</c>, which means the same in every meter: <c>error</c> says that
/// something is wrong on the server, <c>rejected</c> is every other refusal, so that an operator can alert on
/// <c>error</c>.
/// </summary>
internal static class Outcomes
{
    /// <summary>The request succeeded.</summary>
    public const string Ok = "ok";

    /// <summary>The request was refused, whatever status its reply has on the wire.</summary>
    public const string Rejected = "rejected";

    /// <summary>A handler threw, a save failed, or the room could not be reached.</summary>
    public const string Error = "error";

    /// <summary>The outcome that a reply stands for.</summary>
    /// <param name="reply">The room's reply.</param>
    /// <returns>
    /// <see cref="Ok"/> for status <c>Ok</c>; <see cref="Error"/> for status <c>Error</c> with the code
    /// <c>handler-error</c>, <c>not-committed</c> or <c>unavailable</c>; <see cref="Rejected"/> for the rest. The status
    /// decides first: the app chooses the code of a rejection, so a rejection is never an error, whatever its code.
    /// </returns>
    public static string Of(RoomReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (reply.Status == ReplyStatus.Ok)
        {
            return Ok;
        }

        return reply.Status == ReplyStatus.Error
            && reply.Code is Wire.Codes.HandlerError or Wire.Codes.NotCommitted or Wire.Codes.Unavailable ? Error : Rejected;
    }
}
