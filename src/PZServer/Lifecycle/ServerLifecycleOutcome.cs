/// <summary>
/// Typed outcomes for start/save/stop/restart lifecycle operations.
/// </summary>
public enum ServerLifecycleOutcome
{
    Succeeded,
    AlreadyStarted,
    AlreadyStopped,
    BlockedByBackup,
    StdinCommandFailed,
    StopTimeout,
    ForceKillSucceeded,
    ForceKillFailed,
    StartFailed,
    ProcessExitedDuringConfirmation,
    OperationCancelled,
    RestartSucceededAfterForceKill,
    UnexpectedFailure
}
