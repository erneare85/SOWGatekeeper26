using System;
using System.IO;

/// <summary>
/// Validates and atomically publishes temporary snapshot archives on the same volume.
/// </summary>
public sealed class ServerSnapshotPublisher
{
    private readonly ServerSnapshotValidator validator;
    private readonly IServerSnapshotFileSystem fileSystem;

    /// <summary>
    /// Optional test hook invoked before atomic rename publication.
    /// </summary>
    internal static Action<string, string> TestBeforePublish;

    /// <summary>
    /// Creates a publisher with production filesystem defaults.
    /// </summary>
    public ServerSnapshotPublisher()
        : this(SystemServerSnapshotFileSystem.Production)
    {
    }

    /// <summary>
    /// Creates a publisher with an injectable filesystem collaborator.
    /// </summary>
    public ServerSnapshotPublisher(IServerSnapshotFileSystem fileSystem)
    {
        this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        validator = new ServerSnapshotValidator();
    }

    /// <summary>
    /// Validates the temporary archive, then publishes it with an atomic move/rename.
    /// </summary>
    public ServerSnapshotPublishResult Publish(
        string temporaryArchivePath,
        ServerBackupValidatedDirectory backupDirectory,
        string timestampToken)
    {
        if (backupDirectory == null)
            throw new ArgumentNullException(nameof(backupDirectory));

        try
        {
            fileSystem.EnsureBackupDirectoryLeafAccessible(backupDirectory.FullPath);
        }
        catch (Exception ex)
        {
            return new ServerSnapshotPublishResult(
                ServerSnapshotPublishOutcome.ValidationFailed,
                technicalException: ex);
        }

        string publishedPath = ServerSnapshotNaming.ResolveUniquePublishedPath(backupDirectory.FullPath, timestampToken);
        if (!ServerSnapshotNaming.TryParsePublishedFileName(Path.GetFileName(publishedPath), out ServerSnapshotIdentity publishedIdentity))
        {
            return new ServerSnapshotPublishResult(
                ServerSnapshotPublishOutcome.ValidationFailed,
                technicalException: new InvalidOperationException("Published snapshot identity could not be resolved."));
        }

        ServerSnapshotValidationResult validationResult = validator.ValidateArchive(
            temporaryArchivePath,
            publishedIdentity);
        if (!validationResult.IsSuccess)
        {
            return new ServerSnapshotPublishResult(
                ServerSnapshotPublishOutcome.ValidationFailed,
                validationResult: validationResult,
                technicalException: validationResult.TechnicalException);
        }

        TestBeforePublish?.Invoke(temporaryArchivePath, publishedPath);

        try
        {
            File.Move(temporaryArchivePath, publishedPath);
        }
        catch (Exception ex)
        {
            return new ServerSnapshotPublishResult(
                ServerSnapshotPublishOutcome.MoveFailed,
                validationResult: validationResult,
                technicalException: ex);
        }

        ServerSnapshotValidationResult postValidation = validator.ValidateArchive(
            publishedPath,
            publishedIdentity);
        if (!postValidation.IsSuccess)
        {
            string cleanupWarning = TryDeletePublishedOnValidationFailure(publishedPath);
            return new ServerSnapshotPublishResult(
                ServerSnapshotPublishOutcome.PostPublishValidationFailed,
                validationResult: postValidation,
                technicalException: postValidation.TechnicalException,
                cleanupWarning: cleanupWarning);
        }

        return new ServerSnapshotPublishResult(
            ServerSnapshotPublishOutcome.Succeeded,
            publishedPath,
            postValidation.Manifest,
            postValidation);
    }

    /// <summary>
    /// Backward-compatible publish wrapper retained for existing call sites.
    /// </summary>
    public bool TryPublish(
        string temporaryArchivePath,
        ServerBackupValidatedDirectory backupDirectory,
        string timestampToken,
        out string publishedPath,
        out ServerSnapshotManifest manifest,
        out string error)
    {
        ServerSnapshotPublishResult result = Publish(temporaryArchivePath, backupDirectory, timestampToken);
        publishedPath = result.PublishedPath;
        manifest = result.Manifest;
        error = result.IsSuccess ? null : DescribeFailure(result);
        return result.IsSuccess;
    }

    private static string DescribeFailure(ServerSnapshotPublishResult result)
    {
        if (result.ValidationResult != null && !string.IsNullOrWhiteSpace(result.ValidationResult.SafeMessage))
            return result.ValidationResult.SafeMessage;

        if (result.Outcome == ServerSnapshotPublishOutcome.MoveFailed)
            return "Atomic publish failed.";

        return "Snapshot publish failed.";
    }

    private static string TryDeletePublishedOnValidationFailure(string publishedPath)
    {
        if (string.IsNullOrWhiteSpace(publishedPath) || !File.Exists(publishedPath))
            return null;

        try
        {
            File.Delete(publishedPath);
            return null;
        }
        catch (Exception ex)
        {
            return "Cleanup warning after publish validation failure: " + ex.GetType().Name;
        }
    }
}
