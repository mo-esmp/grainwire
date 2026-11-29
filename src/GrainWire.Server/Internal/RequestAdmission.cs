namespace GrainWire.Server.Internal;

/// <summary>What became of a request a connection published.</summary>
internal enum RequestAdmission
{
    /// <summary>Accepted, and nothing was running for the connection: the caller starts the drain.</summary>
    Started,

    /// <summary>Accepted behind the requests a running drain still has to handle.</summary>
    Queued,

    /// <summary>Not accepted: as many requests as the limit allows already wait.</summary>
    Full,

    /// <summary>Not accepted: the connection has ended.</summary>
    Closed,
}
