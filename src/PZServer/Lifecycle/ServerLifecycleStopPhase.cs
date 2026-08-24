/// <summary>
/// Describes how the previous instance was stopped during a restart attempt.
/// </summary>
public enum ServerLifecycleStopPhase
{
    None,
    Graceful,
    ForceKill
}
