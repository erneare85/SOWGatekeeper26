using System;

/// <summary>
/// Outcome of waiting for the Discord Ready event during startup.
/// </summary>
public enum DiscordReadyWaitOutcome
{
    Ready,
    TimedOut,
    Cancelled,
    TechnicalFailure
}

/// <summary>
/// Typed result of waiting for Discord Ready.
/// </summary>
public sealed class DiscordReadyWaitResult
{
    public DiscordReadyWaitResult(DiscordReadyWaitOutcome outcome, Exception technicalException = null)
    {
        Outcome = outcome;
        TechnicalException = technicalException;
    }

    public DiscordReadyWaitOutcome Outcome { get; }

    public Exception TechnicalException { get; }
}
