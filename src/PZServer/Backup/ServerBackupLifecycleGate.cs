using System;
using System.Threading;

/// <summary>
/// Coordinates mutual exclusion between backup capture, restore and server lifecycle start.
/// </summary>
public sealed class ServerBackupLifecycleGate
{
    private readonly object sync = new object();
    private int backupLeaseCount;
    private int restoreLeaseCount;
    private int startAdmissionDepth;

    /// <summary>
    /// Production gate shared by lifecycle, backup and restore entry points.
    /// </summary>
    public static ServerBackupLifecycleGate Production { get; } = new ServerBackupLifecycleGate();

    /// <summary>
    /// True while a backup lease is active from admission until finally released.
    /// </summary>
    public bool IsBackupRunning => Volatile.Read(ref backupLeaseCount) > 0;

    /// <summary>
    /// True while a restore lease is active from admission until finally released.
    /// </summary>
    public bool IsRestoreRunning => Volatile.Read(ref restoreLeaseCount) > 0;

    /// <summary>
    /// True while any exclusive backup or restore operation holds a lease.
    /// </summary>
    public bool IsExclusiveOperationRunning => IsBackupRunning || IsRestoreRunning;

    /// <summary>
    /// Attempts to admit one backup operation under the shared coordination boundary.
    /// </summary>
    public ServerBackupGateAdmission TryEnterBackup(Func<bool> isServerRunning)
    {
        if (isServerRunning == null)
            throw new ArgumentNullException(nameof(isServerRunning));

        lock (sync)
        {
            if (backupLeaseCount > 0 || restoreLeaseCount > 0)
                return ServerBackupGateAdmission.AlreadyRunning;

            if (startAdmissionDepth > 0 || isServerRunning())
                return ServerBackupGateAdmission.ServerRunning;

            backupLeaseCount = 1;
            return ServerBackupGateAdmission.Admitted;
        }
    }

    /// <summary>
    /// Attempts to admit one restore operation under the shared coordination boundary.
    /// </summary>
    public ServerBackupGateAdmission TryEnterRestore(Func<bool> isServerRunning)
    {
        if (isServerRunning == null)
            throw new ArgumentNullException(nameof(isServerRunning));

        lock (sync)
        {
            if (backupLeaseCount > 0)
                return ServerBackupGateAdmission.BackupRunning;

            if (restoreLeaseCount > 0)
                return ServerBackupGateAdmission.AlreadyRunning;

            if (startAdmissionDepth > 0 || isServerRunning())
                return ServerBackupGateAdmission.ServerRunning;

            restoreLeaseCount = 1;
            return ServerBackupGateAdmission.Admitted;
        }
    }

    /// <summary>
    /// Releases the backup lease acquired by <see cref="TryEnterBackup"/>.
    /// </summary>
    public void ExitBackup()
    {
        lock (sync)
        {
            if (backupLeaseCount > 0)
                backupLeaseCount = 0;
        }
    }

    /// <summary>
    /// Releases the restore lease acquired by <see cref="TryEnterRestore"/>.
    /// </summary>
    public void ExitRestore()
    {
        lock (sync)
        {
            if (restoreLeaseCount > 0)
                restoreLeaseCount = 0;
        }
    }

    /// <summary>
    /// Marks that lifecycle start admission is in progress and blocks backup or restore admission.
    /// </summary>
    public IDisposable EnterStartAdmission()
    {
        lock (sync)
        {
            startAdmissionDepth++;
        }

        return new StartAdmissionScope(this);
    }

    private void ExitStartAdmission()
    {
        lock (sync)
        {
            if (startAdmissionDepth > 0)
                startAdmissionDepth--;
        }
    }

    private sealed class StartAdmissionScope : IDisposable
    {
        private ServerBackupLifecycleGate gate;
        private int disposed;

        public StartAdmissionScope(ServerBackupLifecycleGate gate)
        {
            this.gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            gate.ExitStartAdmission();
            gate = null;
        }
    }
}

/// <summary>
/// Admission decision for an exclusive backup or restore attempt.
/// </summary>
public enum ServerBackupGateAdmission
{
    Admitted,
    AlreadyRunning,
    BackupRunning,
    ServerRunning
}
