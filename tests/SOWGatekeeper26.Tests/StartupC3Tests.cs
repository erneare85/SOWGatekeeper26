using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Discord.Commands;
using Discord.WebSocket;
using Xunit;

public class StartupC3Tests : IDisposable
{
    private readonly string tempDirectory;
    private readonly Func<Assembly, IServiceProvider, Task> originalAddModulesHook;
    private readonly DiscordSocketClient originalClient;
    private readonly CommandHandler originalCommandHandler;

    public StartupC3Tests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-c3-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalAddModulesHook = CommandHandler.AddModulesHook;
        originalClient = Application.Client;
        originalCommandHandler = Application.CommandHandler;
    }

    public void Dispose()
    {
        CommandHandler.AddModulesHook = originalAddModulesHook;
        Application.Client = originalClient;
        Application.CommandHandler = originalCommandHandler;
        Application.CommandHandler?.Teardown();
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    [Fact]
    public async Task ProductionReadyWaiter_Ready_ReturnsReadyUnregistersAndReleasesWaitInfrastructure()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        DiscordSocketClient client = new DiscordSocketClient();
        waiter.Register(client);
        Assert.True(waiter.IsReadyHandlerRegistered);

        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.Ready, result.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_Timeout_ReturnsTimedOutAndReleasesWaitInfrastructure()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());

        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromMilliseconds(30), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.TimedOut, result.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_Cancellation_ReturnsCancelledNotTimedOut()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());
        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.Cancel();

        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(2), cts.Token);

        Assert.Equal(DiscordReadyWaitOutcome.Cancelled, result.Outcome);
        Assert.NotEqual(DiscordReadyWaitOutcome.TimedOut, result.Outcome);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_TechnicalFailure_PreservesException()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());
        InvalidOperationException expected = new InvalidOperationException("ready fault");
        waiter.SimulateReadyFaultForTests(expected);

        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.TechnicalFailure, result.Outcome);
        Assert.Same(expected, result.TechnicalException);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_DuplicateReadySignals_ProduceSingleTransition()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());
        waiter.SimulateDuplicateReadyForTests();

        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.Ready, result.Outcome);
    }

    [Fact]
    public async Task ProductionReadyWaiter_WaitWithoutRegister_ReturnsTechnicalFailure()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        DiscordReadyWaitResult result = await waiter.WaitForReadyAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None);
        Assert.Equal(DiscordReadyWaitOutcome.TechnicalFailure, result.Outcome);
    }

    [Fact]
    public async Task CommandHandler_SetupFailure_RevertsHandlerSubscriptions()
    {
        DiscordSocketClient client = new DiscordSocketClient();
        CommandService commands = new CommandService();
        CommandHandler handler = new CommandHandler(client, commands, null);
        CommandHandler.AddModulesHook = (_, _) => throw new InvalidOperationException("module registration failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SetupAsync());

        Assert.False(handler.HandlersAttached);
        Assert.Equal(1, handler.HandlerAttachCount);
        Assert.Equal(1, handler.HandlerDetachCount);
    }

    [Fact]
    public async Task CommandHandler_Teardown_IsIdempotentAndDetachesPipeline()
    {
        DiscordSocketClient client = new DiscordSocketClient();
        CommandService commands = new CommandService();
        CommandHandler handler = new CommandHandler(client, commands, null);
        CommandHandler.AddModulesHook = (_, _) => Task.CompletedTask;

        await handler.SetupAsync();
        Assert.True(handler.HandlersAttached);

        handler.Teardown();
        handler.Teardown();

        Assert.False(handler.HandlersAttached);
        Assert.Equal(1, handler.HandlerDetachCount);
    }

    [Fact]
    public async Task CommandHandler_TwoSequentialCycles_DoNotAccumulateAttachments()
    {
        DiscordSocketClient client = new DiscordSocketClient();
        CommandService commands = new CommandService();
        CommandHandler handler = new CommandHandler(client, commands, null);
        CommandHandler.AddModulesHook = (_, _) => Task.CompletedTask;

        await handler.SetupAsync();
        handler.Teardown();
        await handler.SetupAsync();
        await handler.SetupAsync();

        Assert.Equal(2, handler.HandlerAttachCount);
        Assert.Equal(1, handler.HandlerDetachCount);
        Assert.True(handler.HandlersAttached);

        handler.Teardown();
        Assert.False(handler.HandlersAttached);
        Assert.Equal(2, handler.HandlerDetachCount);
    }

    [Fact]
    public async Task CommandHandler_RepeatedSetupWithoutTeardown_AttachesOnlyOnce()
    {
        DiscordSocketClient client = new DiscordSocketClient();
        CommandService commands = new CommandService();
        CommandHandler handler = new CommandHandler(client, commands, null);
        CommandHandler.AddModulesHook = (_, _) => Task.CompletedTask;

        await handler.SetupAsync();
        await handler.SetupAsync();

        Assert.Equal(1, handler.HandlerAttachCount);
        Assert.True(handler.HandlersAttached);
    }

    [Fact]
    public async Task ProductionHost_Cleanup_TeardownsCommandPipeline()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService(),
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(50);
        await host.RunAsync(CreateOperationalPreflight(), cts.Token);

        Assert.False(Application.CommandHandler.HandlersAttached);
        Assert.True(Application.CommandHandler.HandlerDetachCount >= 1);
    }

    [Fact]
    public void LocalizationInspector_RejectsRootReparsePoint()
    {
        string root = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "custom.json");
        File.WriteAllText(file, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector(path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.ReparsePoint | FileAttributes.Directory
                : File.GetAttributes(path));

        bool safe = inspector.IsSafeReadableFile(root, file, out StartupDiagnostic diagnostic);

        Assert.False(safe);
        Assert.Equal("localization.root_reparse_point", diagnostic.Code);
    }

    [Fact]
    public void LocalizationInspector_RejectsIntermediateDirectoryReparsePoint()
    {
        string root = Path.Combine(tempDirectory, "localization");
        string sub = Path.Combine(root, "nested");
        Directory.CreateDirectory(sub);
        string file = Path.Combine(sub, "custom.json");
        File.WriteAllText(file, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector(path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(sub), StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.ReparsePoint | FileAttributes.Directory
                : File.GetAttributes(path));

        bool safe = inspector.IsSafeReadableFile(root, file, out StartupDiagnostic diagnostic);

        Assert.False(safe);
        Assert.Equal("localization.directory_reparse_point", diagnostic.Code);
    }

    [Fact]
    public void LocalizationInspector_RejectsFinalFileReparsePoint()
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
    public void LocalizationInspector_InspectionFailure_IsFailClosed()
    {
        string root = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "custom.json");
        File.WriteAllText(file, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector(_ => throw new IOException("inspection denied"));
        bool safe = inspector.IsSafeReadableFile(root, file, out StartupDiagnostic diagnostic);

        Assert.False(safe);
        Assert.Equal("localization.file_inspection_failed", diagnostic.Code);
    }

    [Fact]
    public void LocalizationInspector_AcceptsRegularChain()
    {
        string root = Path.Combine(tempDirectory, "localization");
        string sub = Path.Combine(root, "nested");
        Directory.CreateDirectory(sub);
        string file = Path.Combine(sub, "custom.json");
        File.WriteAllText(file, "{}");

        LocalizationFileInspector inspector = new LocalizationFileInspector();
        bool safe = inspector.IsSafeReadableFile(root, file, out StartupDiagnostic diagnostic);

        Assert.True(safe);
        Assert.Null(diagnostic);
    }

    private static StartupPreflightResult CreateOperationalPreflight()
    {
        return new StartupPreflightResult(
            StartupPreflightState.Valid,
            null,
            new StartupDiagnostic[0],
            new Settings.BotSettings
            {
                GuildId = 1,
                CommandChannelId = 2,
                LogChannelId = 3,
                PublicChannelId = 4,
                ServerScheduleSettings = new Settings.ServerScheduleSettings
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
