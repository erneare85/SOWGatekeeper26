using System;

/// <summary>
/// Stable outcomes for PZ stdin command writes.
/// </summary>
public enum PzServerCommandOutcome
{
    Succeeded,
    ServerNotRunning,
    InvalidInput,
    WriteFailed,
    UnexpectedFailure
}

/// <summary>
/// Typed result of a serialized PZ server command write.
/// </summary>
public sealed class PzServerCommandResult
{
    public PzServerCommandResult(PzServerCommandOutcome outcome, Exception technicalException = null)
    {
        Outcome = outcome;
        TechnicalException = technicalException;
    }

    public PzServerCommandOutcome Outcome { get; }

    public Exception TechnicalException { get; }

    public bool IsSuccess => Outcome == PzServerCommandOutcome.Succeeded;
}
