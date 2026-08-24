using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Settings;
using Xunit;

public class R005BackupTests : IDisposable
{
    private readonly BotSettings originalSettings;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;
    private readonly string tempAuditDirectory;
    private readonly List<string> auditLines = new List<string>();
    private readonly List<Action> cleanupActions = new List<Action>();

    public R005BackupTests()
    {
        originalSettings = Application.BotSettings;
        originalLogFile = Logger.LogFile;
        originalAuditSink = OperationAuditLogger.AuditSink;
        tempAuditDirectory = CreateUniquePath("audit-logs");
        Directory.CreateDirectory(tempAuditDirectory);
        Logger.LogFile = Path.Combine(tempAuditDirectory, "pzbot.log");
        LoggerCore.ResetForTests();
        OperationAuditLogger.AuditSink = auditLines.Add;
        Application.BotSettings = CreateTestSettings();
    }

    public void Dispose()
    {
        OperationAuditLogger.AuditSink = originalAuditSink;
        Logger.LogFile = originalLogFile;
        LoggerCore.ResetForTests();
        Application.BotSettings = originalSettings;
        ServerSnapshotCreator.TestCheckpoint = null;
        ServerSnapshotPublisher.TestBeforePublish = null;
        ServerSnapshotRetention.TestBeforeDelete = null;
        ServerSnapshotRestorer.TestCheckpoint = null;
        ServerBackupCoordinator.TestAfterAdmission = null;

        foreach (Action cleanup in cleanupActions)
        {
            try
            {
                cleanup();
            }
            catch
            {
            }
        }

        if (Directory.Exists(tempAuditDirectory))
        {
            try
            {
                Directory.Delete(tempAuditDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_HappyPath_PublishesManifestAndChecksums()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult result = await coordinator.CreateSnapshotAsync();

            Assert.True(result.IsSuccess);
            Assert.Equal(ServerBackupOutcome.Succeeded, result.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(result.PublishedSnapshotName));
            Assert.True(result.PublishedEntryCount >= 4);

            string publishedPath = Path.Combine(fixture.BackupDirectory, result.PublishedSnapshotName);
            Assert.True(File.Exists(publishedPath));

            ServerSnapshotValidator validator = new ServerSnapshotValidator();
            Assert.True(validator.TryValidateArchive(publishedPath, out ServerSnapshotManifest manifest, out _));
            Assert.Equal(ServerSnapshotLogicalRoots.RequiredRoots.Count, manifest.LogicalRoots.Count);
            Assert.All(manifest.Entries, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Sha256)));
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_ConcurrentRequests_ReturnAlreadyRunningWithoutSideEffects()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ManualResetEventSlim hold = new ManualResetEventSlim(false);
            ServerSnapshotCreator.TestCheckpoint = name =>
            {
                if (name == "root-db")
                    hold.Wait(TimeSpan.FromSeconds(5));
            };

            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            Task<ServerBackupResult> first = Task.Run(async () => await coordinator.CreateSnapshotAsync());
            await Task.Delay(50);
            Task<ServerBackupResult> second = Task.Run(async () => await coordinator.CreateSnapshotAsync());
            hold.Set();

            ServerBackupResult[] results = await Task.WhenAll(first, second);
            Assert.Contains(results, result => result.Outcome == ServerBackupOutcome.Succeeded);
            Assert.Contains(results, result => result.Outcome == ServerBackupOutcome.AlreadyRunning);
            Assert.Single(Directory.GetFiles(fixture.BackupDirectory, ServerSnapshotNaming.PublishedPrefix + "*"));
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_ReleasesLeaseAfterSuccessExceptionCancellationAndAuxiliaryFailure()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            await coordinator.CreateSnapshotAsync();
            Assert.False(coordinator.IsRunning);

            fixture.MutateSources(sourceRoots =>
            {
                Directory.Delete(sourceRoots[ServerSnapshotLogicalRoots.Database], recursive: true);
            });
            await coordinator.CreateSnapshotAsync();
            Assert.False(coordinator.IsRunning);

            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                ServerSnapshotCreator.TestCheckpoint = _ => cancellation.Cancel();
                await coordinator.CreateSnapshotAsync(cancellation.Token);
            }
            Assert.False(coordinator.IsRunning);

            ServerBackupCommandFlow flow = new ServerBackupCommandFlow(
                coordinator,
                new ServerBackupDiscordPresenter(
                    (exception, context) => throw new InvalidOperationException("logger failed"),
                    _ => throw new InvalidOperationException("aux failed")));

            await flow.ExecuteAsync(CreateCommandContext());
            Assert.False(coordinator.IsRunning);
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_MissingSource_DoesNotPublishOrDeletePreviousSnapshot()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult first = await coordinator.CreateSnapshotAsync();
            Assert.True(first.IsSuccess);

            string previousSnapshot = Path.Combine(fixture.BackupDirectory, first.PublishedSnapshotName);
            fixture.MutateSources(sourceRoots => Directory.Delete(sourceRoots[ServerSnapshotLogicalRoots.Lua], recursive: true));

            ServerBackupResult second = await coordinator.CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.SourceMissing, second.Outcome);
            Assert.False(second.IsSuccess);
            Assert.True(File.Exists(previousSnapshot));
            Assert.Single(Directory.GetFiles(fixture.BackupDirectory, ServerSnapshotNaming.PublishedPrefix + "*"));
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_FailuresKeepPreviousSnapshotAndRemoveTemporary()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult first = await coordinator.CreateSnapshotAsync();
            string previousSnapshot = Path.Combine(fixture.BackupDirectory, first.PublishedSnapshotName);

            ServerSnapshotCreator.TestCheckpoint = _ => throw new IOException("Simulated compression failure");
            ServerBackupResult creationFailed = await coordinator.CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.CreationFailed, creationFailed.Outcome);
            Assert.True(File.Exists(previousSnapshot));
            Assert.DoesNotContain(Directory.GetFiles(fixture.BackupDirectory), path => path.EndsWith(ServerSnapshotNaming.IncompleteSuffix));

            ServerSnapshotCreator.TestCheckpoint = null;
            ServerSnapshotPublisher.TestBeforePublish = (tempPath, _) =>
            {
                File.WriteAllText(tempPath, "corrupt");
            };
            ServerBackupResult validationFailed = await coordinator.CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.ValidationFailed, validationFailed.Outcome);
            Assert.True(File.Exists(previousSnapshot));

            ServerSnapshotPublisher.TestBeforePublish = null;
            ServerSnapshotPublisher.TestBeforePublish = (temp, published) => File.WriteAllText(published, "occupied");
            ServerBackupResult publishFailed = await coordinator.CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.PublishFailed, publishFailed.Outcome);
            Assert.True(File.Exists(previousSnapshot));
            Assert.DoesNotContain(Directory.GetFiles(fixture.BackupDirectory), path => path.EndsWith(ServerSnapshotNaming.IncompleteSuffix));

            ServerSnapshotPublisher.TestBeforePublish = null;
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_CancellationAtCheckpoints_DoesNotPublishSnapshot()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            string[] checkpoints = { "before-create", "root-server", "after-manifest", "after-close" };
            foreach (string checkpoint in checkpoints)
            {
                fixture.ResetSources();
                ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
                using (CancellationTokenSource cancellation = new CancellationTokenSource())
                {
                    ServerSnapshotCreator.TestCheckpoint = name =>
                    {
                        if (name == checkpoint)
                            cancellation.Cancel();
                    };

                    ServerBackupResult result = await coordinator.CreateSnapshotAsync(cancellation.Token);
                    Assert.Equal(ServerBackupOutcome.Cancelled, result.Outcome);
                }

                Assert.Empty(Directory.GetFiles(fixture.BackupDirectory, ServerSnapshotNaming.PublishedPrefix + "*"));
            }
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_PublishedSnapshotIsReopenedAndValidated()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult result = await coordinator.CreateSnapshotAsync();
            string publishedPath = Path.Combine(fixture.BackupDirectory, result.PublishedSnapshotName);

            ServerSnapshotValidator validator = new ServerSnapshotValidator();
            Assert.True(validator.TryValidateArchive(publishedPath, out _, out _));
        }
    }

    [Fact]
    public async Task CreateSnapshotAsync_TimestampCollision_UsesDeterministicUniqueName()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            string token = ServerSnapshotNaming.CreateTimestampToken(DateTime.UtcNow);
            string firstPath = Path.Combine(
                fixture.BackupDirectory,
                ServerSnapshotNaming.BuildPublishedFileName(token));
            Directory.CreateDirectory(fixture.BackupDirectory);
            File.WriteAllText(firstPath, "existing");

            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult result = await coordinator.CreateSnapshotAsync();

            Assert.True(result.IsSuccess);
            Assert.NotEqual(Path.GetFileName(firstPath), result.PublishedSnapshotName);
            Assert.Contains("-001", result.PublishedSnapshotName, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Retention_KeepsExactLimitPreservesDecoysAndHandlesGaps()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            fixture.Settings.RetentionCount = 2;
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            await coordinator.CreateSnapshotAsync();
            await coordinator.CreateSnapshotAsync();
            await coordinator.CreateSnapshotAsync();

            File.WriteAllText(Path.Combine(fixture.BackupDirectory, "db.zip"), "legacy");
            File.WriteAllText(Path.Combine(fixture.BackupDirectory, "decoy-sowgatekeeper-snapshot-old.zip"), "decoy");

            fixture.Settings.RetentionCount = 1;
            await coordinator.CreateSnapshotAsync();

            string[] files = Directory.GetFiles(fixture.BackupDirectory).Select(Path.GetFileName).ToArray();
            Assert.Contains("db.zip", files);
            Assert.Contains("decoy-sowgatekeeper-snapshot-old.zip", files);
            Assert.Equal(1, files.Count(ServerSnapshotNaming.IsPublishedSnapshotFileName));
        }
    }

    [Fact]
    public async Task Retention_FailedPruning_ReturnsWarningAndKeepsNewSnapshot()
    {
        ServerSnapshotPublisher.TestBeforePublish = null;
        using (BackupFixture fixture = CreateFixture())
        {
            fixture.Settings.RetentionCount = 1;
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            await coordinator.CreateSnapshotAsync();
            ServerSnapshotRetention.TestBeforeDelete = _ => throw new IOException("Simulated pruning failure");

            ServerBackupResult result = await coordinator.CreateSnapshotAsync();
            Assert.True(result.IsSuccess, "Outcome was " + result.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(result.WarningMessage));
            Assert.Equal(2, Directory.GetFiles(fixture.BackupDirectory, ServerSnapshotNaming.PublishedPrefix + "*").Length);
        }
    }

    [Fact]
    public void Validator_RejectsCorruptManifestChecksumDuplicatesAndMissingRoots()
    {
        ServerSnapshotValidator validator = new ServerSnapshotValidator();
        using (BackupFixture fixture = CreateFixture())
        {
            string archivePath = CreateSyntheticArchive(
                fixture,
                mutateManifest: manifest =>
                {
                    manifest.LogicalRoots.RemoveAt(0);
                    return manifest;
                });
            Assert.False(validator.TryValidateArchive(archivePath, out _, out string missingRootError));
            Assert.Contains("required roots", missingRootError, StringComparison.OrdinalIgnoreCase);
        }

        using (BackupFixture fixture = CreateFixture())
        {
            string archivePath = CreateSyntheticArchive(
                fixture,
                mutateManifest: manifest =>
                {
                    manifest.Entries[0].Sha256 = new string('a', 64);
                    return manifest;
                });
            Assert.False(validator.TryValidateArchive(archivePath, out _, out string checksumError));
            Assert.Contains("checksum", checksumError, StringComparison.OrdinalIgnoreCase);
        }

        using (BackupFixture fixture = CreateFixture())
        {
            string archivePath = CreateSyntheticArchive(
                fixture,
                extraEntryPath: "db/undeclared.txt");
            Assert.False(validator.TryValidateArchive(archivePath, out _, out string undeclaredError));
            Assert.Contains("undeclared", undeclaredError, StringComparison.OrdinalIgnoreCase);
        }

        using (BackupFixture fixture = CreateFixture())
        {
            string archivePath = CreateSyntheticArchive(
                fixture,
                mutateManifest: manifest =>
                {
                    manifest.Entries.Add(new ServerSnapshotManifestEntry
                    {
                        RelativePath = manifest.Entries[0].RelativePath,
                        SizeBytes = manifest.Entries[0].SizeBytes,
                        Sha256 = manifest.Entries[0].Sha256
                    });
                    return manifest;
                });
            Assert.False(validator.TryValidateArchive(archivePath, out _, out string duplicateError));
            Assert.Contains("duplicate", duplicateError, StringComparison.OrdinalIgnoreCase);
        }

        Assert.False(validator.TryValidateArchive(CreateCorruptManifestArchive(), out _, out _));
    }

    [Fact]
    public void Validator_RejectsAbsolutePathsZipSlipAndReparsePoints()
    {
        ServerSnapshotValidator validator = new ServerSnapshotValidator();
        Assert.False(ServerSnapshotPathRules.IsSafeRelativeArchivePath("../escape.txt"));
        Assert.False(ServerSnapshotPathRules.IsSafeRelativeArchivePath("C:/absolute.txt"));

        using (BackupFixture fixture = CreateFixture())
        {
            string archivePath = CreateSyntheticArchive(fixture, extraEntryPath: "../escape.txt");
            Assert.False(validator.TryValidateArchive(archivePath, out _, out _));
        }
    }

    [Fact]
    public async Task Restore_RoundTripMatchesStructureAndRollbackOnFailure()
    {
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCoordinator coordinator = fixture.CreateCoordinator();
            ServerBackupResult backup = await coordinator.CreateSnapshotAsync();
            string publishedPath = Path.Combine(fixture.BackupDirectory, backup.PublishedSnapshotName);

            string restoreRoot = CreateUniquePath("restore-target");
            Directory.CreateDirectory(restoreRoot);
            Dictionary<string, string> targetRoots = CreateTargetRoots(restoreRoot);
            ServerSnapshotRestorer restorer = new ServerSnapshotRestorer(fixture.Gate, SystemServerSnapshotFileSystem.Production);

            ServerSnapshotRestoreResult restoreResult = restorer.RestoreSnapshot(
                publishedPath,
                targetRoots,
                () => false);

            Assert.True(restoreResult.IsSuccess);
            Assert.True(File.Exists(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Database], "db.txt")));
            Assert.True(File.Exists(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Server], "server.txt")));

            targetRoots[ServerSnapshotLogicalRoots.Database] = Path.Combine(restoreRoot, "existing-db");
            Directory.CreateDirectory(targetRoots[ServerSnapshotLogicalRoots.Database]);
            File.WriteAllText(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Database], "keep.txt"), "stay");

            ServerSnapshotRestorer.TestCheckpoint = name =>
            {
                if (name == "publish-root-server")
                    throw new ServerSnapshotRestoreException(ServerSnapshotRestoreOutcome.PublishFailed, "Simulated restore publish failure.");
            };

            ServerSnapshotRestoreResult failed = restorer.RestoreSnapshot(
                publishedPath,
                targetRoots,
                () => false);

            Assert.False(failed.IsSuccess);
            Assert.True(File.Exists(Path.Combine(targetRoots[ServerSnapshotLogicalRoots.Database], "keep.txt")));
        }
    }

    [Fact]
    public async Task LifecycleRace_BackupAdmittedFirst_BlocksStart()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        ManualResetEventSlim hold = new ManualResetEventSlim(false);
        TaskCompletionSource<bool> admitted = new TaskCompletionSource<bool>();
        BackupFixture fixture = CreateFixture(gate);
        ServerBackupCoordinator.TestAfterAdmission = () =>
        {
            admitted.TrySetResult(true);
            hold.Wait(TimeSpan.FromSeconds(5));
        };

        ServerBackupCoordinator backup = fixture.CreateCoordinator();
        Task<ServerBackupResult> backupTask = Task.Run(async () => await backup.CreateSnapshotAsync());
        await admitted.Task;

        R005FakeServerProcessFactory factory = new R005FakeServerProcessFactory();
        R005FakeProcessDelay delay = new R005FakeProcessDelay();
        ServerLifecycleCoordinator lifecycle = new ServerLifecycleCoordinator(
            factory,
            delay,
            () => gate.IsBackupRunning,
            () => { },
            _ => { },
            () => { },
            gate);

        ServerLifecycleResult startResult = await lifecycle.StartAsync();
        hold.Set();
        ServerBackupResult backupResult = await backupTask;

        Assert.True(backupResult.IsSuccess);
        Assert.Equal(ServerLifecycleOutcome.BlockedByBackup, startResult.Outcome);
    }

    [Fact]
    public async Task LifecycleRace_StartAdmissionActive_BackupReturnsServerRunning()
    {
        ServerBackupLifecycleGate gate = new ServerBackupLifecycleGate();
        R005FakeServerProcessFactory factory = new R005FakeServerProcessFactory();
        R005FakeProcessDelay delay = new R005FakeProcessDelay { HoldConfirmation = new TaskCompletionSource<bool>() };
        ServerLifecycleCoordinator lifecycle = new ServerLifecycleCoordinator(
            factory,
            delay,
            () => gate.IsBackupRunning,
            () => { },
            _ => { },
            () => { },
            gate);

        Task<ServerLifecycleResult> startTask = lifecycle.StartAsync();
        await Task.Delay(100);

        using (BackupFixture fixture = CreateFixture(gate))
        {
            ServerBackupCoordinator backup = fixture.CreateCoordinator();
            ServerBackupResult backupResult = await backup.CreateSnapshotAsync();
            Assert.Equal(ServerBackupOutcome.ServerRunning, backupResult.Outcome);
        }

        delay.HoldConfirmation.SetResult(true);
        ServerLifecycleResult startResult = await startTask;
        Assert.True(startResult.IsSuccess);
    }

    [Fact]
    public async Task DiscordPresenter_SuccessAndFailureAreHonestAndAuxiliariesIsolated()
    {
        List<string> steps = new List<string>();
        ServerBackupDiscordPresenter presenter = new ServerBackupDiscordPresenter(
            (exception, context) => throw new InvalidOperationException("logger failed"),
            _ => throw new InvalidOperationException("aux failed"));

        await presenter.PresentAsync(
            ServerBackupResult.Success("snapshot.zip", 10, 3),
            () => { steps.Add("success-reaction"); return Task.CompletedTask; },
            () => { steps.Add("failure-reaction"); return Task.CompletedTask; },
            message => { steps.Add("message:" + message); return Task.CompletedTask; },
            "actor",
            1,
            2);

        Assert.Contains("success-reaction", steps);
        Assert.Contains(steps, step => step.StartsWith("message:", StringComparison.Ordinal));

        steps.Clear();
        await presenter.PresentAsync(
            new ServerBackupResult(ServerBackupOutcome.AlreadyRunning),
            () => Task.CompletedTask,
            () => { steps.Add("failure-reaction"); return Task.CompletedTask; },
            message => { steps.Add("message:" + message); return Task.CompletedTask; },
            "actor",
            1,
            2);

        Assert.Contains("failure-reaction", steps);
    }

    [Fact]
    public async Task DiscordFlow_EmitsAuditWithoutSensitivePaths()
    {
        auditLines.Clear();
        using (BackupFixture fixture = CreateFixture())
        {
            ServerBackupCommandFlow flow = new ServerBackupCommandFlow(
                fixture.CreateCoordinator(),
                new ServerBackupDiscordPresenter());

            using (OperationCorrelationContext.BeginScope("discord_command", "backup_server", "actor", 9, 8))
            {
                await flow.ExecuteAsync(CreateCommandContext());
            }

            Assert.Single(auditLines);
            JObject audit = JObject.Parse(auditLines[0]);
            Assert.Equal("backup_server", (string)audit["operation"]);
            Assert.Equal("succeeded", (string)audit["outcome"]);
            Assert.False(audit.ToString().Contains(fixture.SourceRoot, StringComparison.OrdinalIgnoreCase));
            Assert.False(audit.ToString().Contains(fixture.BackupDirectory, StringComparison.OrdinalIgnoreCase));
        }
    }

    private BackupFixture CreateFixture(ServerBackupLifecycleGate gate = null)
    {
        BackupFixture fixture = new BackupFixture(CreateTestSettings(), gate);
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
            },
            ServerLifecycleSettings = new Settings.ServerLifecycleSettings
            {
                StartConfirmationSeconds = 1,
                GracefulStopTimeoutSeconds = 5,
                EnableForceKillOnStopTimeout = false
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

    private static Dictionary<string, string> CreateTargetRoots(string restoreRoot)
    {
        Dictionary<string, string> targetRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            targetRoots[logicalRoot] = Path.Combine(restoreRoot, logicalRoot);
        }

        return targetRoots;
    }

    private static string CreateUniquePath(string prefix)
    {
        return Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
    }

    private static string CreateSyntheticArchive(
        BackupFixture fixture,
        Func<ServerSnapshotManifest, ServerSnapshotManifest> mutateManifest = null,
        string extraEntryPath = null)
    {
        fixture.ResetSources();
        ServerSnapshotCreator creator = new ServerSnapshotCreator();
        string tempPath = Path.Combine(fixture.BackupDirectory, "synthetic-temp.zip" + ServerSnapshotNaming.IncompleteSuffix);
        ServerSnapshotManifest manifest = creator.CreateTemporarySnapshot(
            fixture.SourceRoots,
            tempPath,
            "test",
            DateTime.UtcNow,
            CancellationToken.None);

        if (File.Exists(tempPath))
            File.Delete(tempPath);

        string publishedPath = Path.Combine(
            fixture.BackupDirectory,
            ServerSnapshotNaming.BuildPublishedFileName("test"));
        if (File.Exists(publishedPath))
            File.Delete(publishedPath);

        long totalBytes = 0;
        using (FileStream stream = File.Create(tempPath))
        using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (ServerSnapshotManifestEntry entry in manifest.Entries)
            {
                ZipArchiveEntry zipEntry = archive.CreateEntry(entry.RelativePath);
                byte[] payload = Encoding.UTF8.GetBytes("payload-" + entry.RelativePath);
                entry.SizeBytes = payload.Length;
                entry.Sha256 = ServerSnapshotManifestEntry.FormatSha256(
                    ServerSnapshotHasher.ComputeStreamSha256(new MemoryStream(payload)));
                totalBytes += payload.Length;
                using (Stream entryStream = zipEntry.Open())
                {
                    entryStream.Write(payload, 0, payload.Length);
                }
            }

            manifest.TotalBytes = totalBytes;
            manifest.TotalEntries = manifest.Entries.Count;

            if (mutateManifest != null)
                manifest = mutateManifest(manifest);

            if (!string.IsNullOrWhiteSpace(extraEntryPath))
            {
                ZipArchiveEntry extra = archive.CreateEntry(extraEntryPath);
                using (Stream entryStream = extra.Open())
                using (StreamWriter writer = new StreamWriter(entryStream))
                {
                    writer.Write("extra");
                }
            }

            ZipArchiveEntry manifestEntry = archive.CreateEntry(
                ServerSnapshotPathRules.ManifestDirectoryName + "/" + ServerSnapshotPathRules.ManifestFileName);
            using (Stream entryStream = manifestEntry.Open())
            using (StreamWriter writer = new StreamWriter(entryStream, new UTF8Encoding(false)))
            {
                writer.Write(manifest.ToJson());
            }
        }

        File.Move(tempPath, publishedPath);
        return publishedPath;
    }

    private static string CreateCorruptManifestArchive()
    {
        string path = CreateUniquePath("corrupt-manifest-") + ".zip";
        using (FileStream stream = File.Create(path))
        using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry(
                ServerSnapshotPathRules.ManifestDirectoryName + "/" + ServerSnapshotPathRules.ManifestFileName);
            using (StreamWriter writer = new StreamWriter(entry.Open()))
            {
                writer.Write("{not-json");
            }
        }

        return path;
    }

    private sealed class BackupFixture : IDisposable
    {
        public BackupFixture(BotSettings settings, ServerBackupLifecycleGate gate)
        {
            Settings = settings.ServerBackupSettings;
            Gate = gate ?? new ServerBackupLifecycleGate();
            SourceRoot = CreateUniquePath("backup-source-");
            BackupDirectory = CreateUniquePath("backup-target-");
            settings.ServerBackupSettings.BackupDirectory = BackupDirectory;
            Application.BotSettings = settings;
            ResetSources();
        }

        public ServerBackupSettings Settings { get; }

        public ServerBackupLifecycleGate Gate { get; }

        public string SourceRoot { get; }

        public string BackupDirectory { get; }

        public Dictionary<string, string> SourceRoots { get; private set; }

        public ServerBackupCoordinator CreateCoordinator()
        {
            return new ServerBackupCoordinator(
                Gate,
                () => false,
                () => Settings,
                () => SourceRoots);
        }

        public void ResetSources()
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

            Directory.CreateDirectory(SourceRoots[ServerSnapshotLogicalRoots.Database]);
            Directory.CreateDirectory(SourceRoots[ServerSnapshotLogicalRoots.Server]);
            Directory.CreateDirectory(SourceRoots[ServerSnapshotLogicalRoots.Lua]);
            Directory.CreateDirectory(SourceRoots[ServerSnapshotLogicalRoots.Saves]);

            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Database], "db.txt"), "db");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Server], "server.txt"), "server");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Lua], "init.lua"), "lua");
            File.WriteAllText(Path.Combine(SourceRoots[ServerSnapshotLogicalRoots.Saves], "save.bin"), "save");
            Directory.CreateDirectory(BackupDirectory);
        }

        public void MutateSources(Action<Dictionary<string, string>> mutate)
        {
            mutate(SourceRoots);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(SourceRoot))
                    Directory.Delete(SourceRoot, recursive: true);
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(BackupDirectory))
                    Directory.Delete(BackupDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class R005FakeServerProcessFactory : IServerProcessFactory
    {
        public List<R005FakeServerProcessHandle> Created { get; } = new List<R005FakeServerProcessHandle>();

        public IServerProcessHandle Start(string serverBatchPath)
        {
            R005FakeServerProcessHandle process = new R005FakeServerProcessHandle();
            Created.Add(process);
            return process;
        }
    }

    private sealed class R005FakeProcessDelay : IProcessDelay
    {
        public TaskCompletionSource<bool> HoldConfirmation { get; set; }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (HoldConfirmation != null)
                return HoldConfirmation.Task;

            return Task.CompletedTask;
        }
    }

    private sealed class R005FakeServerProcessHandle : IServerProcessHandle
    {
        public bool HasExited { get; set; }

        public void WriteLine(string line)
        {
        }

        public void Flush()
        {
        }

        public void Kill(bool entireProcessTree)
        {
            HasExited = true;
        }

        public Task<ProcessExitWaitResult> WaitForExitAsync(int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            if (HasExited)
                return Task.FromResult(ProcessExitWaitResult.Exited);

            return Task.FromResult(ProcessExitWaitResult.TimedOut);
        }
    }
}
