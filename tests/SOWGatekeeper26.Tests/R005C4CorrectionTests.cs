using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Settings;
using Xunit;

public class R005C4CorrectionTests : IDisposable
{
    private readonly BotSettings originalSettings;
    private readonly List<Action> cleanupActions = new List<Action>();

    public R005C4CorrectionTests()
    {
        originalSettings = Application.BotSettings;
        Application.BotSettings = CreateTestSettings();
    }

    public void Dispose()
    {
        Application.BotSettings = originalSettings;
        ServerSnapshotRestorer.TestCheckpoint = null;
        ServerSnapshotCreator.TestBeforeCopyFile = null;
        ServerSnapshotCreator.TestDuringCopyFile = null;
        ServerSnapshotCreator.TestCheckpoint = null;
        ServerBackupCoordinator.TestAfterAdmission = null;
        ServerBackupCoordinator.TestAfterBackupDirectoryCreated = null;
        ServerBackupCoordinator.TestTryDeleteTemporaryArchive = null;
        ServerSnapshotPublisher.TestBeforePublish = null;
        ServerSnapshotRetention.TestBeforeDelete = null;
        foreach (Action cleanup in cleanupActions)
        {
            try { cleanup(); } catch { }
        }
    }

    [Theory]
    [InlineData("intermediate")]
    [InlineData("parent")]
    public async Task Coordinator_ReparseInBackupChain_ReturnsInvalidConfigurationWithoutLease(string reparseSegment)
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            string reparsePath = reparseSegment == "intermediate"
                ? fixture.IntermediateDirectory
                : fixture.ParentDirectory;
            fileSystem.ReparsePaths.Add(reparsePath);
            int admissions = 0;
            bool progress = false;
            ServerBackupCoordinator.TestAfterAdmission = () => Interlocked.Increment(ref admissions);

            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync(
                onAdmittedAsync: () =>
                {
                    progress = true;
                    return Task.CompletedTask;
                });

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
            Assert.Equal(0, admissions);
            Assert.False(progress);
            Assert.False(fixture.Gate.IsBackupRunning);
            Assert.False(Directory.Exists(fixture.BackupDirectory));
            Assert.Empty(fixture.ListProtectedFiles());
            Assert.Contains(reparsePath, fileSystem.InspectedPaths, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Coordinator_AttributeFailureInBackupChain_PreservesTechnicalExceptionWithoutLease()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            UnauthorizedAccessException expected = new UnauthorizedAccessException("attributes blocked marker");
            fileSystem.AttributeFailures[fixture.IntermediateDirectory] = expected;
            int admissions = 0;
            ServerBackupCoordinator.TestAfterAdmission = () => Interlocked.Increment(ref admissions);

            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
            Assert.Same(expected, result.TechnicalException);
            Assert.Equal(0, admissions);
            Assert.False(fixture.Gate.IsBackupRunning);
            Assert.Empty(fixture.ListProtectedFiles());
        }
    }

    [Fact]
    public async Task Coordinator_NormalChainWithMissingLeaf_AdmittedAndCreatesAfterLease()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            Assert.False(Directory.Exists(fixture.BackupDirectory));

            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();

            Assert.True(result.IsSuccess, result.Outcome.ToString());
            Assert.True(Directory.Exists(fixture.BackupDirectory));
            Assert.Contains(Path.GetFullPath(fixture.IntermediateDirectory), fileSystem.InspectedPaths, StringComparer.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(fixture.BackupDirectory, result.PublishedSnapshotName)));
        }
    }

    [Fact]
    public async Task Coordinator_ReparseAppearsAfterPreValidation_AbortsWithoutPublishing()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            ServerBackupCoordinator.TestAfterBackupDirectoryCreated = () =>
                fileSystem.ReparsePaths.Add(Path.GetFullPath(fixture.BackupDirectory));

            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();

            Assert.Equal(ServerBackupOutcome.CreationFailed, result.Outcome);
            Assert.NotNull(result.TechnicalException);
            Assert.False(Directory.EnumerateFiles(fixture.BackupDirectory, "*.zip").Any());
            Assert.Empty(fixture.ListProtectedFiles());
        }
    }

    [Fact]
    public void Publisher_RejectsUnvalidatedReparseDestinationWithoutMutatingFiles()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            Directory.CreateDirectory(fixture.BackupDirectory);
            fileSystem.ReparsePaths.Add(Path.GetFullPath(fixture.BackupDirectory));
            string tempPath = fixture.CreateTemporaryArchive();
            string decoyPath = Path.Combine(fixture.BackupDirectory, "decoy.zip");
            File.WriteAllText(decoyPath, "keep");

            ServerSnapshotPublishResult result = new ServerSnapshotPublisher(fileSystem).Publish(
                tempPath,
                new ServerBackupValidatedDirectory(fixture.BackupDirectory),
                ServerSnapshotNaming.CreateTimestampToken(DateTime.UtcNow));

            Assert.Equal(ServerSnapshotPublishOutcome.ValidationFailed, result.Outcome);
            Assert.True(File.Exists(tempPath));
            Assert.True(File.Exists(decoyPath));
            Assert.False(Directory.EnumerateFiles(fixture.BackupDirectory, "sowgatekeeper-snapshot-*.zip").Any());
        }
    }

    [Fact]
    public void Retention_RejectsUnvalidatedReparseDestinationWithoutDeletingSnapshots()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            Directory.CreateDirectory(fixture.BackupDirectory);
            string publishedPath = fixture.CreatePublishedSnapshotViaCoordinator();
            string decoyPath = Path.Combine(fixture.BackupDirectory, "legacy-decoy.zip");
            File.WriteAllText(decoyPath, "keep");
            fileSystem.ReparsePaths.Add(Path.GetFullPath(fixture.BackupDirectory));
            int deleteAttempts = 0;
            ServerSnapshotRetention.TestBeforeDelete = _ => Interlocked.Increment(ref deleteAttempts);

            bool applied = new ServerSnapshotRetention(fileSystem).TryApplyRetention(
                new ServerBackupValidatedDirectory(fixture.BackupDirectory),
                1,
                out string warning);

            Assert.False(applied);
            Assert.False(string.IsNullOrWhiteSpace(warning));
            Assert.Equal(0, deleteAttempts);
            Assert.True(File.Exists(publishedPath));
            Assert.True(File.Exists(decoyPath));
        }
    }

    [Fact]
    public async Task Coordinator_RejectsInvalidBackupChainBeforeInspectingLeaf()
    {
        using (C4Fixture fixture = CreateFixture(out ControllableSnapshotFileSystem fileSystem))
        {
            fileSystem.ReparsePaths.Add(fixture.IntermediateDirectory);

            ServerBackupResult result = await fixture.CreateCoordinator().CreateSnapshotAsync();

            Assert.Equal(ServerBackupOutcome.InvalidConfiguration, result.Outcome);
            Assert.DoesNotContain(Path.GetFullPath(fixture.BackupDirectory), fileSystem.InspectedPaths, StringComparer.OrdinalIgnoreCase);
        }
    }

    private C4Fixture CreateFixture(out ControllableSnapshotFileSystem fileSystem)
    {
        fileSystem = new ControllableSnapshotFileSystem();
        C4Fixture fixture = new C4Fixture(CreateTestSettings(), fileSystem);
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

    private sealed class ControllableSnapshotFileSystem : SystemServerSnapshotFileSystem
    {
        public HashSet<string> ReparsePaths { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, Exception> AttributeFailures { get; } =
            new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);

        public List<string> InspectedPaths { get; } = new List<string>();

        protected override void InspectSegment(string path, bool requireDirectory)
        {
            string fullPath = Path.GetFullPath(path);
            InspectedPaths.Add(fullPath);

            if (AttributeFailures.TryGetValue(fullPath, out Exception failure))
                throw failure;

            if (ReparsePaths.Contains(fullPath))
                throw new IOException("Reparse points are not supported.");

            base.InspectSegment(path, requireDirectory);
        }
    }

    private sealed class C4Fixture : IDisposable
    {
        public C4Fixture(BotSettings settings, ControllableSnapshotFileSystem fileSystem)
        {
            FileSystem = fileSystem;
            Gate = new ServerBackupLifecycleGate();
            Settings = settings.ServerBackupSettings;
            ChainRoot = CreateUniquePath("c4-chain-");
            ParentDirectory = Path.Combine(ChainRoot, "parent");
            IntermediateDirectory = Path.Combine(ParentDirectory, "intermediate");
            BackupDirectory = Path.Combine(IntermediateDirectory, "server_backup");
            Directory.CreateDirectory(IntermediateDirectory);
            Settings.BackupDirectory = BackupDirectory;
            settings.ServerBackupSettings.BackupDirectory = BackupDirectory;
            Application.BotSettings = settings;
            SourceRoot = CreateUniquePath("c4-source-");
            SourceRoots = CreateSourceRoots(SourceRoot);
            ResetSources();
        }

        public ControllableSnapshotFileSystem FileSystem { get; }
        public ServerBackupLifecycleGate Gate { get; }
        public ServerBackupSettings Settings { get; }
        public Dictionary<string, string> SourceRoots { get; }
        public string ChainRoot { get; }
        public string ParentDirectory { get; }
        public string IntermediateDirectory { get; }
        public string BackupDirectory { get; }
        public string SourceRoot { get; }

        public ServerBackupCoordinator CreateCoordinator()
        {
            return new ServerBackupCoordinator(
                Gate,
                () => false,
                () => Settings,
                () => SourceRoots,
                fileSystem: FileSystem);
        }

        public string CreateTemporaryArchive()
        {
            DateTime timestampUtc = ServerSnapshotIdentityRules.TruncateToUtcSecond(DateTime.UtcNow);
            string timestampToken = ServerSnapshotNaming.CreateTimestampToken(timestampUtc);
            Directory.CreateDirectory(BackupDirectory);
            string tempPath = Path.Combine(BackupDirectory, timestampToken + ServerSnapshotNaming.IncompleteSuffix);
            new ServerSnapshotCreator(FileSystem).CreateTemporarySnapshot(
                SourceRoots,
                tempPath,
                ServerSnapshotNaming.BuildSnapshotId(timestampToken),
                timestampUtc,
                CancellationToken.None);
            return tempPath;
        }

        public string CreatePublishedSnapshotViaCoordinator()
        {
            ServerBackupResult result = CreateCoordinator().CreateSnapshotAsync().GetAwaiter().GetResult();
            if (!result.IsSuccess)
                throw new InvalidOperationException("Snapshot publish failed: " + result.Outcome);

            return Path.Combine(BackupDirectory, result.PublishedSnapshotName);
        }

        public IEnumerable<string> ListProtectedFiles()
        {
            if (!Directory.Exists(ChainRoot))
                return Array.Empty<string>();

            return Directory.GetFiles(ChainRoot, "*", SearchOption.AllDirectories);
        }

        private void ResetSources()
        {
            Directory.CreateDirectory(SourceRoot);
            foreach (string path in SourceRoots.Values)
                Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt"), "db");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Server], "server.txt"), "server");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Lua], "init.lua"), "lua");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Saves], "save.bin"), "save");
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

        private static string CreateUniquePath(string prefix)
        {
            return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        }

        public void Dispose()
        {
            if (Directory.Exists(SourceRoot))
                Directory.Delete(SourceRoot, true);
            if (Directory.Exists(ChainRoot))
                Directory.Delete(ChainRoot, true);
        }
    }
}
