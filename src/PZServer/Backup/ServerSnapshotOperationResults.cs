using System;

/// <summary>
/// Typed validation outcomes for snapshot archives and manifests.
/// </summary>
public enum ServerSnapshotValidationOutcome
{
    Succeeded,
    ArchiveMissing,
    ArchiveUnreadable,
    ManifestMissing,
    ManifestMalformed,
    ManifestLimitsExceeded,
    ManifestIdentityMismatch,
    UnsafePath,
    ReservedName,
    LogicalRootInvalid,
    UndeclaredEntry,
    MissingEntry,
    DuplicateEntry,
    SizeMismatch,
    ChecksumMismatch,
    TotalsMismatch,
    ZipBombDetected
}

/// <summary>
/// Result of validating a snapshot archive.
/// </summary>
public sealed class ServerSnapshotValidationResult
{
    public ServerSnapshotValidationResult(
        ServerSnapshotValidationOutcome outcome,
        ServerSnapshotManifest manifest = null,
        Exception technicalException = null,
        string safeMessage = null)
    {
        Outcome = outcome;
        Manifest = manifest;
        TechnicalException = technicalException;
        SafeMessage = safeMessage;
    }

    public ServerSnapshotValidationOutcome Outcome { get; }

    public ServerSnapshotManifest Manifest { get; }

    public Exception TechnicalException { get; }

    public string SafeMessage { get; }

    public bool IsSuccess => Outcome == ServerSnapshotValidationOutcome.Succeeded;

    public static ServerSnapshotValidationResult Success(ServerSnapshotManifest manifest)
    {
        return new ServerSnapshotValidationResult(ServerSnapshotValidationOutcome.Succeeded, manifest);
    }
}

/// <summary>
/// Typed publish outcomes for snapshot archives.
/// </summary>
public enum ServerSnapshotPublishOutcome
{
    Succeeded,
    ValidationFailed,
    MoveFailed,
    PostPublishValidationFailed
}

/// <summary>
/// Result of publishing a validated temporary snapshot archive.
/// </summary>
public sealed class ServerSnapshotPublishResult
{
    public ServerSnapshotPublishResult(
        ServerSnapshotPublishOutcome outcome,
        string publishedPath = null,
        ServerSnapshotManifest manifest = null,
        ServerSnapshotValidationResult validationResult = null,
        Exception technicalException = null,
        string cleanupWarning = null)
    {
        Outcome = outcome;
        PublishedPath = publishedPath;
        Manifest = manifest;
        ValidationResult = validationResult;
        TechnicalException = technicalException;
        CleanupWarning = cleanupWarning;
    }

    public ServerSnapshotPublishOutcome Outcome { get; }

    public string PublishedPath { get; }

    public ServerSnapshotManifest Manifest { get; }

    public ServerSnapshotValidationResult ValidationResult { get; }

    public Exception TechnicalException { get; }

    public string CleanupWarning { get; }

    public bool IsSuccess => Outcome == ServerSnapshotPublishOutcome.Succeeded;
}

/// <summary>
/// Phase-specific restore failures surfaced to callers without string matching.
/// </summary>
public sealed class ServerSnapshotRestoreException : Exception
{
    public ServerSnapshotRestoreException(
        ServerSnapshotRestoreOutcome outcome,
        string message,
        Exception innerException = null,
        string recoveryLogicalRoot = null)
        : base(message, innerException)
    {
        Outcome = outcome;
        RecoveryLogicalRoot = recoveryLogicalRoot;
    }

    public ServerSnapshotRestoreOutcome Outcome { get; }

    /// <summary>
    /// Logical root identifier safe for operator messaging when rollback is incomplete.
    /// </summary>
    public string RecoveryLogicalRoot { get; }
}
