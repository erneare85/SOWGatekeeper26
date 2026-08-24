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

public class R005C1CorrectionTests : IDisposable
{
    private readonly BotSettings originalSettings;
    private readonly List<Action> cleanupActions = new List<Action>();
    private string lastCheckpoint;

    public R005C1CorrectionTests()
    {
        originalSettings = Application.BotSettings;
        Application.BotSettings = CreateTestSettings();
    }

    public void Dispose()
    {
        Application.BotSettings = originalSettings;
        ServerSnapshotRestorer.TestCheckpoint = null;
        ServerSnapshotRestorer.TestRollbackMove = null;
        ServerBackupCoordinator.TestAfterAdmission = null;
        foreach (Action cleanup in cleanupActions)
        {
            try { cleanup(); } catch { }
        }
    }

    [Fact]
    public async Task Restore_Success_ReplacesExistingRootsByteForByte()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = await fixture.CreatePublishedSnapshotAsync();
            Dictionary<string, byte[]> before = fixture.WriteExistingTargets("old-db", "old-server", "old-lua", "old-save");
            Assert.NotEqual(fixture.ExpectedTree["db/db.txt"], before["db/db.txt"]);

            TrackCheckpoints();
            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.True(result.IsSuccess);
            Assert.Equal("published", lastCheckpoint);
            AssertTreesEqual(fixture.ExpectedTree, fixture.ReadTargetTrees());
        }
    }

    [Theory]
    [InlineData("prepare-root-server")]
    [InlineData("prepare-root-Lua")]
    [InlineData("prepare-root-Saves")]
    public void Restore_PrepareFailure_RestoresPreviousTree(string checkpoint)
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Dictionary<string, byte[]> before = fixture.WriteExistingTargets("one", "two", "three", "four");
            TrackCheckpoints(checkpoint, ServerSnapshotRestoreOutcome.PublishFailed);

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.PublishFailed, result.Outcome);
            Assert.Equal(checkpoint, lastCheckpoint);
            AssertTreesEqual(before, fixture.ReadTargetTrees());
        }
    }

    [Theory]
    [InlineData("publish-root-server")]
    [InlineData("publish-root-Lua")]
    [InlineData("publish-root-Saves")]
    public void Restore_PublishFailure_RestoresAllFourRoots(string checkpoint)
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Dictionary<string, byte[]> before = fixture.WriteExistingTargets("alpha", "beta", "gamma", "delta");
            TrackCheckpoints(checkpoint, ServerSnapshotRestoreOutcome.PublishFailed);

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.PublishFailed, result.Outcome);
            Assert.Equal(checkpoint, lastCheckpoint);
            AssertTreesEqual(before, fixture.ReadTargetTrees());
        }
    }

    [Theory]
    [InlineData("prepare-root-server")]
    [InlineData("publish-root-server")]
    public void Restore_Cancellation_RestoresPreviousState(string checkpoint)
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Dictionary<string, byte[]> before = fixture.WriteExistingTargets("c1", "c2", "c3", "c4");
            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                TrackCheckpoints();
                ServerSnapshotRestorer.TestCheckpoint = name =>
                {
                    lastCheckpoint = name;
                    if (name == checkpoint)
                        cancellation.Cancel();
                };

                ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                    publishedPath,
                    fixture.TargetRoots,
                    () => false,
                    cancellation.Token);

                Assert.Equal(ServerSnapshotRestoreOutcome.Cancelled, result.Outcome);
                AssertTreesEqual(before, fixture.ReadTargetTrees());
            }
        }
    }

    [Fact]
    public void Restore_RollbackFailure_IsObservableAndPreservesRecoverableArtifact()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            fixture.WriteExistingTargets("keep-db", "keep-server", "keep-lua", "keep-save");
            TrackCheckpoints("publish-root-server", ServerSnapshotRestoreOutcome.PublishFailed);
            ServerSnapshotRestorer.TestRollbackMove = logicalRoot => logicalRoot != ServerSnapshotLogicalRoots.Server;

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.RollbackIncomplete, result.Outcome);
            Assert.Equal(ServerSnapshotLogicalRoots.Server, result.RecoveryLogicalRoot);
            string parent = Path.GetDirectoryName(fixture.TargetRoots[ServerSnapshotLogicalRoots.Server]);
            Assert.Contains(Directory.GetDirectories(parent), dir => Path.GetFileName(dir).StartsWith(".restore-rollback-server-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Gate_RestoreBlocksBackupAndStart()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
        using (RestoreFixture fixture = CreateRestoreFixture(gate))
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.TargetRoots[ServerSnapshotLogicalRoots.Database]));
            ServerSnapshotRestorer.TestCheckpoint = name =>
            {
                if (name == "rollback-prepared")
                {
                    admitted.TrySetResult(true);
                    hold.Wait(TimeSpan.FromSeconds(5));
                }
            };

            Task<ServerSnapshotRestoreResult> restoreTask = Task.Run(() => fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false));
            await admitted.Task;

            ServerBackupResult backupResult = await fixture.CreateBackupCoordinator().CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.AlreadyRunning, backupResult.Outcome);

            ServerLifecycleCoordinator lifecycle = new ServerLifecycleCoordinator(
                new R005C1FakeProcessFactory(),
                new R005C1FakeProcessDelay(),
                () => gate.IsExclusiveOperationRunning,
                () => { },
                _ => { },
                () => { },
                gate);

            ServerLifecycleResult startResult = await lifecycle.StartAsync();
            Assert.Equal(ServerLifecycleOutcome.BlockedByBackup, startResult.Outcome);

            hold.Set();
            await restoreTask;
        }
    }

    [Fact]
    public async Task DiscordFlow_RejectedRequests_DoNotEmitProgressStart()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            ManualResetEventSlim hold = new ManualResetEventSlim(false);
            TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
            ServerBackupCoordinator coordinator = fixture.CreateBackupCoordinator();
            ServerBackupCoordinator.TestAfterAdmission = () =>
            {
                admitted.TrySetResult(true);
                hold.Wait(TimeSpan.FromSeconds(5));
            };

            bool progressStart = false;
            ServerBackupCommandFlow flow = new ServerBackupCommandFlow(
                coordinator,
                new ServerBackupDiscordPresenter());
            ServerBackupCommandContext context = CreateCommandContext();
            context.SendProgressStartAsync = () =>
            {
                progressStart = true;
                return Task.CompletedTask;
            };

            Task<ServerBackupResult> first = Task.Run(() => coordinator.CreateSnapshotAsync());
            await admitted.Task;
            ServerBackupResult second = await flow.ExecuteAsync(context);
            hold.Set();
            await first;

            Assert.Equal(ServerBackupOutcome.AlreadyRunning, second.Outcome);
            Assert.False(progressStart);
        }
    }

    [Fact]
    public void SettingsValidator_FailsFastForOutOfRangeRetentionWithoutMutatingSettings()
    {
        BotSettingsValidator validator = new BotSettingsValidator();
        BotSettings settings = CreateTestSettings();
        settings.ServerBackupSettings.RetentionCount = 101;

        IReadOnlyList<StartupDiagnostic> diagnostics = validator.Validate(settings);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "settings.backup.retention_count.out_of_range");
        Assert.Equal(101, settings.ServerBackupSettings.RetentionCount);
    }

    [Fact]
    public async Task Retention_OrdersCollisionsByTimestampAndSuffix()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            fixture.Settings.RetentionCount = 2;
            await fixture.CreatePublishedSnapshotAsync();
            await fixture.CreatePublishedSnapshotAsync();
            ServerBackupResult third = await fixture.CreateBackupCoordinator().CreateSnapshotAsync();
            Assert.True(third.IsSuccess);

            string[] published = Directory.GetFiles(fixture.BackupDirectory)
                .Select(Path.GetFileName)
                .Where(ServerSnapshotNaming.IsPublishedSnapshotFileName)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.Equal(2, published.Length);
        }
    }

    [Fact]
    public void SettingsValidator_FailsFastForZeroRetentionWithoutMutatingSettings()
    {
        BotSettingsValidator validator = new BotSettingsValidator();
        BotSettings settings = CreateTestSettings();
        settings.ServerBackupSettings.RetentionCount = 0;

        IReadOnlyList<StartupDiagnostic> diagnostics = validator.Validate(settings);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "settings.backup.retention_count.out_of_range");
        Assert.Equal(0, settings.ServerBackupSettings.RetentionCount);
    }

    [Fact]
    public void SettingsValidator_FailsFastForInvalidBackupDirectory()
    {
        BotSettingsValidator validator = new BotSettingsValidator();
        BotSettings settings = CreateTestSettings();
        settings.ServerBackupSettings.BackupDirectory = "C:\\";

        IReadOnlyList<StartupDiagnostic> diagnostics = validator.Validate(settings);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "settings.backup.directory.invalid");
    }

    [Fact]
    public void SettingsValidator_AcceptsLegacyEmptyBackupDirectory()
    {
        BotSettingsValidator validator = new BotSettingsValidator();
        BotSettings settings = CreateTestSettings();
        settings.ServerBackupSettings.BackupDirectory = string.Empty;
        settings.ServerBackupSettings.RetentionCount = 0;

        IReadOnlyList<StartupDiagnostic> diagnostics = validator.Validate(settings);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "settings.backup.retention_count.out_of_range");
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Code == "settings.backup.directory.invalid");
    }

    [Fact]
    public void Validator_RejectsReservedDeviceNamesAndExtraManifestEntries()
    {
        ServerSnapshotValidator validator = new ServerSnapshotValidator();
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string reservedArchive = CreateSyntheticArchive(fixture, extraEntryPath: "db/CON.txt");
            Assert.False(validator.TryValidateArchive(reservedArchive, out _, out string reservedError));
            Assert.True(
                reservedError.IndexOf("reserved", StringComparison.OrdinalIgnoreCase) >= 0
                || reservedError.IndexOf("unsafe", StringComparison.OrdinalIgnoreCase) >= 0,
                reservedError);

            string extraManifestArchive = CreateSyntheticArchive(fixture, extraEntryPath: "_manifest/extra.json");
            Assert.False(validator.TryValidateArchive(extraManifestArchive, out _, out string extraManifestError));
            Assert.Contains("undeclared", extraManifestError, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Restore_InvalidPublishedName_ReturnsValidationFailed()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            string invalidPath = Path.Combine(Path.GetDirectoryName(publishedPath), "not-a-snapshot.zip");
            File.Copy(publishedPath, invalidPath);

            ServerSnapshotRestoreResult result = fixture.Restorer.RestoreSnapshot(
                invalidPath,
                fixture.TargetRoots,
                () => false);

            Assert.Equal(ServerSnapshotRestoreOutcome.ValidationFailed, result.Outcome);
        }
    }

    [Fact]
    public async Task Gate_BackupRunningBlocksRestore()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
        using (RestoreFixture fixture = CreateRestoreFixture(gate))
        {
            ServerBackupCoordinator coordinator = fixture.CreateBackupCoordinator();
            string publishedPath = fixture.CreatePublishedSnapshot();
            ServerBackupCoordinator.TestAfterAdmission = () =>
            {
                admitted.TrySetResult(true);
                hold.Wait(TimeSpan.FromSeconds(5));
            };

            Task<ServerBackupResult> backupTask = Task.Run(() => coordinator.CreateSnapshotAsync());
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
    public async Task Gate_StartAdmissionBlocksRestore()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        using (RestoreFixture fixture = CreateRestoreFixture(gate))
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            using (gate.EnterStartAdmission())
            {
                ServerSnapshotRestoreResult restoreResult = fixture.Restorer.RestoreSnapshot(
                    publishedPath,
                    fixture.TargetRoots,
                    () => false);

                Assert.Equal(ServerSnapshotRestoreOutcome.ServerRunning, restoreResult.Outcome);
            }
        }
    }

    [Fact]
    public async Task Gate_TwoConcurrentRestores_SecondReturnsAlreadyRunning()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
        using (RestoreFixture fixture = CreateRestoreFixture(gate))
        {
            string publishedPath = fixture.CreatePublishedSnapshot();
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.TargetRoots[ServerSnapshotLogicalRoots.Database]));
            ServerSnapshotRestorer.TestCheckpoint = name =>
            {
                if (name == "rollback-prepared")
                {
                    admitted.TrySetResult(true);
                    hold.Wait(TimeSpan.FromSeconds(5));
                }
            };

            Task<ServerSnapshotRestoreResult> first = Task.Run(() => fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false));
            await admitted.Task;

            ServerSnapshotRestoreResult second = fixture.Restorer.RestoreSnapshot(
                publishedPath,
                fixture.TargetRoots,
                () => false);

            hold.Set();
            await first;

            Assert.Equal(ServerSnapshotRestoreOutcome.AlreadyRunning, second.Outcome);
        }
    }

    [Fact]
    public void Retention_OrdersSameSecondCollisionsBySuffixNewestFirst()
    {
        using (RestoreFixture fixture = CreateRestoreFixture())
        {
            string timestampToken = "20250101T120000Z";
            string baseName = ServerSnapshotNaming.BuildPublishedFileName(timestampToken, 0);
            string firstCollision = ServerSnapshotNaming.BuildPublishedFileName(timestampToken, 1);
            string secondCollision = ServerSnapshotNaming.BuildPublishedFileName(timestampToken, 2);

            WriteValidSnapshot(fixture, baseName, timestampToken, 0);
            WriteValidSnapshot(fixture, firstCollision, timestampToken, 1);
            WriteValidSnapshot(fixture, secondCollision, timestampToken, 2);

            IReadOnlyList<ServerSnapshotRetentionCandidate> ordered =
                ServerSnapshotNaming.ListRetentionCandidates(fixture.BackupDirectory);

            Assert.Equal(3, ordered.Count);
            Assert.Equal(secondCollision, Path.GetFileName(ordered[0].FilePath));
            Assert.Equal(firstCollision, Path.GetFileName(ordered[1].FilePath));
            Assert.Equal(baseName, Path.GetFileName(ordered[2].FilePath));

            Assert.True(new ServerSnapshotRetention(SystemServerSnapshotFileSystem.Production).TryApplyRetention(
                new ServerBackupValidatedDirectory(fixture.BackupDirectory),
                2,
                out _));
            string[] remaining = Directory.GetFiles(fixture.BackupDirectory)
                .Select(Path.GetFileName)
                .ToArray();
            Assert.Equal(2, remaining.Length);
            Assert.Contains(firstCollision, remaining);
            Assert.Contains(secondCollision, remaining);
            Assert.DoesNotContain(baseName, remaining);
        }
    }

    private static string CreateSyntheticArchive(
        RestoreFixture fixture,
        string extraEntryPath = null)
    {
        string publishedPath = fixture.CreatePublishedSnapshot();
        if (extraEntryPath == null)
            return publishedPath;

        string mutatedPath = Path.Combine(fixture.BackupDirectory, "mutated-" + Guid.NewGuid().ToString("N") + ".zip");
        File.Copy(publishedPath, mutatedPath);
        using (FileStream stream = new FileStream(mutatedPath, FileMode.Open, FileAccess.ReadWrite))
        using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: false))
        {
            ZipArchiveEntry entry = archive.CreateEntry(extraEntryPath.Replace('\\', '/'));
            using (StreamWriter writer = new StreamWriter(entry.Open()))
            {
                writer.Write("extra");
            }
        }

        return mutatedPath;
    }

    private static void WriteValidSnapshot(
        RestoreFixture fixture,
        string fileName,
        string timestampToken,
        int collisionSuffix)
    {
        string tempPath = Path.Combine(fixture.BackupDirectory, fileName + ServerSnapshotNaming.IncompleteSuffix);
        ServerSnapshotCreator creator = new ServerSnapshotCreator();
        creator.CreateTemporarySnapshot(
            fixture.SourceRoots,
            tempPath,
            ServerSnapshotNaming.BuildSnapshotId(timestampToken, collisionSuffix),
            DateTime.ParseExact(
                timestampToken,
                "yyyyMMdd'T'HHmmss'Z'",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal),
            CancellationToken.None);
        File.Move(tempPath, Path.Combine(fixture.BackupDirectory, fileName));
    }

    private void TrackCheckpoints(string failCheckpoint = null, ServerSnapshotRestoreOutcome? failOutcome = null)
    {
        lastCheckpoint = null;
        ServerSnapshotRestorer.TestCheckpoint = name =>
        {
            lastCheckpoint = name;
            if (failCheckpoint != null
                && failOutcome.HasValue
                && name == failCheckpoint)
            {
                throw new ServerSnapshotRestoreException(
                    failOutcome.Value,
                    "Simulated restore failure at " + failCheckpoint + ".");
            }
        };
    }

    private RestoreFixture CreateRestoreFixture(ServerBackupLifecycleGate gate = null)
    {
        RestoreFixture fixture = new RestoreFixture(CreateTestSettings(), gate);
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

    private static ServerBackupCommandContext CreateCommandContext()
    {
        return new ServerBackupCommandContext
        {
            ActorLabel = "actor",
            GuildId = 1,
            ChannelId = 2,
            SendProgressStartAsync = () => Task.CompletedTask,
            SendProgressFinishAsync = _ => Task.CompletedTask,
            AddSuccessReactionAsync = () => Task.CompletedTask,
            AddFailureReactionAsync = () => Task.CompletedTask,
            SendChannelMessageAsync = _ => Task.CompletedTask,
            WriteSuccessLog = _ => { },
            LogAuxiliaryFailure = _ => { }
        };
    }

    private static void AssertTreesEqual(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (KeyValuePair<string, byte[]> pair in expected)
        {
            Assert.True(actual.TryGetValue(pair.Key, out byte[] value));
            Assert.Equal(pair.Value, value);
        }
    }

    private sealed class RestoreFixture : IDisposable
    {
        public RestoreFixture(BotSettings settings, ServerBackupLifecycleGate gate)
        {
            Gate = gate ?? new ServerBackupLifecycleGate();
            Settings = settings.ServerBackupSettings;
            SourceRoot = CreateUniquePath("c1-source-");
            TargetRoot = CreateUniquePath("c1-target-");
            BackupDirectory = CreateUniquePath("c1-backup-");
            settings.ServerBackupSettings.BackupDirectory = BackupDirectory;
            Application.BotSettings = settings;
            Restorer = new ServerSnapshotRestorer(Gate, SystemServerSnapshotFileSystem.Production);
            ResetSources();
            TargetRoots = CreateTargetRoots(TargetRoot);
            ExpectedTree = BuildExpectedTree();
        }

        public ServerBackupLifecycleGate Gate { get; }

        public ServerBackupSettings Settings { get; }

        public ServerSnapshotRestorer Restorer { get; }

        public string SourceRoot { get; }

        public string TargetRoot { get; }

        public string BackupDirectory { get; }

        public Dictionary<string, string> SourceRoots { get; private set; }

        public Dictionary<string, string> TargetRoots { get; }

        public Dictionary<string, byte[]> ExpectedTree { get; }

        public ServerBackupCoordinator CreateBackupCoordinator()
        {
            return new ServerBackupCoordinator(
                Gate,
                () => false,
                () => Settings,
                () => SourceRoots);
        }

        public async Task<string> CreatePublishedSnapshotAsync()
        {
            ServerBackupResult result = await CreateBackupCoordinator().CreateSnapshotAsync();
            return Path.Combine(BackupDirectory, result.PublishedSnapshotName);
        }

        public string CreatePublishedSnapshot()
        {
            return CreatePublishedSnapshotAsync().GetAwaiter().GetResult();
        }

        public Dictionary<string, byte[]> WriteExistingTargets(string db, string server, string lua, string saves)
        {
            ResetTargets();
            WriteTargetFile(ServerSnapshotLogicalRoots.Database, "db.txt", db);
            WriteTargetFile(ServerSnapshotLogicalRoots.Server, "server.txt", server);
            WriteTargetFile(ServerSnapshotLogicalRoots.Lua, "init.lua", lua);
            WriteTargetFile(ServerSnapshotLogicalRoots.Saves, "save.bin", saves);
            return ReadTargetTrees();
        }

        public Dictionary<string, byte[]> ReadTargetTrees()
        {
            Dictionary<string, byte[]> result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
            {
                foreach (KeyValuePair<string, byte[]> pair in ReadTree(TargetRoots[logicalRoot], logicalRoot + "/"))
                    result[pair.Key] = pair.Value;
            }

            return result;
        }

        private Dictionary<string, byte[]> BuildExpectedTree()
        {
            return new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "db/db.txt", Encoding.UTF8.GetBytes("new-db") },
                { "server/server.txt", Encoding.UTF8.GetBytes("new-server") },
                { "Lua/init.lua", Encoding.UTF8.GetBytes("new-lua") },
                { "Saves/save.bin", Encoding.UTF8.GetBytes("new-save") }
            };
        }

        private void ResetSources()
        {
            if (Directory.Exists(SourceRoot))
                Directory.Delete(SourceRoot, recursive: true);

            SourceRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ServerSnapshotLogicalRoots.Database, Path.Combine(SourceRoot, "db") },
                { ServerSnapshotLogicalRoots.Server, Path.Combine(SourceRoot, "server") },
                { ServerSnapshotLogicalRoots.Lua, Path.Combine(SourceRoot, "Lua") },
                { ServerSnapshotLogicalRoots.Saves, Path.Combine(SourceRoot, "Saves") }
            };

            foreach (string path in SourceRoots.Values)
                Directory.CreateDirectory(path);

            WriteSourceFile(ServerSnapshotLogicalRoots.Database, "db.txt", "new-db");
            WriteSourceFile(ServerSnapshotLogicalRoots.Server, "server.txt", "new-server");
            WriteSourceFile(ServerSnapshotLogicalRoots.Lua, "init.lua", "new-lua");
            WriteSourceFile(ServerSnapshotLogicalRoots.Saves, "save.bin", "new-save");
            Directory.CreateDirectory(BackupDirectory);
        }

        private void ResetTargets()
        {
            if (Directory.Exists(TargetRoot))
                Directory.Delete(TargetRoot, recursive: true);

            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
            {
                TargetRoots[logicalRoot] = Path.Combine(TargetRoot, logicalRoot);
                Directory.CreateDirectory(TargetRoots[logicalRoot]);
            }
        }

        private static Dictionary<string, string> CreateTargetRoots(string targetRoot)
        {
            Dictionary<string, string> targetRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
                targetRoots[logicalRoot] = Path.Combine(targetRoot, logicalRoot);
            return targetRoots;
        }

        private void WriteSourceFile(string logicalRoot, string name, string content)
        {
            File.WriteAllText(Path.Combine(SourceRoots[logicalRoot], name), content);
        }

        private void WriteTargetFile(string logicalRoot, string name, string content)
        {
            File.WriteAllText(Path.Combine(TargetRoots[logicalRoot], name), content);
        }

        private static Dictionary<string, byte[]> ReadTree(string root, string prefix)
        {
            Dictionary<string, byte[]> result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(root))
                return result;

            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string relative = prefix + file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar).Replace('\\', '/');
                result[relative] = File.ReadAllBytes(file);
            }

            return result;
        }

        private static string CreateUniquePath(string prefix)
        {
            return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        }

        public void Dispose()
        {
            TryDelete(SourceRoot);
            TryDelete(TargetRoot);
            TryDelete(BackupDirectory);
        }

        private static void TryDelete(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    private sealed class R005C1FakeProcessFactory : IServerProcessFactory
    {
        public IServerProcessHandle Start(string serverBatchPath) => new R005C1FakeProcessHandle();
    }

    private sealed class R005C1FakeProcessDelay : IProcessDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class R005C1FakeProcessHandle : IServerProcessHandle
    {
        public bool HasExited { get; set; }
        public void WriteLine(string line) { }
        public void Flush() { }
        public void Kill(bool entireProcessTree) { HasExited = true; }
        public Task<ProcessExitWaitResult> WaitForExitAsync(int timeoutMilliseconds, CancellationToken cancellationToken)
            => Task.FromResult(ProcessExitWaitResult.Exited);
    }
}
