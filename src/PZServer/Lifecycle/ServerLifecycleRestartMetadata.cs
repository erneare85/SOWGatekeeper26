/// <summary>
/// Typed restart context preserved even when the replacement instance is not confirmed.
/// </summary>
public sealed class ServerLifecycleRestartMetadata
{
    public ServerLifecycleRestartMetadata(
        ServerLifecycleStopPhase previousStopPhase,
        bool previousInstanceTerminated,
        bool replacementAttempted)
    {
        PreviousStopPhase = previousStopPhase;
        PreviousInstanceTerminated = previousInstanceTerminated;
        ReplacementAttempted = replacementAttempted;
    }

    /// <summary>How the previous instance was stopped before any replacement attempt.</summary>
    public ServerLifecycleStopPhase PreviousStopPhase { get; }

    /// <summary>True when the captured previous instance is no longer running.</summary>
    public bool PreviousInstanceTerminated { get; }

    /// <summary>True when a replacement start was attempted after the previous stop.</summary>
    public bool ReplacementAttempted { get; }

    /// <summary>
    /// Creates metadata for a completed restart after the previous instance exited.
    /// </summary>
    public static ServerLifecycleRestartMetadata ForCompletedRestart(ServerLifecycleStopPhase previousStopPhase)
    {
        return new ServerLifecycleRestartMetadata(previousStopPhase, true, true);
    }

    /// <summary>
    /// Creates metadata when replacement fails after the previous instance was terminated.
    /// </summary>
    public static ServerLifecycleRestartMetadata ForFailedReplacement(ServerLifecycleStopPhase previousStopPhase)
    {
        return new ServerLifecycleRestartMetadata(previousStopPhase, true, true);
    }
}
