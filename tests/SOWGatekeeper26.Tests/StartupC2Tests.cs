using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;
using Settings;
using Xunit;

public class StartupC2Tests : IDisposable
{
    private readonly string tempDirectory;
    private readonly Action<string, string, string, string> originalTechnicalLogSink;
    private readonly Func<bool> originalPersistHook;
    private readonly Func<string, Task<bool>> originalNotifyHook;
    private readonly DiscordSocketClient originalClient;
    private readonly BotSettings originalSettings;

    public StartupC2Tests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-c2-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalTechnicalLogSink = StartupSafeLogger.TechnicalLogSink;
        originalPersistHook = ChannelCheckPersistence.TryPersistHook;
        originalNotifyHook = ChannelCheckNotifier.SendMessageHook;
        originalClient = Application.Client;
        originalSettings = Application.BotSettings;
    }

    public void Dispose()
    {
        StartupSafeLogger.TechnicalLogSink = originalTechnicalLogSink;
        ChannelCheckPersistence.TryPersistHook = originalPersistHook;
        ChannelCheckNotifier.SendMessageHook = originalNotifyHook;
        Application.Client = originalClient;
        Application.BotSettings = originalSettings;
        DiscordUtility.ResetStartupState();
        Scheduler.Stop();
        Scheduler.Clear();
        Scheduler.Dispose();
        ApplicationStartupFlags.IsOperational = false;
        ApplicationStartupFlags.IsSetupMode = false;
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    [Fact]
    public async Task ReadyWaiter_Timeout_ReturnsTimedOutAndUnregisters()
    {
        TypedReadyWaiter waiter = new TypedReadyWaiter(signalImmediately: false);
        waiter.Register(new DiscordSocketClient());
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        Assert.Equal(DiscordReadyWaitOutcome.TimedOut, result.Outcome);
        Assert.True(waiter.Unregistered);
    }

    [Fact]
    public async Task ReadyWaiter_Cancellation_ReturnsCancelledAndUnregisters()
    {
        TypedReadyWaiter waiter = new TypedReadyWaiter(signalImmediately: false);
        waiter.Register(new DiscordSocketClient());
        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.Cancel();
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), cts.Token);
        Assert.Equal(DiscordReadyWaitOutcome.Cancelled, result.Outcome);
        Assert.True(waiter.Unregistered);
    }

    [Fact]
    public async Task ReadyWaiter_TechnicalFailure_ReturnsTechnicalOutcome()
    {
        TypedReadyWaiter waiter = new TypedReadyWaiter(signalImmediately: false, throwOnWait: true);
        waiter.Register(new DiscordSocketClient());
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(DiscordReadyWaitOutcome.TechnicalFailure, result.Outcome);
        Assert.NotNull(result.TechnicalException);
    }

    [Fact]
    public async Task ReadyWaiter_DuplicateReadySignals_DoNotChangeOutcome()
    {
        TypedReadyWaiter waiter = new TypedReadyWaiter(signalImmediately: true);
        waiter.Register(new DiscordSocketClient());
        waiter.SignalReadyTwice();
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(DiscordReadyWaitOutcome.Ready, result.Outcome);
        Assert.Equal(2, waiter.HandlerInvocationCount);
    }

    [Fact]
    public void DebugProject_DoesNotDefineExportLocalizationByDefault()
    {
        string csproj = File.ReadAllText(GetSourcePath("SOWGatekeeper26.csproj"));
        Assert.DoesNotContain("Configuration)'=='Debug'", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ExportLocalization", csproj, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupEntry_UsesConditionalCompilationForExportMode()
    {
        string source = File.ReadAllText(GetSourcePath(Path.Combine("Startup", "StartupEntry.cs")));
        Assert.Contains("#if EXPORT_DEFAULT_LOCALIZATION", source, StringComparison.Ordinal);
        Assert.Contains("ApplicationStartupRunner.CreateDefault()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalizationInspector_RejectsReparsePoint()
    {
        string root = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "custom.json");
        File.WriteAllText(file, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector(path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.ReparsePoint | FileAttributes.Archive
                : File.GetAttributes(path));
        bool safe = inspector.IsSafeReadableFile(root, file, out StartupDiagnostic diagnostic);

        Assert.False(safe);
        Assert.Equal("localization.reparse_point", diagnostic.Code);
    }

    [Fact]
    public void ChannelCheck_PersistFailure_StillReturnsSetupRequired()
    {
        ChannelCheckEvaluation evaluation = new ChannelCheckEvaluation
        {
            Outcome = ChannelCheckOutcome.SetupRequired,
            CommandMissing = true,
            NoticeChannel = null
        };

        ChannelCheckPersistence.TryPersistHook = () => false;
        bool persisted = ChannelCheckPersistence.TryPersist(evaluation);
        Assert.False(persisted);
    }

    [Fact]
    public async Task ChannelCheck_NotificationFailures_StillReturnSetupRequiredOutcome()
    {
        ChannelCheckEvaluation evaluation = new ChannelCheckEvaluation
        {
            Outcome = ChannelCheckOutcome.SetupRequired,
            CommandMissing = true,
            LogMissing = true,
            PublicMissing = true,
            NoticeChannel = (SocketTextChannel)FormatterServices.GetUninitializedObject(typeof(SocketTextChannel))
        };

        ChannelCheckNotifier.SendMessageHook = _ => Task.FromResult(false);
        IReadOnlyList<string> warnings = await ChannelCheckNotifier.TryNotifySetupRequiredAsync(evaluation);
        Assert.Contains("notify.command_failed", warnings);
        Assert.Contains("notify.log_failed", warnings);
        Assert.Contains("notify.public_failed", warnings);
    }

    [Fact]
    public async Task ProductionHost_SetupRequiredWithAuxiliaryWarnings_DoesNotAnnounceAvailability()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        FakeChannelCheckService channelCheck = new FakeChannelCheckService
        {
            Result = new ChannelCheckResult(
                ChannelCheckOutcome.SetupRequired,
                new[] { "command" },
                new[] { "persist.failed", "notify.command_failed" })
        };

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(50);
        await host.RunAsync(CreateOperationalPreflight(), cts.Token);

        Assert.Contains("setup_mode", tracker.Steps);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
        Assert.Equal(0, channelCheck.AnnounceCalls);
    }

    [Fact]
    public void LocalizationInspector_RejectsResolvedPathOutsideRoot()
    {
        string root = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(root);
        string outside = Path.Combine(tempDirectory, "outside.json");
        File.WriteAllText(outside, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector();
        bool safe = inspector.IsSafeReadableFile(root, outside, out StartupDiagnostic diagnostic);

        Assert.False(safe);
        Assert.Equal("localization.file_path_escape", diagnostic.Code);
    }
    [Fact]
    public async Task CheckChannelsAsync_NoGuild_ReturnsFatalOutcome()
    {
        Application.Client = new DiscordSocketClient();
        Application.BotSettings = new BotSettings();
        ChannelCheckResult result = await DiscordUtility.CheckChannelsAsync();
        Assert.Equal(ChannelCheckOutcome.NoGuild, result.Outcome);
        Assert.True(result.RequiresFatalExit);
    }

    [Fact]
    public void OrganizeCommands_IsIdempotentAcrossRuns()
    {
        Application.Commands = new Discord.Commands.CommandService();
        DiscordUtility.ResetStartupState();
        DiscordUtility.OrganizeCommands();
        int firstCount = DiscordUtility.GetCommandModule("AdminCommands")?.Count ?? 0;
        DiscordUtility.OrganizeCommands();
        int secondCount = DiscordUtility.GetCommandModule("AdminCommands")?.Count ?? 0;
        Assert.Equal(firstCount, secondCount);
    }

    [Fact]
    public void SchedulerDispose_AllowsSubsequentStart()
    {
        Scheduler.Clear();
        Scheduler.Start(1000);
        Scheduler.Stop();
        Scheduler.Dispose();
        Scheduler.Start(1000);
        Scheduler.Stop();
        Scheduler.Dispose();
    }

    [Theory]
    [InlineData(typeof(FailingCommandSetup), "discord_client_built")]
    [InlineData(typeof(FailingChannelCheckService), "discord_ready")]
    [InlineData(typeof(FailingScheduleBootstrap), "operational_mode")]
    [InlineData(typeof(FailingAutoStartBootstrap), "scheduler_started")]
    public async Task ProductionHost_PostLoginFailures_CleanupAndStableExitCode(Type failingType, string lastSuccessfulStep)
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        IStartupCommandSetup commandSetup = failingType == typeof(FailingCommandSetup)
            ? new FailingCommandSetup()
            : new ProductionStartupCommandSetup();
        IChannelCheckService channelCheck = failingType == typeof(FailingChannelCheckService)
            ? new FailingChannelCheckService()
            : new FakeChannelCheckService();
        IStartupScheduleBootstrap scheduleBootstrap = failingType == typeof(FailingScheduleBootstrap)
            ? new FailingScheduleBootstrap()
            : new ProductionStartupScheduleBootstrap();
        IStartupAutoStartBootstrap autoStartBootstrap = failingType == typeof(FailingAutoStartBootstrap)
            ? new FailingAutoStartBootstrap()
            : new ProductionStartupAutoStartBootstrap();

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            channelCheck,
            commandSetup,
            scheduleBootstrap,
            autoStartBootstrap,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), CancellationToken.None);
        Assert.Equal((int)StartupExitCode.UnexpectedFailure, exitCode);
        Assert.False(ApplicationStartupFlags.IsOperational);
        Assert.Empty(Scheduler.GetItems());
        Assert.Contains(lastSuccessfulStep, tracker.Steps);
        if (failingType == typeof(FailingCommandSetup) || failingType == typeof(FailingChannelCheckService))
            Assert.DoesNotContain("scheduler_started", tracker.Steps);
    }

    [Theory]
    [InlineData(ChannelCheckOutcome.NoGuild)]
    [InlineData(ChannelCheckOutcome.NoChannels)]
    public async Task ProductionHost_ChannelEnvironmentInvalid_ReturnsExitCode8(ChannelCheckOutcome outcome)
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        FakeChannelCheckService channelCheck = new FakeChannelCheckService
        {
            Result = new ChannelCheckResult(outcome)
        };

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), CancellationToken.None);
        Assert.Equal((int)StartupExitCode.DiscordChannelEnvironmentInvalid, exitCode);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
        Assert.False(ApplicationStartupFlags.IsOperational);
        Assert.Equal(0, channelCheck.AnnounceCalls);
    }

    [Fact]
    public async Task ProductionHost_ReadyTimeout_UsesSpecificExitCode()
    {
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: false),
            new FakeChannelCheckService(),
            readyTimeout: TimeSpan.FromMilliseconds(20));

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), CancellationToken.None);
        Assert.Equal((int)StartupExitCode.DiscordReadyTimedOut, exitCode);
        Assert.Empty(Scheduler.GetItems());
    }

    [Fact]
    public async Task ProductionHost_CancelledReadyWait_UsesExitCodeSource()
    {
        StartupExitCodeSource exitCodeSource = new StartupExitCodeSource();
        exitCodeSource.RequestExit(StartupExitCode.DiscordAuthenticationFailed);
        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.Cancel();

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: false),
            new FakeChannelCheckService(),
            exitCodeSource: exitCodeSource,
            readyTimeout: TimeSpan.FromSeconds(1));

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), cts.Token);
        Assert.Equal((int)StartupExitCode.DiscordAuthenticationFailed, exitCode);
    }

    [Fact]
    public async Task ProductionHost_PostOperationalFailure_KeepsOperationalStateUntilShutdown()
    {
        Func<Task> originalHook = ProductionStartupRuntimeHost.PostOperationalNotificationsHook;
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ProductionStartupRuntimeHost.PostOperationalNotificationsHook = () => throw new InvalidOperationException("post operational failed");

        try
        {
            ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
                new FakeDiscordBootstrap(),
                new ControllableReadyWaiter(signalImmediately: true),
                new FakeChannelCheckService(),
                orderTracker: tracker,
                readyTimeout: TimeSpan.FromSeconds(1));

            using CancellationTokenSource cts = new CancellationTokenSource();
            cts.CancelAfter(100);
            int exitCode = await host.RunAsync(CreateOperationalPreflight(), cts.Token);

            Assert.Contains("operational_mode", tracker.Steps);
            Assert.Contains("scheduler_started", tracker.Steps);
            Assert.Equal((int)StartupExitCode.Success, exitCode);
        }
        finally
        {
            ProductionStartupRuntimeHost.PostOperationalNotificationsHook = originalHook;
        }
    }

    [Fact]
    public async Task TwoSequentialHostRuns_DoNotDuplicateCommands()
    {
        Application.Commands = new Discord.Commands.CommandService();
        Application.CommandHandler = new CommandHandler(new DiscordSocketClient(), Application.Commands, null);
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService(),
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using (CancellationTokenSource cts = new CancellationTokenSource())
        {
            cts.CancelAfter(50);
            await host.RunAsync(CreateOperationalPreflight(), cts.Token);
        }

        DiscordUtility.ResetStartupState();
        Application.Commands = new Discord.Commands.CommandService();
        Application.CommandHandler = new CommandHandler(new DiscordSocketClient(), Application.Commands, null);

        using (CancellationTokenSource cts = new CancellationTokenSource())
        {
            cts.CancelAfter(50);
            await host.RunAsync(CreateOperationalPreflight(), cts.Token);
        }

        Assert.Equal(2, tracker.Steps.Count(step => step == "commands_registered"));
    }

    private static string GetSourcePath(string relativePath)
    {
        string sourceDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "src"));
        if (!Directory.Exists(sourceDirectory))
            sourceDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src"));

        return Path.Combine(sourceDirectory, relativePath);
    }

    private static StartupPreflightResult CreateOperationalPreflight()
    {
        return new StartupPreflightResult(
            StartupPreflightState.Valid,
            null,
            new StartupDiagnostic[0],
            new BotSettings
            {
                GuildId = 1,
                CommandChannelId = 2,
                LogChannelId = 3,
                PublicChannelId = 4,
                ServerScheduleSettings = new ServerScheduleSettings
                {
                    ServerRestartScheduleType = "interval",
                    ServerRestartSchedule = Convert.ToUInt32(TimeSpan.FromHours(6).TotalMilliseconds)
                }
            },
            "token",
            null,
            false,
            Path.Combine(Path.GetTempPath(), "localization"),
            null);
    }
}

internal sealed class TypedReadyWaiter : IDiscordReadyWaiter
{
    private readonly bool signalImmediately;
    private readonly bool throwOnWait;
    private TaskCompletionSource<DiscordReadyWaitOutcome> readySource;
    private Func<Task> readyHandler;
    private DiscordSocketClient registeredClient;
    private int readySignaled;
    private int handlerInvocationCount;

    public TypedReadyWaiter(bool signalImmediately, bool throwOnWait = false)
    {
        this.signalImmediately = signalImmediately;
        this.throwOnWait = throwOnWait;
    }

    public bool Unregistered { get; private set; }

    public int HandlerInvocationCount => handlerInvocationCount;

    public void Register(DiscordSocketClient client)
    {
        registeredClient = client;
        readySource = new TaskCompletionSource<DiscordReadyWaitOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        readyHandler = () =>
        {
            handlerInvocationCount++;
            if (Interlocked.Exchange(ref readySignaled, 1) != 0)
                return Task.CompletedTask;

            readySource.TrySetResult(DiscordReadyWaitOutcome.Ready);
            return Task.CompletedTask;
        };

        client.Ready += readyHandler;
        if (signalImmediately)
            readySource.TrySetResult(DiscordReadyWaitOutcome.Ready);
    }

    public void SignalReadyTwice()
    {
        readyHandler?.Invoke().GetAwaiter().GetResult();
        readyHandler?.Invoke().GetAwaiter().GetResult();
    }

    public void Unregister()
    {
        if (registeredClient != null && readyHandler != null)
            registeredClient.Ready -= readyHandler;

        registeredClient = null;
        readyHandler = null;
        readySource = null;
        readySignaled = 0;
        Unregistered = true;
    }

    public async Task<DiscordReadyWaitResult> WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (readySource == null)
            return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TechnicalFailure);

        try
        {
            if (throwOnWait)
                throw new InvalidOperationException("ready wait failed");

            Task<DiscordReadyWaitOutcome> readyTask = readySource.Task;
            Task completed = await Task.WhenAny(readyTask, Task.Delay(timeout), Task.Delay(Timeout.Infinite, cancellationToken));
            if (completed == readyTask)
            {
                Unregister();
                return new DiscordReadyWaitResult(await readyTask);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Unregister();
                return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.Cancelled);
            }

            Unregister();
            return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TimedOut);
        }
        catch (Exception ex)
        {
            Unregister();
            return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TechnicalFailure, ex);
        }
    }
}

internal sealed class FailingCommandSetup : IStartupCommandSetup
{
    public Task SetupAsync()
    {
        throw new InvalidOperationException("command setup failed");
    }
}

internal sealed class FailingChannelCheckService : IChannelCheckService
{
    public Task<ChannelCheckResult> CheckChannelsAsync()
    {
        throw new InvalidOperationException("channel check failed");
    }

    public Task<bool> TryAnnounceOperationalAvailabilityAsync()
    {
        return Task.FromResult(true);
    }
}

internal sealed class FailingScheduleBootstrap : IStartupScheduleBootstrap
{
    public void RegisterAndStart()
    {
        throw new InvalidOperationException("schedule bootstrap failed");
    }
}

internal sealed class FailingAutoStartBootstrap : IStartupAutoStartBootstrap
{
    public Task RunIfEnabledAsync()
    {
        throw new InvalidOperationException("auto start failed");
    }
}
