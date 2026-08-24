using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Settings;
using Xunit;

public class R005C2CorrectionTests : IDisposable
{
    private readonly BotSettings originalSettings;
    private readonly List<Action> cleanupActions = new List<Action>();

    public R005C2CorrectionTests()
    {
        originalSettings = Application.BotSettings;
        Application.BotSettings = CreateTestSettings();
    }

    public void Dispose()
    {
        Application.BotSettings = originalSettings;
        ServerSnapshotRestorer.TestCheckpoint = null;
        ServerSnapshotRestorer.TestRollbackMove = null;
        ServerSnapshotRestorer.TestBeforeExtract = null;
        ServerSnapshotRestorer.TestBeforeVerify = null;
        ServerSnapshotCreator.TestBeforeCopyFile = null;
        ServerSnapshotCreator.TestDuringCopyFile = null;
        ServerSnapshotCreator.TestCheckpoint = null;
        ServerBackupCoordinator.TestAfterAdmission = null;
        ServerBackupCoordinator.TestTryDeleteTemporaryArchive = null;
        foreach (Action cleanup in cleanupActions)
        {
            try { cleanup(); } catch { }
        }
    }

    [Fact]
    public void Validator_DirectTemporaryArchive_Succeeds()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
            string timestampToken = ServerSnapshotNaming.CreateTimestampToken(timestampUtc);
            string publishedPathCandidate = ServerSnapshotNaming.ResolveUniquePublishedPath(fixture.BackupDirectory, timestampToken);
            ServerSnapshotNaming.TryParsePublishedFileName(Path.GetFileName(publishedPathCandidate), out ServerSnapshotIdentity identity);
            string tempPath = publishedPathCandidate + ServerSnapshotNaming.IncompleteSuffix;

            new ServerSnapshotCreator().CreateTemporarySnapshot(
                fixture.SourceRoots,
                tempPath,
                identity.SnapshotId,
                timestampUtc,
                CancellationToken.None);

            ServerSnapshotValidationResult validation = new ServerSnapshotValidator().ValidateArchive(tempPath, identity);
            Assert.True(validation.IsSuccess, validation.Outcome + ": " + validation.SafeMessage);
        }
    }

    [Fact]
    public async Task Coordinator_ValidSnapshot_PublishesSuccessfully()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();
            Assert.True(result.IsSuccess, "Outcome was " + result.Outcome);
        }
    }

    [Fact]
    public void Validator_RejectsOversizedManifestMetadataBeforeFullRead()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            InjectManifestPayload(archivePath, new string('a', ServerSnapshotManifest.MaxManifestUtf8Bytes + 1));
            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(
                archivePath,
                fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestLimitsExceeded, result.Outcome);
        }
    }

    [Fact]
    public void Restore_ExtractFailure_PreservesPrimaryExceptionWithoutRollback()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            InvalidOperationException primary = new InvalidOperationException("Simulated extraction failure marker.");
            ServerSnapshotRestorer.TestBeforeExtract = () =>
                throw new ServerSnapshotRestoreException(
                    ServerSnapshotRestoreOutcome.ExtractionFailed,
                    "Simulated extraction failure.",
                    primary);

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.ExtractionFailed, result.Outcome);
            Assert.Same(primary, result.PrimaryException);
            Assert.Null(result.RollbackException);
        }
    }

    [Fact]
    public void Restore_VerificationFailure_PreservesPrimaryException()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            IOException primary = new IOException("Simulated verification failure marker.");
            ServerSnapshotRestorer.TestBeforeVerify = () =>
                throw new ServerSnapshotRestoreException(
                    ServerSnapshotRestoreOutcome.VerificationFailed,
                    "Simulated verification failure.",
                    primary);

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.VerificationFailed, result.Outcome);
            Assert.Same(primary, result.PrimaryException);
            Assert.Null(result.RollbackException);
        }
    }

    [Fact]
    public void Restore_PublishAndRollbackFailure_PreservesBothExceptions()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            fixture.WriteExistingTargets("a", "b", "c", "d");
            ServerSnapshotRestoreException primary = new ServerSnapshotRestoreException(
                ServerSnapshotRestoreOutcome.PublishFailed,
                "Simulated publish failure marker.");
            ServerSnapshotRestorer.TestCheckpoint = name =>
            {
                if (name == "publish-root-server")
                    throw primary;
            };
            ServerSnapshotRestorer.TestRollbackMove = logicalRoot => logicalRoot != ServerSnapshotLogicalRoots.Server;

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.RollbackIncomplete, result.Outcome);
            Assert.Equal(ServerSnapshotRestoreOutcome.PublishFailed, result.PrimaryOutcome);
            Assert.Same(primary, result.PrimaryException);
            Assert.NotNull(result.RollbackException);
            Assert.Contains(ServerSnapshotLogicalRoots.Server, result.RecoveryLogicalRoots);
        }
    }

    [Fact]
    public async Task Coordinator_InvalidRetention_DoesNotCreateArtifactsOrProgress()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            fixture.Settings.RetentionCount = 0;
            bool progress = false;
            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync(
                onAdmittedAsync: () =>
                {
                    progress = true;
                    return Task.CompletedTask;
                });

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
            Assert.False(progress);
            Assert.False(Directory.EnumerateFiles(fixture.BackupDirectory).GetEnumerator().MoveNext());
        }
    }

    [Fact]
    public async Task Coordinator_CleanupWarning_IsIncludedInFinalResult()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            ServerBackupCoordinator.TestTryDeleteTemporaryArchive = _ =>
                "Temporary cleanup warning: IOException";
            try
            {
                ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();
                Assert.True(result.IsSuccess);
                Assert.Contains("Temporary cleanup warning", result.WarningMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                ServerBackupCoordinator.TestTryDeleteTemporaryArchive = null;
            }
        }
    }

    [Fact]
    public async Task Gate_BackupActiveRestoreOutcome_IsBackupRunning()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
        using (C2Fixture fixture = CreateFixture(gate))
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupCoordinator.TestAfterAdmission = () =>
            {
                admitted.TrySetResult(true);
                hold.Wait(TimeSpan.FromSeconds(5));
            };

            Task backupTask = Task.Run(() => coordinator.CreateSnapshotAsync());
            await admitted.Task;

            ServerSnapshotRestoreResult restoreResult = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            hold.Set();
            await backupTask;

            Assert.Equal(ServerSnapshotRestoreOutcome.BackupRunning, restoreResult.Outcome);
        }
    }

    [Fact]
    public void Validator_RejectsNonCanonicalTimestampVariants()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            Assert.False(ServerSnapshotIdentityRules.TryParseManifestTimestampUtc("2026-08-24T09:00:00+03:00", out _));
            Assert.False(ServerSnapshotIdentityRules.TryParseManifestTimestampUtc("2026-08-24T09:00:00", out _));

            InjectManifestTimestamp(archivePath, "2026-08-24T09:00:00+03:00");
            ServerSnapshotValidationResult offsetResult = new ServerSnapshotValidator().ValidateArchive(archivePath, fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestMalformed, offsetResult.Outcome);

            InjectManifestTimestamp(archivePath, "2026-08-23T09:00:00.0000000Z");
            ServerSnapshotValidationResult mismatchResult = new ServerSnapshotValidator().ValidateArchive(archivePath, fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestIdentityMismatch, mismatchResult.Outcome);
            Assert.DoesNotContain(fixture.BackupDirectory, mismatchResult.SafeMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void FileSystem_InspectsExistingSegmentsBeforeLeaf()
    {
        RecordingSnapshotFileSystem recording = new RecordingSnapshotFileSystem();
        string root = Path.Combine(Path.GetTempPath(), "c2-chain-" + Guid.NewGuid().ToString("N"));
        string intermediate = Path.Combine(root, "intermediate");
        string leaf = Path.Combine(intermediate, "leaf.txt");
        Directory.CreateDirectory(intermediate);
        File.WriteAllText(leaf, "data");
        try
        {
            recording.EnsureAccessibleNotReparse(leaf, requireDirectory: false);
            Assert.Contains(Path.GetFullPath(root), recording.InspectedPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.GetFullPath(intermediate), recording.InspectedPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.GetFullPath(leaf), recording.InspectedPaths, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Hasher_RejectsStreamsWithExtraBytes()
    {
        byte[] payload = new byte[] { 1, 2, 3, 4 };
        using (MemoryStream stream = new MemoryStream(payload))
        {
            Assert.Throws<InvalidDataException>(() =>
                ServerSnapshotHasher.ComputeStreamSha256WithLimit(stream, expectedBytes: 3, out _));
        }
    }

    [Theory]
    [InlineData("publish-root-server")]
    [InlineData("publish-root-Lua")]
    [InlineData("publish-root-Saves")]
    public void Restore_PublishFailure_PreservesPrimaryExceptionAndPriorTree(string checkpoint)
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Dictionary<string, byte[]> before = fixture.WriteExistingTargets("one", "two", "three", "four");
            InvalidOperationException primary = new InvalidOperationException("Simulated publish failure marker.");
            ServerSnapshotRestorer.TestCheckpoint = name =>
            {
                if (name == checkpoint)
                    throw new ServerSnapshotRestoreException(
                        ServerSnapshotRestoreOutcome.PublishFailed,
                        "Simulated publish failure.",
                        primary);
            };

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.PublishFailed, result.Outcome);
            Assert.Same(primary, result.PrimaryException);
            Assert.Null(result.RollbackException);
            AssertTreesEqual(before, fixture.ReadTargetTrees());
        }
    }

    [Fact]
    public async Task Coordinator_InvalidRetention101_DoesNotCreateArtifactsOrProgress()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            fixture.Settings.RetentionCount = 101;
            bool progress = false;
            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync(
                onAdmittedAsync: () =>
                {
                    progress = true;
                    return Task.CompletedTask;
                });

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
            Assert.False(progress);
            Assert.False(Directory.EnumerateFiles(fixture.BackupDirectory).GetEnumerator().MoveNext());
        }
    }

    [Fact]
    public void Validator_RejectsDuplicateManifestJsonProperties()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            InjectManifestPayload(
                archivePath,
                "{\"formatVersion\":1,\"snapshotId\":\"dup\",\"snapshotId\":\"dup2\",\"timestampUtc\":\"2026-08-24T09:00:00.0000000Z\",\"logicalRoots\":[\"db\",\"server\",\"Lua\",\"Saves\"],\"entries\":[],\"totalBytes\":0,\"totalEntries\":0}");
            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(archivePath, fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestMalformed, result.Outcome);
        }
    }

    [Fact]
    public void Validator_RejectsDuplicateManifestPathVariants()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            using (FileStream stream = new FileStream(archivePath, FileMode.Open, FileAccess.ReadWrite))
            using (System.IO.Compression.ZipArchive archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Update))
            {
                System.IO.Compression.ZipArchiveEntry alias = archive.CreateEntry("_manifest/SNAPSHOT-MANIFEST.JSON");
                using (StreamWriter writer = new StreamWriter(alias.Open()))
                {
                    writer.Write("{}");
                }
            }

            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(archivePath, fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.DuplicateEntry, result.Outcome);
        }
    }

    [Fact]
    public void ByteLimits_CompressionRatio_AtLimitAndOneByteAbove()
    {
        Assert.False(ServerSnapshotByteLimits.ExceedsCompressionRatio(100, 1, ServerSnapshotValidator.MaxCompressionRatio));
        Assert.True(ServerSnapshotByteLimits.ExceedsCompressionRatio(101, 1, ServerSnapshotValidator.MaxCompressionRatio));
    }

    [Fact]
    public void ByteLimits_EntryBudget_AtLimitAndOneByteOver()
    {
        long maxBytes = ServerSnapshotManifest.MaxTotalBytes;
        ServerSnapshotByteLimits.EnsureCanAddEntry(0, maxBytes - 1, 1);
        Assert.Throws<InvalidOperationException>(() =>
            ServerSnapshotByteLimits.EnsureCanAddEntry(0, maxBytes, 1));
    }

    [Fact]
    public void Creator_RejectsSourceMutationDuringCapture()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            ServerSnapshotCreator.TestDuringCopyFile = (_, filePath) =>
            {
                if (filePath.EndsWith("db.txt", StringComparison.OrdinalIgnoreCase))
                    File.AppendAllText(filePath, "x");
            };

            DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
            string timestampToken = ServerSnapshotNaming.CreateTimestampToken(timestampUtc);
            string tempPath = Path.Combine(fixture.BackupDirectory, timestampToken + ServerSnapshotNaming.IncompleteSuffix);
            string snapshotId = ServerSnapshotNaming.BuildSnapshotId(timestampToken);

            Assert.ThrowsAny<Exception>(() =>
                new ServerSnapshotCreator().CreateTemporarySnapshot(
                    fixture.SourceRoots,
                    tempPath,
                    snapshotId,
                    timestampUtc,
                    CancellationToken.None));
        }
    }

    [Fact]
    public void ConsumerSafeMessages_ExcludePhysicalPaths()
    {
        using (C2Fixture fixture = CreateFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            InjectManifestTimestamp(archivePath: publishedPath, timestampUtc: "2026-08-23T09:00:00.0000000Z");
            ServerSnapshotValidationResult validation = new ServerSnapshotValidator().ValidateArchive(publishedPath, fixture.LastIdentity);

            ServerSnapshotRestorer.TestBeforeExtract = () =>
                throw new ServerSnapshotRestoreException(
                    ServerSnapshotRestoreOutcome.ExtractionFailed,
                    "Simulated extraction failure.",
                    new InvalidOperationException("marker"));
            ServerSnapshotRestoreResult restore = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.False(string.IsNullOrWhiteSpace(validation.SafeMessage));
            Assert.DoesNotContain(fixture.BackupDirectory, validation.SafeMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.TargetRoot, validation.SafeMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.BackupDirectory, restore.Outcome.ToString(), StringComparison.Ordinal);
        }
    }

    private static void AssertTreesEqual(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (KeyValuePair<string, byte[]> pair in expected)
        {
            Assert.True(actual.TryGetValue(pair.Key, out byte[] actualBytes), pair.Key);
            Assert.Equal(pair.Value, actualBytes);
        }
    }

    private static void InjectManifestTimestamp(string archivePath, string timestampUtc)
    {
        using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.Open(archivePath, System.IO.Compression.ZipArchiveMode.Update))
        {
            System.IO.Compression.ZipArchiveEntry existing = archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath)
                ?? archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath.Replace('/', '\\'));
            string json;
            using (StreamReader reader = new StreamReader(existing.Open()))
            {
                json = reader.ReadToEnd();
            }

            existing.Delete();
            ServerSnapshotManifest manifest = Newtonsoft.Json.JsonConvert.DeserializeObject<ServerSnapshotManifest>(json);
            manifest.TimestampUtc = timestampUtc;
            System.IO.Compression.ZipArchiveEntry replacement = archive.CreateEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath);
            using (StreamWriter writer = new StreamWriter(replacement.Open()))
            {
                writer.Write(manifest.ToJson());
            }
        }
    }

    private sealed class RecordingSnapshotFileSystem : SystemServerSnapshotFileSystem
    {
        public List<string> InspectedPaths { get; } = new List<string>();

        protected override void InspectSegment(string path, bool requireDirectory)
        {
            InspectedPaths.Add(Path.GetFullPath(path));
            base.InspectSegment(path, requireDirectory);
        }
    }

    private static C2Fixture CreateFixture(ServerBackupLifecycleGate gate = null)
    {
        return new C2Fixture(CreateTestSettings(), gate);
    }

    private C2Fixture CreateFixture()
    {
        C2Fixture fixture = new C2Fixture(CreateTestSettings());
        cleanupActions.Add(fixture.Dispose);
        return fixture;
    }

    private static BotSettings CreateTestSettings()
    {
        return new BotSettings
        {
            ServerBackupSettings = new ServerBackupSettingsModel
            {
                RetentionCount = 5,
                BackupDirectory = string.Empty
            }
        };
    }

    private static void InjectManifestPayload(string archivePath, string manifestJson)
    {
        using (FileStream stream = new FileStream(archivePath, FileMode.Open, FileAccess.ReadWrite))
        using (System.IO.Compression.ZipArchive archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Update))
        {
            System.IO.Compression.ZipArchiveEntry existing = archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath)
                ?? archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath.Replace('/', '\\'));
            existing?.Delete();
            System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath);
            using (StreamWriter writer = new StreamWriter(entry.Open()))
            {
                writer.Write(manifestJson);
            }
        }
    }

    private sealed class C2Fixture : IDisposable
    {
        public C2Fixture(BotSettings settings, ServerBackupLifecycleGate gate = null)
        {
            Gate = gate ?? new ServerBackupLifecycleGate();
            Settings = settings.ServerBackupSettings;
            SourceRoot = CreateUniquePath("c2-source-");
            TargetRoot = CreateUniquePath("c2-target-");
            BackupDirectory = CreateUniquePath("c2-backup-");
            settings.ServerBackupSettings.BackupDirectory = BackupDirectory;
            Application.BotSettings = settings;
            ResetSources();
            TargetRoots = CreateTargetRoots(TargetRoot);
            Restorer = new ServerSnapshotRestorer(Gate, SystemServerSnapshotFileSystem.Production);
        }

        public ServerBackupLifecycleGate Gate { get; }
        public ServerBackupSettings Settings { get; }
        public ServerSnapshotRestorer Restorer { get; }
        public Dictionary<string, string> SourceRoots { get; private set; }
        public Dictionary<string, string> TargetRoots { get; }
        public string BackupDirectory { get; }
        public string SourceRoot { get; }
        public string TargetRoot { get; }
        public ServerSnapshotIdentity LastIdentity { get; private set; }

        public ServerBackupCoordinator CreateCoordinator()
        {
            return new ServerBackupCoordinator(Gate, () => false, () => Settings, () => SourceRoots);
        }

        public string CreatePublishedSnapshot()
        {
            ServerBackupResult result = CreateCoordinator().CreateSnapshotAsync().GetAwaiter().GetResult();
            if (!result.IsSuccess)
                throw new InvalidOperationException("Snapshot publish failed: " + result.Outcome);

            ServerSnapshotNaming.TryParsePublishedFileName(result.PublishedSnapshotName, out ServerSnapshotIdentity identity);
            LastIdentity = identity;
            return Path.Combine(BackupDirectory, result.PublishedSnapshotName);
        }

        public Dictionary<string, byte[]> WriteExistingTargets(string db, string server, string lua, string saves)
        {
            Directory.CreateDirectory(TargetRoot);
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
            {
                TargetRoots[logicalRoot] = Path.Combine(TargetRoot, logicalRoot);
                Directory.CreateDirectory(TargetRoots[logicalRoot]);
            }

            File.WriteAllText(Path.Combine(TargetRoots[ServerSnapshotLogicalRoots.Database], "db.txt"), db);
            File.WriteAllText(Path.Combine(TargetRoots[ServerSnapshotLogicalRoots.Server], "server.txt"), server);
            File.WriteAllText(Path.Combine(TargetRoots[ServerSnapshotLogicalRoots.Lua], "init.lua"), lua);
            File.WriteAllText(Path.Combine(TargetRoots[ServerSnapshotLogicalRoots.Saves], "save.bin"), saves);
            return ReadTargetTrees();
        }

        public Dictionary<string, byte[]> ReadTargetTrees()
        {
            Dictionary<string, byte[]> trees = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
            {
                foreach (string file in Directory.GetFiles(TargetRoots[logicalRoot], "*", SearchOption.AllDirectories))
                {
                    string relative = logicalRoot + "/" + file.Substring(TargetRoots[logicalRoot].Length).TrimStart('\\', '/').Replace('\\', '/');
                    trees[relative] = File.ReadAllBytes(file);
                }
            }

            return trees;
        }

        private void ResetSources()
        {
            SourceRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ServerSnapshotLogicalRoots.Database, Path.Combine(SourceRoot, "db") },
                { ServerSnapshotLogicalRoots.Server, Path.Combine(SourceRoot, "server") },
                { ServerSnapshotLogicalRoots.Lua, Path.Combine(SourceRoot, "Lua") },
                { ServerSnapshotLogicalRoots.Saves, Path.Combine(SourceRoot, "Saves") }
            };
            Directory.CreateDirectory(SourceRoot);
            foreach (string path in SourceRoots.Values)
                Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt"), "db");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Server], "server.txt"), "server");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Lua], "init.lua"), "lua");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Saves], "save.bin"), "save");
            Directory.CreateDirectory(BackupDirectory);
        }

        private static Dictionary<string, string> CreateTargetRoots(string targetRoot)
        {
            Dictionary<string, string> roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
                roots[logicalRoot] = Path.Combine(targetRoot, logicalRoot);
            return roots;
        }

        private static string CreateUniquePath(string prefix)
        {
            return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        }

        public void Dispose()
        {
            ServerSnapshotPublisher.TestBeforePublish = null;
            if (Directory.Exists(SourceRoot)) Directory.Delete(SourceRoot, true);
            if (Directory.Exists(TargetRoot)) Directory.Delete(TargetRoot, true);
            if (Directory.Exists(BackupDirectory)) Directory.Delete(BackupDirectory, true);
        }
    }
}
