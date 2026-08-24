/// <summary>
/// Persistible timeouts and stop escalation settings for the PZ server lifecycle.
/// </summary>
public class ServerLifecycleSettings
{
    public const int DefaultGracefulStopTimeoutSeconds = 120;
    public const int DefaultStartConfirmationSeconds = 15;
    public const int MinGracefulStopTimeoutSeconds = 1;
    public const int MaxGracefulStopTimeoutSeconds = 3600;
    public const int MinStartConfirmationSeconds = 1;
    public const int MaxStartConfirmationSeconds = 300;

    /// <summary>Seconds to wait for graceful exit after sending quit.</summary>
    public int GracefulStopTimeoutSeconds = DefaultGracefulStopTimeoutSeconds;

    /// <summary>Seconds the new process must remain alive after start to count as confirmed.</summary>
    public int StartConfirmationSeconds = DefaultStartConfirmationSeconds;

    /// <summary>When true, stop timeouts escalate to force-kill of the captured instance.</summary>
    public bool EnableForceKillOnStopTimeout = false;

    /// <summary>
    /// Normalizes invalid persisted values to safe defaults without allowing infinite waits.
    /// </summary>
    public void Normalize()
    {
        if (GracefulStopTimeoutSeconds < MinGracefulStopTimeoutSeconds
            || GracefulStopTimeoutSeconds > MaxGracefulStopTimeoutSeconds)
        {
            GracefulStopTimeoutSeconds = DefaultGracefulStopTimeoutSeconds;
        }

        if (StartConfirmationSeconds < MinStartConfirmationSeconds
            || StartConfirmationSeconds > MaxStartConfirmationSeconds)
        {
            StartConfirmationSeconds = DefaultStartConfirmationSeconds;
        }
    }
}
