namespace GrainWire.Rules;

/// <summary>
/// The rules service failed: it could not be reached, answered with an error status, was slower than
/// <see cref="RulesOptions.Timeout"/>, had too many calls waiting already, or sent a decision that is not valid or is
/// over a limit. The room operation it was called for is undone, and nothing of the decision is applied.
/// </summary>
public sealed class RulesServiceException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    public RulesServiceException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with the failure that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The cause: the cancellation of a timeout, or the failure of the HTTP call.</param>
    public RulesServiceException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
