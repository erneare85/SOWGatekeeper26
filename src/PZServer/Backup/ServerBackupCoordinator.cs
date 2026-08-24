using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Coordinates exclusive server backup capture with atomic snapshot publication.
/// </summary>
public sealed class ServerBackupCoordinator
{
    private readonly ServerBackupLifecycleGate lifecycleGate;
    private readonly Func<bool> isServerRunning;
    private readonly Func<ServerBackupSettings> settingsProvider;
    private readonly Func<IReadOnlyDictionary<string, string>> sourceRootsProvider;
    private readonly ServerSnapshotCreator snapshotCreator;
    private readonly ServerSnapshotPublisher snapshotPublisher;
    private readonly ServerSnapshotRetention snapshotRetention;

    /// <summary>
    /// Optional test hook invoked immediately after backup admission succeeds.
    /// </summary>
    internal static Action TestAfterAdmission;

    /// <summary>
    /// Optional test hook that overrides temporary archive cleanup behavior.
    /// </summary>
    internal static Func<string, string> TestTryDeleteTemporaryArchive;

    /// <summary>
    /// Optional test hook invoked after the backup directory leaf is created and before post-create validation.
    /// </summary>
    internal static Action TestAfterBackupDirectoryCreated;

    private readonly IServerSnapshotFileSystem fileSystem;
    /// <summary>
    /// Creates the production coordinator wired to validated bot settings and server paths.
    /// </summary>
    public ServerBackupCoordinator()
        : this(
            ServerBackupLifecycleGate.Production,
            () => ServerUtility.IsServerRunning(),
            () => Application.BotSettings?.ServerBackupSettings ?? new ServerBackupSettings(),
            ServerSnapshotLogicalRoots.CreateProductionSourceMap,
            fileSystem: SystemServerSnapshotFileSystem.Production)
    {
    }

    /// <summary>
    /// Creates a coordinator with injectable collaborators for tests.
    /// </summary>
    public ServerBackupCoordinator(
        ServerBackupLifecycleGate lifecycleGate,
        Func<bool> isServerRunning,
        Func<ServerBackupSettings> settingsProvider,
        Func<IReadOnlyDictionary<string, string>> sourceRootsProvider,
        ServerSnapshotCreator snapshotCreator = null,
        ServerSnapshotPublisher snapshotPublisher = null,
        ServerSnapshotRetention snapshotRetention = null,
        IServerSnapshotFileSystem fileSystem = null)
    {
        this.lifecycleGate = lifecycleGate ?? throw new ArgumentNullException(nameof(lifecycleGate));
        this.isServerRunning = isServerRunning ?? throw new ArgumentNullException(nameof(isServerRunning));
        this.settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
        this.sourceRootsProvider = sourceRootsProvider ?? throw new ArgumentNullException(nameof(sourceRootsProvider));
        this.fileSystem = fileSystem ?? SystemServerSnapshotFileSystem.Production;
        this.snapshotCreator = snapshotCreator ?? new ServerSnapshotCreator(this.fileSystem);
        this.snapshotPublisher = snapshotPublisher ?? new ServerSnapshotPublisher(this.fileSystem);
        this.snapshotRetention = snapshotRetention ?? new ServerSnapshotRetention(this.fileSystem);
    }

    /// <summary>
    /// True while a backup lease is active from admission until finally released.
    /// </summary>
    public bool IsRunning => lifecycleGate.IsBackupRunning;

    /// <summary>
    /// Executes one backup operation with exclusive admission and atomic publication.
    /// </summary>
    public async Task<ServerBackupResult> CreateSnapshotAsync(
        CancellationToken cancellationToken = default,
        Func<Task> onAdmittedAsync = null)
    {
        bool backupLeaseHeld = false;
        string temporaryArchivePath = null;
        List<string> cleanupWarnings = new List<string>();
        ServerBackupResult result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            ServerBackupSettings settings;
            try
            {
                settings = settingsProvider();
            }
            catch (Exception ex)
            {
                return new ServerBackupResult(ServerBackupOutcome.InvalidConfiguration, ex);
            }

            if (!ServerBackupOperationSettings.TryCreate(settings, fileSystem, out ServerBackupOperationSettings operationSettings, out Exception configurationError))
            {
                return configurationError == null
                    ? new ServerBackupResult(ServerBackupOutcome.InvalidConfiguration)
                    : new ServerBackupResult(ServerBackupOutcome.InvalidConfiguration, configurationError);
            }

            ServerBackupGateAdmission admission = lifecycleGate.TryEnterBackup(isServerRunning);
            if (admission == ServerBackupGateAdmission.AlreadyRunning)
                return new ServerBackupResult(ServerBackupOutcome.AlreadyRunning);
            if (admission == ServerBackupGateAdmission.ServerRunning)
                return new ServerBackupResult(ServerBackupOutcome.ServerRunning);

            backupLeaseHeld = true;
            TestAfterAdmission?.Invoke();

            string backupDirectory = operationSettings.BackupDirectory.FullPath;
            {
                IReadOnlyDictionary<string, string> sourceRoots = sourceRootsProvider();
                ValidateRequiredSources(sourceRoots);

                if (onAdmittedAsync != null)
                    await onAdmittedAsync();

                await Task.Yield();

                Directory.CreateDirectory(backupDirectory);
                TestAfterBackupDirectoryCreated?.Invoke();
                fileSystem.EnsureBackupDirectoryLeafAccessible(backupDirectory);

                    DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
                    string timestampToken = ServerSnapshotNaming.CreateTimestampToken(timestampUtc);
                    string publishedPathCandidate = ServerSnapshotNaming.ResolveUniquePublishedPath(backupDirectory, timestampToken);
                    ServerSnapshotNaming.TryParsePublishedFileName(
                        Path.GetFileName(publishedPathCandidate),
                        out ServerSnapshotIdentity publishedIdentity);
                    string snapshotId = publishedIdentity.SnapshotId;
                    temporaryArchivePath = publishedPathCandidate + ServerSnapshotNaming.IncompleteSuffix;

                    ServerSnapshotManifest manifest = snapshotCreator.CreateTemporarySnapshot(
                        sourceRoots,
                        temporaryArchivePath,
                        snapshotId,
                        timestampUtc,
                        cancellationToken);

                    ServerSnapshotPublishResult publishResult = snapshotPublisher.Publish(
                        temporaryArchivePath,
                        operationSettings.BackupDirectory,
                        timestampToken);
                    if (!publishResult.IsSuccess)
                    {
                        temporaryArchivePath = File.Exists(temporaryArchivePath) ? temporaryArchivePath : null;
                        AddCleanupWarning(cleanupWarnings, publishResult.CleanupWarning);
                        result = MapPublishFailure(publishResult, cleanupWarnings);
                    }
                    else
                    {
                        temporaryArchivePath = null;
                        string publishedName = Path.GetFileName(publishResult.PublishedPath);
                        string warning = null;

                        if (!snapshotRetention.TryApplyRetention(operationSettings.BackupDirectory, operationSettings.RetentionCount, out string retentionWarning))
                            warning = retentionWarning;

                        result = ServerBackupResult.Success(
                            publishedName,
                            new FileInfo(publishResult.PublishedPath).Length,
                            manifest.TotalEntries,
                            warning);
                    }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new ServerBackupResult(ServerBackupOutcome.Cancelled);
        }
        catch (DirectoryNotFoundException ex)
        {
            result = new ServerBackupResult(ServerBackupOutcome.SourceMissing, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            result = new ServerBackupResult(ServerBackupOutcome.SourceMissing, ex);
        }
        catch (IOException ex)
        {
            result = new ServerBackupResult(ServerBackupOutcome.CreationFailed, ex);
        }
        catch (Exception ex)
        {
            result = new ServerBackupResult(ServerBackupOutcome.UnexpectedFailure, ex);
        }
        finally
        {
            AddCleanupWarning(cleanupWarnings, TryDeleteTemporaryArchive(temporaryArchivePath));

            if (backupLeaseHeld)
                lifecycleGate.ExitBackup();
        }

        return AttachCleanupWarnings(result, cleanupWarnings);
    }

    private static ServerBackupResult AttachCleanupWarnings(
        ServerBackupResult result,
        List<string> cleanupWarnings)
    {
        if (result == null)
            return null;

        string warning = CombineWarnings(cleanupWarnings, result.WarningMessage);
        if (string.Equals(warning, result.WarningMessage, StringComparison.Ordinal))
            return result;

        return new ServerBackupResult(
            result.Outcome,
            result.TechnicalException,
            warning,
            result.PublishedSnapshotName,
            result.PublishedSnapshotBytes,
            result.PublishedEntryCount);
    }

    private static void ValidateRequiredSources(IReadOnlyDictionary<string, string> sourceRoots)
    {
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            if (!sourceRoots.TryGetValue(logicalRoot, out string sourcePath)
                || string.IsNullOrWhiteSpace(sourcePath)
                || !Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException("Required backup source root is missing: " + logicalRoot);
            }
        }
    }

    private static ServerBackupResult MapPublishFailure(
        ServerSnapshotPublishResult publishResult,
        List<string> cleanupWarnings)
    {
        string warning = CombineWarnings(cleanupWarnings, null);
        switch (publishResult.Outcome)
        {
            case ServerSnapshotPublishOutcome.ValidationFailed:
            case ServerSnapshotPublishOutcome.PostPublishValidationFailed:
                return new ServerBackupResult(
                    ServerBackupOutcome.ValidationFailed,
                    publishResult.TechnicalException,
                    warningMessage: warning);
            case ServerSnapshotPublishOutcome.MoveFailed:
                return new ServerBackupResult(
                    ServerBackupOutcome.PublishFailed,
                    publishResult.TechnicalException,
                    warningMessage: warning);
            default:
                return new ServerBackupResult(
                    ServerBackupOutcome.PublishFailed,
                    publishResult.TechnicalException,
                    warningMessage: warning);
        }
    }

    private static string TryDeleteTemporaryArchive(string temporaryArchivePath)
    {
        if (TestTryDeleteTemporaryArchive != null)
            return TestTryDeleteTemporaryArchive(temporaryArchivePath);

        if (string.IsNullOrWhiteSpace(temporaryArchivePath) || !File.Exists(temporaryArchivePath))
            return null;

        try
        {
            File.Delete(temporaryArchivePath);
            return null;
        }
        catch (Exception ex)
        {
            return "Temporary cleanup warning: " + ex.GetType().Name;
        }
    }

    private static void AddCleanupWarning(List<string> cleanupWarnings, string warning)
    {
        if (!string.IsNullOrWhiteSpace(warning))
            cleanupWarnings.Add(warning);
    }

    private static string CombineWarnings(List<string> cleanupWarnings, string warning)
    {
        List<string> combined = new List<string>();
        if (!string.IsNullOrWhiteSpace(warning))
            combined.Add(warning);

        foreach (string cleanupWarning in cleanupWarnings)
        {
            if (string.IsNullOrWhiteSpace(cleanupWarning))
                continue;

            bool alreadyPresent = false;
            foreach (string existing in combined)
            {
                if (string.Equals(existing, cleanupWarning, StringComparison.Ordinal))
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (!alreadyPresent)
                combined.Add(cleanupWarning);
        }

        return combined.Count > 0 ? string.Join("; ", combined) : null;
    }

    /// <summary>
    /// Exposes warning merge behavior for deterministic regression tests.
    /// </summary>
    internal static string CombineWarningsForTests(List<string> cleanupWarnings, string warning)
    {
        return CombineWarnings(cleanupWarnings, warning);
    }
}
