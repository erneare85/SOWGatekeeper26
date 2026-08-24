/// <summary>
/// Stable outcomes for coordinated server backup operations.
/// </summary>
public enum ServerBackupOutcome
{
    Succeeded,
    AlreadyRunning,
    ServerRunning,
    Cancelled,
    SourceMissing,
    CreationFailed,
    ValidationFailed,
    PublishFailed,
    UnexpectedFailure,
    InvalidConfiguration
}
