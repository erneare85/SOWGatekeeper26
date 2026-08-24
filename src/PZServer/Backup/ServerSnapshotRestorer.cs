using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

/// <summary>
/// Outcome for internal snapshot restore operations.
/// </summary>
public enum ServerSnapshotRestoreOutcome
{
    Succeeded,
    AlreadyRunning,
    ServerRunning,
    BackupRunning,
    ValidationFailed,
    ExtractionFailed,
    VerificationFailed,
    PublishFailed,
    RollbackIncomplete,
    Cancelled,
    UnexpectedFailure
}

/// <summary>
/// Result of a restore attempt with safe messaging separate from technical failures.
/// </summary>
public sealed class ServerSnapshotRestoreResult
{
    public ServerSnapshotRestoreResult(
        ServerSnapshotRestoreOutcome outcome,
        Exception primaryException = null,
        Exception rollbackException = null,
        ServerSnapshotRestoreOutcome? primaryOutcome = null,
        IReadOnlyList<string> recoveryLogicalRoots = null,
        IReadOnlyList<string> cleanupWarnings = null)
    {
        Outcome = outcome;
        PrimaryException = primaryException;
        RollbackException = rollbackException;
        PrimaryOutcome = primaryOutcome;
        RecoveryLogicalRoots = recoveryLogicalRoots ?? Array.Empty<string>();
        CleanupWarnings = cleanupWarnings ?? Array.Empty<string>();
    }

    public ServerSnapshotRestoreOutcome Outcome { get; }

    /// <summary>
    /// Original phase failure preserved even when rollback succeeds or fails later.
    /// </summary>
    public Exception PrimaryException { get; }

    /// <summary>
    /// Rollback failure preserved separately from the original phase failure.
    /// </summary>
    public Exception RollbackException { get; }

    /// <summary>
    /// Original outcome preserved when <see cref="Outcome"/> is <see cref="ServerSnapshotRestoreOutcome.RollbackIncomplete"/>.
    /// </summary>
    public ServerSnapshotRestoreOutcome? PrimaryOutcome { get; }

    /// <summary>
    /// Backward-compatible alias for the primary technical failure.
    /// </summary>
    public Exception TechnicalException => PrimaryException ?? RollbackException;

    /// <summary>
    /// Logical roots requiring operator intervention when rollback could not complete.
    /// </summary>
    public IReadOnlyList<string> RecoveryLogicalRoots { get; }

    /// <summary>
    /// Backward-compatible alias for the first recovery logical root.
    /// </summary>
    public string RecoveryLogicalRoot =>
        RecoveryLogicalRoots.Count > 0 ? RecoveryLogicalRoots[0] : null;

    public IReadOnlyList<string> CleanupWarnings { get; }

    public bool IsSuccess => Outcome == ServerSnapshotRestoreOutcome.Succeeded;
}

/// <summary>
/// Restores validated snapshots to target logical roots using staging, swaps and rollback.
/// </summary>
public sealed class ServerSnapshotRestorer
{
    private readonly ServerSnapshotValidator validator;
    private readonly IServerSnapshotFileSystem fileSystem;
    private readonly ServerBackupLifecycleGate lifecycleGate;

    /// <summary>
    /// Optional test hook invoked at controlled restore checkpoints.
    /// </summary>
    internal static Action<string> TestCheckpoint;

    /// <summary>
    /// Optional test hook that can force rollback move failure for a logical root.
    /// </summary>
    internal static Func<string, bool> TestRollbackMove;

    /// <summary>
    /// Optional test hook invoked immediately before restore extraction begins.
    /// </summary>
    internal static Action TestBeforeExtract;

    /// <summary>
    /// Optional test hook invoked immediately before restore verification begins.
    /// </summary>
    internal static Action TestBeforeVerify;

    /// <summary>
    /// Creates a restorer with production collaborators by default.
    /// </summary>
    public ServerSnapshotRestorer()
        : this(ServerBackupLifecycleGate.Production, SystemServerSnapshotFileSystem.Production, new ServerSnapshotValidator())
    {
    }

    /// <summary>
    /// Creates a restorer with injectable collaborators for tests.
    /// </summary>
    public ServerSnapshotRestorer(
        ServerBackupLifecycleGate lifecycleGate,
        IServerSnapshotFileSystem fileSystem,
        ServerSnapshotValidator validator = null)
    {
        this.lifecycleGate = lifecycleGate ?? throw new ArgumentNullException(nameof(lifecycleGate));
        this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        this.validator = validator ?? new ServerSnapshotValidator();
    }

    /// <summary>
    /// Validates and restores a snapshot into the provided target logical roots.
    /// </summary>
    public ServerSnapshotRestoreResult RestoreSnapshot(
        string archivePath,
        IReadOnlyDictionary<string, string> targetRoots,
        Func<bool> isServerRunning,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string> protectedPaths = null)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
            throw new ArgumentException("Archive path is required.", nameof(archivePath));
        if (targetRoots == null)
            throw new ArgumentNullException(nameof(targetRoots));
        if (isServerRunning == null)
            throw new ArgumentNullException(nameof(isServerRunning));

        bool restoreLeaseHeld = false;
        string stagingRoot = null;
        List<RootRollbackState> rollbackStates = new List<RootRollbackState>();
        List<string> cleanupWarnings = new List<string>();
        bool preserveRollbackArtifacts = false;
        ServerSnapshotRestoreOutcome primaryOutcome = ServerSnapshotRestoreOutcome.UnexpectedFailure;
        Exception primaryException = null;

        try
        {
            ServerBackupGateAdmission admission = lifecycleGate.TryEnterRestore(isServerRunning);
            if (admission == ServerBackupGateAdmission.AlreadyRunning)
                return new ServerSnapshotRestoreResult(ServerSnapshotRestoreOutcome.AlreadyRunning);
            if (admission == ServerBackupGateAdmission.BackupRunning)
                return new ServerSnapshotRestoreResult(ServerSnapshotRestoreOutcome.BackupRunning);
            if (admission == ServerBackupGateAdmission.ServerRunning)
                return new ServerSnapshotRestoreResult(ServerSnapshotRestoreOutcome.ServerRunning);

            restoreLeaseHeld = true;

            if (!ServerSnapshotNaming.TryParsePublishedFileName(Path.GetFileName(archivePath), out ServerSnapshotIdentity identity))
            {
                return new ServerSnapshotRestoreResult(ServerSnapshotRestoreOutcome.ValidationFailed);
            }

            ServerSnapshotValidationResult validationResult = validator.ValidateArchive(archivePath, identity);
            if (!validationResult.IsSuccess)
            {
                return new ServerSnapshotRestoreResult(
                    ServerSnapshotRestoreOutcome.ValidationFailed,
                    validationResult.TechnicalException);
            }

            ServerSnapshotManifest manifest = validationResult.Manifest;
            stagingRoot = fileSystem.ReserveUniquePath(Path.GetTempPath(), "sowgatekeeper-restore-staging-");
            Directory.CreateDirectory(stagingRoot);
            InvokeCheckpoint("staging-created");

            TestBeforeExtract?.Invoke();
            ExtractToStaging(archivePath, manifest, stagingRoot, cancellationToken);
            InvokeCheckpoint("staging-extracted");

            TestBeforeVerify?.Invoke();
            VerifyStagingContents(stagingRoot, manifest, cancellationToken);
            InvokeCheckpoint("staging-verified");

            fileSystem.ValidateRestoreTargetLayout(targetRoots, stagingRoot, protectedPaths);
            PrepareTargetRoots(targetRoots, rollbackStates, cancellationToken);
            InvokeCheckpoint("rollback-prepared");

            PublishStagingToTargets(stagingRoot, targetRoots, rollbackStates, cancellationToken);
            InvokeCheckpoint("published");

            CommitRollbackStates(rollbackStates, cleanupWarnings);
            rollbackStates.Clear();
            return new ServerSnapshotRestoreResult(ServerSnapshotRestoreOutcome.Succeeded, cleanupWarnings: cleanupWarnings);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            primaryOutcome = ServerSnapshotRestoreOutcome.Cancelled;
            primaryException = null;
            return CompleteFailure(
                primaryOutcome,
                primaryException,
                rollbackStates,
                cleanupWarnings,
                ref preserveRollbackArtifacts);
        }
        catch (ServerSnapshotRestoreException ex)
        {
            primaryOutcome = ex.Outcome;
            primaryException = ex.InnerException ?? ex;
            preserveRollbackArtifacts = ex.Outcome == ServerSnapshotRestoreOutcome.RollbackIncomplete;
            if (ex.Outcome == ServerSnapshotRestoreOutcome.RollbackIncomplete)
            {
                return new ServerSnapshotRestoreResult(
                    ServerSnapshotRestoreOutcome.RollbackIncomplete,
                    primaryException: primaryException,
                    rollbackException: primaryException,
                    primaryOutcome: primaryOutcome,
                    recoveryLogicalRoots: string.IsNullOrWhiteSpace(ex.RecoveryLogicalRoot)
                        ? Array.Empty<string>()
                        : new[] { ex.RecoveryLogicalRoot },
                    cleanupWarnings: cleanupWarnings);
            }

            return CompleteFailure(
                primaryOutcome,
                primaryException,
                rollbackStates,
                cleanupWarnings,
                ref preserveRollbackArtifacts);
        }
        catch (Exception ex)
        {
            primaryOutcome = MapUnexpectedOutcome(ex);
            primaryException = ex;
            return CompleteFailure(
                primaryOutcome,
                primaryException,
                rollbackStates,
                cleanupWarnings,
                ref preserveRollbackArtifacts);
        }
        finally
        {
            AddCleanupWarning(cleanupWarnings, TryDeleteDirectory(stagingRoot));

            if (!preserveRollbackArtifacts)
                CleanupRollbackArtifacts(rollbackStates, cleanupWarnings);

            if (restoreLeaseHeld)
                lifecycleGate.ExitRestore();
        }
    }

    private void ExtractToStaging(
        string archivePath,
        ServerSnapshotManifest manifest,
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        long extractedBytes = 0;
        try
        {
            using (FileStream stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
            {
                foreach (ServerSnapshotManifestEntry entry in manifest.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string normalizedPath = ServerSnapshotPathRules.NormalizeRelativePath(entry.RelativePath);
                    if (!ServerSnapshotPathRules.IsSafeRelativeArchivePath(normalizedPath))
                        throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Unsafe restore path declared in manifest.");

                    ZipArchiveEntry zipEntry = archive.GetEntry(normalizedPath)
                        ?? archive.GetEntry(normalizedPath.Replace('/', '\\'));
                    if (zipEntry == null)
                        throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Manifest entry is missing from archive during restore.");

                    string destinationPath = Path.GetFullPath(Path.Combine(stagingRoot, normalizedPath.Replace('/', Path.DirectorySeparatorChar)));
                    EnsureDestinationWithinRoot(stagingRoot, destinationPath);

                    if (File.Exists(destinationPath))
                        throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restore staging path collision detected.");

                    string destinationDirectory = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(destinationDirectory))
                    {
                        Directory.CreateDirectory(destinationDirectory);
                        fileSystem.EnsureAccessibleNotReparse(destinationDirectory, requireDirectory: true);
                    }

                    using (Stream entryStream = zipEntry.Open())
                    using (FileStream destinationStream = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        CopyLimited(entryStream, destinationStream, entry.SizeBytes, ref extractedBytes);
                    }

                    fileSystem.EnsureAccessibleNotReparse(destinationPath, requireDirectory: false);
                    FileInfo written = new FileInfo(destinationPath);
                    if (written.Length != entry.SizeBytes)
                        throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restored staging file size mismatch.");
                }
            }
        }
        catch (ServerSnapshotRestoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restore extraction failed.", ex);
        }
    }

    private void VerifyStagingContents(
        string stagingRoot,
        ServerSnapshotManifest manifest,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (ServerSnapshotManifestEntry entry in manifest.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string normalizedPath = ServerSnapshotPathRules.NormalizeRelativePath(entry.RelativePath);
                string stagingPath = Path.GetFullPath(Path.Combine(stagingRoot, normalizedPath.Replace('/', Path.DirectorySeparatorChar)));
                EnsureDestinationWithinRoot(stagingRoot, stagingPath);
                fileSystem.EnsureAccessibleNotReparse(stagingPath, requireDirectory: false);

                if (!File.Exists(stagingPath))
                    throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.VerificationFailed, "Restored staging file is missing during verification.");

                FileInfo info = new FileInfo(stagingPath);
                if (info.Length != entry.SizeBytes)
                    throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.VerificationFailed, "Restored staging file size mismatch during verification.");

                byte[] hash = ServerSnapshotHasher.ComputeFileSha256WithLimit(stagingPath, entry.SizeBytes, out _);
                string hashHex = ServerSnapshotManifestEntry.FormatSha256(hash);
                if (!string.Equals(hashHex, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.VerificationFailed, "Restored staging file checksum mismatch during verification.");
            }
        }
        catch (ServerSnapshotRestoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.VerificationFailed, "Restore verification failed.", ex);
        }
    }

    private void PrepareTargetRoots(
        IReadOnlyDictionary<string, string> targetRoots,
        List<RootRollbackState> rollbackStates,
        CancellationToken cancellationToken)
    {
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvokeCheckpoint("prepare-root-" + logicalRoot);

            string normalizedTarget = Path.GetFullPath(targetRoots[logicalRoot]);
            string parentDirectory = Path.GetDirectoryName(normalizedTarget) ?? normalizedTarget;
            fileSystem.EnsureAccessibleNotReparse(parentDirectory, requireDirectory: true);

            string rollbackPath = fileSystem.ReserveUniquePath(parentDirectory, ".restore-rollback-" + logicalRoot + "-");
            bool hasExistingTarget = Directory.Exists(normalizedTarget);
            if (hasExistingTarget)
            {
                fileSystem.EnsureAccessibleNotReparse(normalizedTarget, requireDirectory: true);
                Directory.Move(normalizedTarget, rollbackPath);
            }

            rollbackStates.Add(new RootRollbackState(logicalRoot, normalizedTarget, rollbackPath, hasExistingTarget));
        }
    }

    private void PublishStagingToTargets(
        string stagingRoot,
        IReadOnlyDictionary<string, string> targetRoots,
        List<RootRollbackState> rollbackStates,
        CancellationToken cancellationToken)
    {
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvokeCheckpoint("publish-root-" + logicalRoot);

            string normalizedTarget = Path.GetFullPath(targetRoots[logicalRoot]);
            string stagingLogicalRoot = Path.Combine(stagingRoot, logicalRoot);
            RootRollbackState state = rollbackStates.First(item => item.LogicalRoot == logicalRoot);

            if (Directory.Exists(stagingLogicalRoot))
            {
                fileSystem.EnsureAccessibleNotReparse(stagingLogicalRoot, requireDirectory: true);
                if (Directory.Exists(normalizedTarget))
                {
                    throw new ServerSnapshotRestoreException(
                        ServerSnapshotRestoreOutcome.PublishFailed,
                        "Restore publish target already exists.");
                }

                Directory.Move(stagingLogicalRoot, normalizedTarget);
            }
            else if (!Directory.Exists(normalizedTarget))
            {
                Directory.CreateDirectory(normalizedTarget);
            }

            state.Published = true;
        }
    }

    private void CommitRollbackStates(List<RootRollbackState> rollbackStates, List<string> cleanupWarnings)
    {
        foreach (RootRollbackState state in rollbackStates)
        {
            if (state.HasRollbackCopy)
                AddCleanupWarning(cleanupWarnings, TryDeleteDirectory(state.RollbackPath));
        }
    }

    private ServerSnapshotRestoreResult CompleteFailure(
        ServerSnapshotRestoreOutcome primaryOutcome,
        Exception primaryException,
        List<RootRollbackState> rollbackStates,
        List<string> cleanupWarnings,
        ref bool preserveRollbackArtifacts)
    {
        if (rollbackStates.Count == 0)
        {
            return new ServerSnapshotRestoreResult(
                primaryOutcome,
                primaryException: primaryException,
                cleanupWarnings: cleanupWarnings);
        }

        if (!TryRollbackPreparedStates(
                rollbackStates,
                cleanupWarnings,
                out preserveRollbackArtifacts,
                out List<string> recoveryLogicalRoots,
                out Exception rollbackException))
        {
            return new ServerSnapshotRestoreResult(
                ServerSnapshotRestoreOutcome.RollbackIncomplete,
                primaryException: primaryException,
                rollbackException: rollbackException,
                primaryOutcome: primaryOutcome,
                recoveryLogicalRoots: recoveryLogicalRoots,
                cleanupWarnings: cleanupWarnings);
        }

        return new ServerSnapshotRestoreResult(
            primaryOutcome,
            primaryException: primaryException,
            cleanupWarnings: cleanupWarnings);
    }

    /// <summary>
    /// Reverts prepared target roots in reverse order. Returns false when rollback cannot complete safely.
    /// </summary>
    private bool TryRollbackPreparedStates(
        List<RootRollbackState> rollbackStates,
        List<string> cleanupWarnings,
        out bool preserveRollbackArtifacts,
        out List<string> recoveryLogicalRoots,
        out Exception rollbackException)
    {
        preserveRollbackArtifacts = false;
        recoveryLogicalRoots = new List<string>();
        rollbackException = null;
        List<RootRollbackState> preparedStates = rollbackStates.Where(state => state.Prepared).Reverse().ToList();

        for (int index = 0; index < preparedStates.Count; index++)
        {
            RootRollbackState state = preparedStates[index];
            if (state.Published)
                AddCleanupWarning(cleanupWarnings, TryDeleteDirectory(state.TargetPath));

            if (!state.HasRollbackCopy || !Directory.Exists(state.RollbackPath))
                continue;

            if (TestRollbackMove != null && !TestRollbackMove(state.LogicalRoot))
            {
                preserveRollbackArtifacts = true;
                rollbackException = new ServerSnapshotRestoreException(
                    ServerSnapshotRestoreOutcome.RollbackIncomplete,
                    "Restore rollback could not recover logical root.",
                    recoveryLogicalRoot: state.LogicalRoot);
                recoveryLogicalRoots.AddRange(CollectPendingRecoveryRoots(preparedStates, index));
                return false;
            }

            try
            {
                if (Directory.Exists(state.TargetPath))
                    AddCleanupWarning(cleanupWarnings, TryDeleteDirectory(state.TargetPath));

                Directory.Move(state.RollbackPath, state.TargetPath);
            }
            catch (Exception ex)
            {
                preserveRollbackArtifacts = true;
                rollbackException = new ServerSnapshotRestoreException(
                    ServerSnapshotRestoreOutcome.RollbackIncomplete,
                    "Restore rollback could not recover logical root.",
                    ex,
                    state.LogicalRoot);
                recoveryLogicalRoots.AddRange(CollectPendingRecoveryRoots(preparedStates, index));
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<string> CollectPendingRecoveryRoots(
        IReadOnlyList<RootRollbackState> preparedStates,
        int failedIndex)
    {
        HashSet<string> roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = failedIndex; index < preparedStates.Count; index++)
        {
            RootRollbackState state = preparedStates[index];
            if (state.HasRollbackCopy && Directory.Exists(state.RollbackPath))
                roots.Add(state.LogicalRoot);
            else if (state.Published && Directory.Exists(state.TargetPath))
                roots.Add(state.LogicalRoot);
        }

        return roots;
    }

    private void CleanupRollbackArtifacts(List<RootRollbackState> rollbackStates, List<string> cleanupWarnings)
    {
        foreach (RootRollbackState state in rollbackStates)
        {
            if (state.HasRollbackCopy)
                AddCleanupWarning(cleanupWarnings, TryDeleteDirectory(state.RollbackPath));
        }
    }

    private static void CopyLimited(Stream source, Stream destination, long expectedBytes, ref long extractedBytes)
    {
        byte[] buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            destination.Write(buffer, 0, read);
            copied += read;
            extractedBytes += read;
            if (copied > expectedBytes || extractedBytes > ServerSnapshotValidator.MaxUncompressedBytesPerArchive)
                throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restore extraction exceeded declared entry size.");
        }

        if (copied != expectedBytes)
            throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restore extraction size mismatch.");
    }

    private static ServerSnapshotRestoreOutcome MapUnexpectedOutcome(Exception ex)
    {
        if (ex is InvalidDataException)
            return ServerSnapshotRestoreOutcome.ValidationFailed;

        return ServerSnapshotRestoreOutcome.UnexpectedFailure;
    }

    private static void EnsureDestinationWithinRoot(string rootDirectory, string destinationPath)
    {
        string normalizedRoot = Path.GetFullPath(rootDirectory);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            normalizedRoot += Path.DirectorySeparatorChar;

        string normalizedDestination = Path.GetFullPath(destinationPath);
        if (!normalizedDestination.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.ExtractionFailed, "Restore destination escapes the allowed root.");
    }

    private static string TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return null;

        try
        {
            Directory.Delete(path, recursive: true);
            return null;
        }
        catch (Exception ex)
        {
            return "Cleanup warning: " + ex.GetType().Name;
        }
    }

    private static void AddCleanupWarning(List<string> cleanupWarnings, string warning)
    {
        if (!string.IsNullOrWhiteSpace(warning))
            cleanupWarnings.Add(warning);
    }

    private static void InvokeCheckpoint(string name)
    {
        TestCheckpoint?.Invoke(name);
    }

    private sealed class RootRollbackState
    {
        public RootRollbackState(
            string logicalRoot,
            string targetPath,
            string rollbackPath,
            bool hasRollbackCopy)
        {
            LogicalRoot = logicalRoot;
            TargetPath = targetPath;
            RollbackPath = rollbackPath;
            HasRollbackCopy = hasRollbackCopy;
            Prepared = true;
        }

        public string LogicalRoot { get; }

        public string TargetPath { get; }

        public string RollbackPath { get; }

        public bool HasRollbackCopy { get; }

        public bool Prepared { get; }

        public bool Published { get; set; }
    }
}
