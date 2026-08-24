using System;

/// <summary>
/// Typed backup operation result with safe messaging separate from technical failures.
/// </summary>
public sealed class ServerBackupResult
{
    public ServerBackupResult(
        ServerBackupOutcome outcome,
        Exception technicalException = null,
        string warningMessage = null,
        string publishedSnapshotName = null,
        long publishedSnapshotBytes = 0,
        int publishedEntryCount = 0)
    {
        Outcome = outcome;
        TechnicalException = technicalException;
        WarningMessage = warningMessage;
        PublishedSnapshotName = publishedSnapshotName;
        PublishedSnapshotBytes = publishedSnapshotBytes;
        PublishedEntryCount = publishedEntryCount;
    }

    public ServerBackupOutcome Outcome { get; }

    /// <summary>
    /// Technical exception preserved for file logging; never expose directly to Discord.
    /// </summary>
    public Exception TechnicalException { get; }

    /// <summary>
    /// Non-fatal warning such as retention pruning failure after a successful publish.
    /// </summary>
    public string WarningMessage { get; }

    public string PublishedSnapshotName { get; }

    public long PublishedSnapshotBytes { get; }

    public int PublishedEntryCount { get; }

    /// <summary>
    /// True only when the snapshot was fully validated and atomically published.
    /// </summary>
    public bool IsSuccess => Outcome == ServerBackupOutcome.Succeeded;

    public static ServerBackupResult Success(
        string publishedSnapshotName,
        long publishedSnapshotBytes,
        int publishedEntryCount,
        string warningMessage = null)
    {
        return new ServerBackupResult(
            ServerBackupOutcome.Succeeded,
            warningMessage: warningMessage,
            publishedSnapshotName: publishedSnapshotName,
            publishedSnapshotBytes: publishedSnapshotBytes,
            publishedEntryCount: publishedEntryCount);
    }
}
