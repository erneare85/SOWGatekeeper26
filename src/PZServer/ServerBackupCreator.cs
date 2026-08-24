using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Production entry point for coordinated server backup operations.
/// </summary>
public static class ServerBackupCreator
{
    /// <summary>
    /// Shared production coordinator used by Discord commands and lifecycle coordination.
    /// </summary>
    public static ServerBackupCoordinator Coordinator { get; } = new ServerBackupCoordinator();

    /// <summary>
    /// Shared production lifecycle gate for backup, restore and start coordination.
    /// </summary>
    public static ServerBackupLifecycleGate LifecycleGate { get; } = ServerBackupLifecycleGate.Production;

    /// <summary>
    /// True while a backup lease is active from admission until finally released.
    /// </summary>
    public static bool IsRunning => Coordinator.IsRunning;

    /// <summary>
    /// True while a restore lease is active from admission until finally released.
    /// </summary>
    public static bool IsRestoreRunning => LifecycleGate.IsRestoreRunning;

    /// <summary>
    /// True while either backup or restore holds an exclusive lease.
    /// </summary>
    public static bool IsExclusiveOperationRunning => LifecycleGate.IsExclusiveOperationRunning;

    /// <summary>
    /// Executes one coordinated backup snapshot operation.
    /// </summary>
    public static Task<ServerBackupResult> CreateSnapshotAsync(
        CancellationToken cancellationToken = default,
        System.Func<Task> onAdmittedAsync = null)
    {
        return Coordinator.CreateSnapshotAsync(cancellationToken, onAdmittedAsync);
    }
}
