using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Applies retention to published snapshot files without touching legacy ZIPs or decoys.
/// </summary>
public sealed class ServerSnapshotRetention
{
    private readonly ServerSnapshotValidator validator;
    private readonly IServerSnapshotFileSystem fileSystem;

    /// <summary>
    /// Optional test hook invoked before deleting each retained snapshot candidate.
    /// </summary>
    internal static Action<string> TestBeforeDelete;

    /// <summary>
    /// Creates retention with production filesystem defaults.
    /// </summary>
    public ServerSnapshotRetention()
        : this(SystemServerSnapshotFileSystem.Production)
    {
    }

    /// <summary>
    /// Creates retention with an injectable filesystem collaborator.
    /// </summary>
    public ServerSnapshotRetention(IServerSnapshotFileSystem fileSystem)
    {
        this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        validator = new ServerSnapshotValidator();
    }

    /// <summary>
    /// Prunes older published snapshots after a successful publish.
    /// </summary>
    public bool TryApplyRetention(ServerBackupValidatedDirectory backupDirectory, int retentionCount, out string warning)
    {
        warning = null;
        if (backupDirectory == null)
            throw new ArgumentNullException(nameof(backupDirectory));

        try
        {
            fileSystem.EnsureBackupDirectoryLeafAccessible(backupDirectory.FullPath);
        }
        catch (Exception ex)
        {
            warning = "Retention pruning failed: " + ex.GetType().Name;
            return false;
        }

        if (retentionCount < ServerBackupSettings.MinRetentionCount)
        {
            warning = "Retention count is below the supported minimum.";
            return false;
        }

        List<ServerSnapshotRetentionCandidate> validSnapshots = new List<ServerSnapshotRetentionCandidate>();
        foreach (ServerSnapshotRetentionCandidate candidate in ServerSnapshotNaming.ListRetentionCandidates(backupDirectory.FullPath))
        {
            ServerSnapshotValidationResult validationResult = validator.ValidateArchive(
                candidate.FilePath,
                candidate.Identity);
            if (validationResult.IsSuccess)
                validSnapshots.Add(candidate);
        }

        if (validSnapshots.Count <= retentionCount)
            return true;

        for (int index = retentionCount; index < validSnapshots.Count; index++)
        {
            string deleteCandidate = validSnapshots[index].FilePath;
            try
            {
                TestBeforeDelete?.Invoke(deleteCandidate);
                File.Delete(deleteCandidate);
            }
            catch (Exception ex)
            {
                warning = "Retention pruning failed: " + ex.GetType().Name;
                return false;
            }
        }

        return true;
    }
}
