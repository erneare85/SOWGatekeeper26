using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Settings;
using Xunit;

public class R005C3CorrectionTests : IDisposable
{
    private readonly BotSettings originalSettings;
    private readonly List<Action> cleanupActions = new List<Action>();

    public R005C3CorrectionTests()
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
        ServerSnapshotRetention.TestBeforeDelete = null;
        ServerSnapshotPublisher.TestBeforePublish = null;
        foreach (Action cleanup in cleanupActions)
        {
            try { cleanup(); } catch { }
        }
    }

    [Fact]
    public async Task Coordinator_InvalidConfiguration_NeverAcquiresBackupLease()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> validAdmitted = new TaskCompletionSource<bool>();
        int invalidAdmissionSignals = 0;

        using (C3Fixture fixture = CreateFixture(gate))
        {
            ServerBackupCoordinator validCoordinator = fixture.CreateCoordinator();
            ServerBackupCoordinator.TestAfterAdmission = () =>
            {
                validAdmitted.TrySetResult(true);
                hold.Wait(TimeSpan.FromSeconds(5));
            };

            Task<ServerBackupResult> validBackup = Task.Run(() => validCoordinator.CreateSnapshotAsync());
            await validAdmitted.Task;
            Assert.True(gate.IsBackupRunning);

            fixture.Settings.RetentionCount = 0;
            ServerBackupCoordinator.TestAfterAdmission = () => Interlocked.Increment(ref invalidAdmissionSignals);
            ServerBackupResult invalid = await fixture.CreateCoordinator().CreateSnapshotAsync(
                onAdmittedAsync: () => throw new InvalidOperationException("progress must not run"));

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, invalid.Outcome);
            Assert.Equal(0, invalidAdmissionSignals);
            Assert.True(gate.IsBackupRunning);

            hold.Set();
            await validBackup;
            Assert.False(gate.IsBackupRunning);
        }
    }

    [Fact]
    public async Task Coordinator_SettingsProviderFailure_ReturnsInvalidConfigurationWithoutLease()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        int admissions = 0;
        ServerBackupCoordinator coordinator = new ServerBackupCoordinator(
            gate,
            () => false,
            () => throw new InvalidOperationException("settings unavailable"),
            () => new Dictionary<string, string>());

        ServerBackupCoordinator.TestAfterAdmission = () => Interlocked.Increment(ref admissions);
        ServerBackupResult result = await coordinator.CreateSnapshotAsync();
        Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
        Assert.NotNull(result.TechnicalException);
        Assert.Equal(0, admissions);
        Assert.False(gate.IsBackupRunning);
    }

    [Fact]
    public void Creator_RejectsSameSizeMutationDuringExclusiveCapture()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string target = Path.Combine(fixture.SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt");
            byte[] replacement = Encoding.UTF8.GetBytes("ZZ");
            ServerSnapshotCreator.TestDuringCopyFile = (_, path) =>
            {
                if (!string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
                    return;

                using (FileStream writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    writer.Write(replacement, 0, replacement.Length);
                    writer.Flush();
                }
            };

            Assert.ThrowsAny<Exception>(() => fixture.CreateTemporarySnapshot());
        }
    }

    [Fact]
    public void Creator_RejectsSameLengthTruncateRewriteDuringCapture()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string target = Path.Combine(fixture.SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt");
            ServerSnapshotCreator.TestDuringCopyFile = (_, path) =>
            {
                if (!string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
                    return;

                using (FileStream writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    writer.SetLength(2);
                    writer.Write(new byte[] { 9, 9 }, 0, 2);
                    writer.Flush();
                }
            };

            Assert.ThrowsAny<Exception>(() => fixture.CreateTemporarySnapshot());
        }
    }

    [Fact]
    public void Creator_RejectsDeleteDuringExclusiveCapture()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string target = Path.Combine(fixture.SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt");
            ServerSnapshotCreator.TestDuringCopyFile = (_, path) =>
            {
                if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
                    File.Delete(path);
            };

            Assert.ThrowsAny<Exception>(() => fixture.CreateTemporarySnapshot());
        }
    }

    [Fact]
    public void Creator_StableSource_PublishesExactManifestHash()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string filePath = Path.Combine(fixture.SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt");
            byte[] expected = Encoding.UTF8.GetBytes("stable-payload");
            File.WriteAllBytes(filePath, expected);

            ServerSnapshotManifest manifest = fixture.CreateTemporarySnapshot();
            ServerSnapshotManifestEntry entry = manifest.Entries.Single(item =>
                string.Equals(item.RelativePath, "db/db.txt", StringComparison.OrdinalIgnoreCase));
            byte[] actualHash = ServerSnapshotHasher.ComputeFileSha256(filePath);
            Assert.Equal(ServerSnapshotManifestEntry.FormatSha256(actualHash), entry.Sha256);
            Assert.Equal(expected.Length, entry.SizeBytes);
        }
    }

    [Fact]
    public async Task HighlyCompressibleSnapshot_RoundTripsThroughPublishAndRestore()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            WriteHighlyCompressibleSources(fixture.SourceRoots);
            ServerBackupResult backup = await fixture.CreateCoordinator().CreateSnapshotAsync();
            Assert.True(backup.IsSuccess, backup.Outcome.ToString());

            string publishedPath = Path.Combine(fixture.BackupDirectory, backup.PublishedSnapshotName);
            ServerSnapshotNaming.TryParsePublishedFileName(backup.PublishedSnapshotName, out ServerSnapshotIdentity identity);
            ServerSnapshotValidationResult validation = new ServerSnapshotValidator().ValidateArchive(publishedPath, identity);
            Assert.True(validation.IsSuccess, validation.Outcome + ": " + validation.SafeMessage);

            Assert.True(HasEntryCompressionRatioAbove100(publishedPath, "db/zeros.bin"));

            string restoreRoot = CreateUniquePath("c3-restore-");
            Directory.CreateDirectory(restoreRoot);
            Dictionary<string, string> targetRoots = CreateTargetRoots(restoreRoot);
            foreach (string targetPath in targetRoots.Values)
                Directory.CreateDirectory(targetPath);
            ServerSnapshotRestoreResult restore = new ServerSnapshotRestorer(
                fixture.Gate,
                SystemServerSnapshotFileSystem.Production).RestoreSnapshot(
                publishedPath,
                targetRoots,
                () => false);
            Assert.True(restore.IsSuccess, restore.Outcome.ToString());

            byte[] restoredZeros = File.ReadAllBytes(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Database], "zeros.bin"));
            Assert.Equal(new byte[256 * 1024], restoredZeros);
            Assert.Equal(
                File.ReadAllText(Path.Combine(fixture.SourceRoots[ServerSnapshotLogicalRoots.Server], "pattern.txt")),
                File.ReadAllText(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Server], "pattern.txt")));
        }
    }

    [Fact]
    public void Validator_RejectsAbsoluteLimitViolationWithoutReadingDeclaredPayload()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            ReplaceManifestJson(archivePath, manifest =>
            {
                manifest.Entries[0].SizeBytes = ServerSnapshotManifest.MaxTotalBytes + 1;
                return manifest;
            });

            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(
                archivePath,
                fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestMalformed, result.Outcome);
        }
    }

    [Fact]
    public void Validator_RejectsInvalidUtf8ManifestBytes()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            InjectRawManifestBytes(archivePath, new byte[]
            {
                (byte)'{', (byte)'"', (byte)'t', (byte)'"', (byte)':', 0xFF, (byte)'}'
            });

            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(
                archivePath,
                fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestMalformed, result.Outcome);
        }
    }

    [Fact]
    public void Validator_RejectsManifestUtf8Bom()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            string archivePath = fixture.CreatePublishedSnapshot();
            ServerSnapshotManifest manifest = ReadManifest(archivePath);
            byte[] payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetBytes(manifest.ToJson());
            byte[] withBom = new byte[payload.Length + 3];
            withBom[0] = 0xEF;
            withBom[1] = 0xBB;
            withBom[2] = 0xBF;
            Buffer.BlockCopy(payload, 0, withBom, 3, payload.Length);
            InjectRawManifestBytes(archivePath, withBom);

            ServerSnapshotValidationResult result = new ServerSnapshotValidator().ValidateArchive(
                archivePath,
                fixture.LastIdentity);
            Assert.Equal(ServerSnapshotValidationOutcome.ManifestMalformed, result.Outcome);
        }
    }

    [Theory]
    [InlineData("2026-08-24T09:00:00Z")]
    [InlineData("2026-08-24T09:00:00.0Z")]
    [InlineData("2026-08-24T09:00:00.12345678Z")]
    [InlineData("2026-08-24T09:00:00+03:00")]
    public void IdentityRules_RejectsNonCanonicalTimestampVariants(string timestampUtc)
    {
        Assert.False(ServerSnapshotIdentityRules.TryParseManifestTimestampUtc(timestampUtc, out _));
    }

    [Fact]
    public void IdentityRules_AcceptsCreatorCanonicalTimestamp()
    {
        DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
        string canonical = timestampUtc.ToString(
            ServerSnapshotIdentityRules.ManifestTimestampFormat,
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(ServerSnapshotIdentityRules.TryParseManifestTimestampUtc(canonical, out DateTime parsed));
        Assert.Equal(ServerSnapshotIdentityRules.TruncateToUtcSecond(timestampUtc), parsed);
    }

    [Fact]
    public void CombineWarnings_PreservesRetentionAndCleanupMessages()
    {
        List<string> cleanupWarnings = new List<string> { "Temporary cleanup warning: IOException" };
        string combined = ServerBackupCoordinator.CombineWarningsForTests(
            cleanupWarnings,
            "Retention pruning failed: IOException");
        Assert.Contains("Retention pruning failed", combined, StringComparison.Ordinal);
        Assert.Contains("Temporary cleanup warning", combined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coordinator_MoveFailureAndCleanupWarning_AreBothPreserved()
    {
        using (C3Fixture fixture = CreateFixture())
        {
            ServerSnapshotPublisher.TestBeforePublish = (_, publishedPath) =>
            {
                using (FileStream stream = File.Create(publishedPath))
                {
                }
            };
            ServerBackupCoordinator.TestTryDeleteTemporaryArchive = _ =>
                "Temporary cleanup warning: IOException";

            try
            {
                ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();
                Assert.Equal(ServerBackupOutcome.PublishFailed, result.Outcome);
                Assert.Contains("Temporary cleanup warning", result.WarningMessage ?? string.Empty, StringComparison.Ordinal);
            }
            finally
            {
                ServerSnapshotPublisher.TestBeforePublish = null;
                ServerBackupCoordinator.TestTryDeleteTemporaryArchive = null;
            }
        }
    }

    private static void WriteHighlyCompressibleSources(Dictionary<string, string> sourceRoots)
    {
        File.WriteAllBytes(
            Path.Combine(sourceRoots[ServerSnapshotLogicalRoots.Database], "zeros.bin"),
            new byte[256 * 1024]);
        File.WriteAllText(
            Path.Combine(sourceRoots[ServerSnapshotLogicalRoots.Server], "pattern.txt"),
            string.Concat(Enumerable.Repeat("ABCD", 4096)));
    }

    private static bool HasEntryCompressionRatioAbove100(string archivePath, string relativePath)
    {
        using (ZipArchive archive = ZipFile.OpenRead(archivePath))
        {
            ZipArchiveEntry entry = archive.GetEntry(relativePath)
                ?? archive.GetEntry(relativePath.Replace('/', '\\'));
            Assert.NotNull(entry);
            Assert.True(entry.Length > 0);
            Assert.True(entry.CompressedLength > 0);
            return entry.Length > entry.CompressedLength * ServerSnapshotValidator.MaxCompressionRatio;
        }
    }

    private static void ReplaceManifestJson(string archivePath, Func<ServerSnapshotManifest, ServerSnapshotManifest> mutate)
    {
        ServerSnapshotManifest manifest = ReadManifest(archivePath);
        manifest = mutate(manifest);
        InjectRawManifestBytes(
            archivePath,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(manifest.ToJson()));
    }

    private static ServerSnapshotManifest ReadManifest(string archivePath)
    {
        using (ZipArchive archive = ZipFile.OpenRead(archivePath))
        {
            ZipArchiveEntry entry = archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath)
                ?? archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath.Replace('/', '\\'));
            using (StreamReader reader = new StreamReader(entry.Open()))
            {
                string json = reader.ReadToEnd();
                Assert.True(ServerSnapshotManifest.TryParse(json, out ServerSnapshotManifest manifest, out _));
                return manifest;
            }
        }
    }

    private static void InjectRawManifestBytes(string archivePath, byte[] payload)
    {
        using (FileStream stream = new FileStream(archivePath, FileMode.Open, FileAccess.ReadWrite))
        using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Update))
        {
            ZipArchiveEntry existing = archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath)
                ?? archive.GetEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath.Replace('/', '\\'));
            existing?.Delete();
            ZipArchiveEntry replacement = archive.CreateEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath);
            using (Stream entryStream = replacement.Open())
            {
                entryStream.Write(payload, 0, payload.Length);
            }
        }
    }

    private C3Fixture CreateFixture(ServerBackupLifecycleGate gate = null)
    {
        C3Fixture fixture = new C3Fixture(CreateTestSettings(), gate);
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

    private sealed class C3Fixture : IDisposable
    {
        public C3Fixture(BotSettings settings, ServerBackupLifecycleGate gate = null)
        {
            Gate = gate ?? new ServerBackupLifecycleGate();
            Settings = settings.ServerBackupSettings;
            SourceRoot = CreateUniquePath("c3-source-");
            BackupDirectory = CreateUniquePath("c3-backup-");
            settings.ServerBackupSettings.BackupDirectory = BackupDirectory;
            Application.BotSettings = settings;
            ResetSources();
            SourceRoots = CreateSourceRoots(SourceRoot);
        }

        public ServerBackupLifecycleGate Gate { get; }
        public ServerBackupSettings Settings { get; }
        public Dictionary<string, string> SourceRoots { get; }
        public string BackupDirectory { get; }
        public string SourceRoot { get; }
        public ServerSnapshotIdentity LastIdentity { get; private set; }

        public ServerBackupCoordinator CreateCoordinator()
        {
            return new ServerBackupCoordinator(Gate, () => false, () => Settings, () => SourceRoots);
        }

        public ServerSnapshotManifest CreateTemporarySnapshot()
        {
            DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
            string timestampToken = ServerSnapshotNaming.CreateTimestampToken(timestampUtc);
            string tempPath = Path.Combine(BackupDirectory, timestampToken + ServerSnapshotNaming.IncompleteSuffix);
            return new ServerSnapshotCreator().CreateTemporarySnapshot(
                SourceRoots,
                tempPath,
                ServerSnapshotNaming.BuildSnapshotId(timestampToken),
                timestampUtc,
                CancellationToken.None);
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

        private void ResetSources()
        {
            Directory.CreateDirectory(SourceRoot);
            foreach (string path in CreateSourceRoots(SourceRoot).Values)
                Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(SourceRoot, "db", "db.txt"), "db");
            File.WriteAllText(Path.Combine(SourceRoot, "server", "server.txt"), "server");
            File.WriteAllText(Path.Combine(SourceRoot, "Lua", "init.lua"), "lua");
            File.WriteAllText(Path.Combine(SourceRoot, "Saves", "save.bin"), "save");
            Directory.CreateDirectory(BackupDirectory);
        }

        private static Dictionary<string, string> CreateSourceRoots(string sourceRoot)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ServerSnapshotLogicalRoots.Database, Path.Combine(sourceRoot, "db") },
                { ServerSnapshotLogicalRoots.Server, Path.Combine(sourceRoot, "server") },
                { ServerSnapshotLogicalRoots.Lua, Path.Combine(sourceRoot, "Lua") },
                { ServerSnapshotLogicalRoots.Saves, Path.Combine(sourceRoot, "Saves") }
            };
        }

        public void Dispose()
        {
            if (Directory.Exists(SourceRoot)) Directory.Delete(SourceRoot, true);
            if (Directory.Exists(BackupDirectory)) Directory.Delete(BackupDirectory, true);
        }
    }
}
