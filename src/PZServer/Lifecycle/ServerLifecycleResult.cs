using System;

/// <summary>
/// Result of a server lifecycle operation with a safe technical exception for logging.
/// </summary>
public sealed class ServerLifecycleResult
{
    public ServerLifecycleResult(
        ServerLifecycleOutcome outcome,
        Exception technicalException = null,
        ServerLifecycleRestartMetadata restartMetadata = null)
    {
        Outcome = outcome;
        TechnicalException = technicalException;
        RestartMetadata = restartMetadata;
    }

    public ServerLifecycleOutcome Outcome { get; }

    /// <summary>
    /// Technical exception preserved for file logging; never expose directly to Discord.
    /// </summary>
    public Exception TechnicalException { get; }

    /// <summary>
    /// Restart-specific metadata preserved even when replacement confirmation fails.
    /// </summary>
    public ServerLifecycleRestartMetadata RestartMetadata { get; }

    /// <summary>
    /// True when the requested lifecycle operation completed successfully.
    /// </summary>
    public bool IsSuccess => Outcome == ServerLifecycleOutcome.Succeeded
        || Outcome == ServerLifecycleOutcome.ForceKillSucceeded
        || Outcome == ServerLifecycleOutcome.RestartSucceededAfterForceKill;

    public static ServerLifecycleResult Success()
    {
        return new ServerLifecycleResult(ServerLifecycleOutcome.Succeeded);
    }

    /// <summary>
    /// Creates a restart result when the replacement instance was confirmed after a forced stop.
    /// </summary>
    public static ServerLifecycleResult RestartAfterForceKill()
    {
        return new ServerLifecycleResult(
            ServerLifecycleOutcome.RestartSucceededAfterForceKill,
            restartMetadata: ServerLifecycleRestartMetadata.ForCompletedRestart(ServerLifecycleStopPhase.ForceKill));
    }

    /// <summary>
    /// Creates a restart result when replacement fails after the previous instance was stopped.
    /// </summary>
    public static ServerLifecycleResult FailedReplacementAfterStop(
        ServerLifecycleOutcome replacementOutcome,
        ServerLifecycleStopPhase previousStopPhase,
        Exception technicalException = null)
    {
        return new ServerLifecycleResult(
            replacementOutcome,
            technicalException,
            ServerLifecycleRestartMetadata.ForFailedReplacement(previousStopPhase));
    }
}
