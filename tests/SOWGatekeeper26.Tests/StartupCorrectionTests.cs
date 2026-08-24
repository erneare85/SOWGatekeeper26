using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;
using Newtonsoft.Json;
using Settings;
using Xunit;

public class StartupCorrectionTests : IDisposable
{
    private const string TestToken = "TEST_SECRET_TOKEN_DO_NOT_LEAK_12345";
    private const string SensitiveJsonValue = "SUPER_SECRET_JSON_VALUE_98765";
    private readonly string tempDirectory;
    private readonly string originalWorkingDirectory;
    private readonly Action<string, string, string, string> originalTechnicalLogSink;

    public StartupCorrectionTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-c1-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalWorkingDirectory = Directory.GetCurrentDirectory();
        originalTechnicalLogSink = StartupSafeLogger.TechnicalLogSink;
    }

    public void Dispose()
    {
        StartupSafeLogger.TechnicalLogSink = originalTechnicalLogSink;
        Directory.SetCurrentDirectory(originalWorkingDirectory);
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    private static string StandardServerBatContent()
    {
        return "@echo off\r\n.\\jre64\\bin\\java.exe -Xms2g -Xmx2g -Djava.awt.headless=true zomboid.steam\r\n";
    }

    private BotSettings CreateValidSettings()
    {
        return new BotSettings
        {
            GuildId = 100,
            CommandChannelId = 200,
            LogChannelId = 300,
            PublicChannelId = 400,
            ServerScheduleSettings = new ServerScheduleSettings
            {
                ServerRestartScheduleType = "interval",
                ServerRestartSchedule = Convert.ToUInt32(TimeSpan.FromHours(6).TotalMilliseconds)
            }
        };
    }

    [Fact]
    public void ServerBat_StandardBatchWithoutUserHome_UsesProfileFallback()
    {
        string fallback = Path.Combine(tempDirectory, "Zomboid") + "\\";
        Directory.CreateDirectory(fallback.TrimEnd('\\'));

        File.WriteAllText(Path.Combine(tempDirectory, "server.bat"), StandardServerBatContent());
        ServerBatValidationResult result = new ServerBatValidator(() => fallback).Validate(Path.Combine(tempDirectory, "server.bat"));

        Assert.True(result.IsValid);
        Assert.Equal(fallback, result.ResolvedBasePath);
    }

    [Fact]
    public void ServerBat_InvalidOverride_IsFatalWithoutFallback()
    {
        string fallback = Path.Combine(tempDirectory, "Zomboid") + "\\";
        Directory.CreateDirectory(fallback.TrimEnd('\\'));
        File.WriteAllText(
            Path.Combine(tempDirectory, "server.bat"),
            "@echo off\r\n.\\jre64\\bin\\java.exe -Duser.home= -Xms2g zomboid.steam\r\n");

        ServerBatValidationResult result = new ServerBatValidator(() => fallback).Validate(Path.Combine(tempDirectory, "server.bat"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.user_home_invalid");
    }

    [Fact]
    public void ServerBat_AmbiguousOverrides_IsFatal()
    {
        string fallback = Path.Combine(tempDirectory, "Zomboid") + "\\";
        Directory.CreateDirectory(fallback.TrimEnd('\\'));
        string homeA = Path.Combine(tempDirectory, "homeA");
        string homeB = Path.Combine(tempDirectory, "homeB");
        Directory.CreateDirectory(Path.Combine(homeA, "Zomboid"));
        Directory.CreateDirectory(Path.Combine(homeB, "Zomboid"));

        StringBuilder builder = new StringBuilder();
        builder.AppendLine("@echo off");
        builder.AppendLine($@".\jre64\bin\java.exe -Duser.home=""{homeA}"" -Xms2g zomboid.steam");
        builder.AppendLine($@".\jre64\bin\java.exe -Duser.home=""{homeB}"" -Xms2g zomboid.steam");
        File.WriteAllText(Path.Combine(tempDirectory, "server.bat"), builder.ToString());

        ServerBatValidationResult result = new ServerBatValidator(() => fallback).Validate(Path.Combine(tempDirectory, "server.bat"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.user_home_ambiguous");
    }

    [Fact]
    public void ServerBat_NoJavaInvocation_IsFatal()
    {
        File.WriteAllText(Path.Combine(tempDirectory, "server.bat"), "@echo off\r\necho no java here\r\n");
        ServerBatValidationResult result = new ServerBatValidator(() => Path.Combine(tempDirectory, "Zomboid") + "\\")
            .Validate(Path.Combine(tempDirectory, "server.bat"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.no_java_invocation");
    }

    [Fact]
    public void BotSettingsLoader_CreatesDefaultsAtRequestedPathOnly()
    {
        string settingsPath = Path.Combine(tempDirectory, "nested", "custom.conf");
        Directory.SetCurrentDirectory(tempDirectory);

        BotSettingsLoadResult result = new BotSettingsLoader().Load(settingsPath);

        Assert.True(result.CreatedDefaults);
        Assert.True(File.Exists(settingsPath));
        Assert.False(File.Exists(Path.Combine(tempDirectory, "pzdiscordbot.conf")));
        Assert.False(File.Exists(Path.Combine(originalWorkingDirectory, "pzdiscordbot.conf")));

        BotSettings parsed = JsonConvert.DeserializeObject<BotSettings>(File.ReadAllText(settingsPath));
        Assert.NotNull(parsed);
        Assert.True(new BotSettingsValidator().RequiresSetup(parsed));
    }

    [Theory]
    [InlineData("3:00")]
    [InlineData("24:00")]
    [InlineData("03:00:00")]
    public void BotSettingsValidator_RejectsNonStrictScheduleTimes(string time)
    {
        BotSettings settings = CreateValidSettings();
        settings.ServerScheduleSettings.ServerRestartScheduleType = "time";
        settings.ServerScheduleSettings.ServerRestartTimes = new List<string> { time };

        IReadOnlyList<StartupDiagnostic> diagnostics = new BotSettingsValidator().Validate(settings);
        Assert.Contains(diagnostics, d => d.Code == "settings.restart_time.invalid");
    }

    [Fact]
    public void BotSettingsValidator_AcceptsStrictScheduleTime()
    {
        Assert.True(BotSettingsValidator.TryParseStrictScheduleTime("03:00", out string normalized));
        Assert.Equal("03:00", normalized);
    }

    [Fact]
    public void BotSettingsValidator_EnforcesRestartIntervalMinimum()
    {
        BotSettings settings = CreateValidSettings();
        settings.ServerScheduleSettings.ServerRestartSchedule = Convert.ToUInt32(TimeSpan.FromMinutes(30).TotalMilliseconds);

        IReadOnlyList<StartupDiagnostic> diagnostics = new BotSettingsValidator().Validate(settings);
        Assert.Contains(diagnostics, d => d.Code == "settings.restart_interval.below_minimum");
    }

    [Fact]
    public void LocalizationPathResolver_RejectsTraversalAndAbsolutePaths()
    {
        string localizationDirectory = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(localizationDirectory);

        LocalizationPathResolutionResult parent = LocalizationPathResolver.Resolve(localizationDirectory, "../escape.json");
        LocalizationPathResolutionResult absolute = LocalizationPathResolver.Resolve(localizationDirectory, Path.GetPathRoot(localizationDirectory) + "outside.json");
        LocalizationPathResolutionResult subfolder = LocalizationPathResolver.Resolve(localizationDirectory, "folder/file.json");

        Assert.False(parent.IsSuccess);
        Assert.False(absolute.IsSuccess);
        Assert.False(subfolder.IsSuccess);
    }

    [Fact]
    public void LocalizationPreflight_UsesSameValidatedPathAtRuntime()
    {
        string localizationDirectory = Path.Combine(tempDirectory, "localization");
        Directory.CreateDirectory(localizationDirectory);
        string localizationFile = Path.Combine(localizationDirectory, "custom.json");
        File.WriteAllText(localizationFile, "{\"gen_enab_up\":\"Custom\"}");

        BotSettings settings = CreateValidSettings();
        settings.LocalizationInfo = new Localization.LocalizationInfo("Custom", "1.0.0", "desc", "custom.json");
        string settingsPath = Path.Combine(tempDirectory, "settings.conf");
        File.WriteAllText(settingsPath, JsonConvert.SerializeObject(settings));

        StartupPreflightOptions options = new StartupPreflightOptions
        {
            SettingsFilePath = settingsPath,
            ServerBatPath = Path.Combine(tempDirectory, "missing.bat"),
            LocalizationDirectory = localizationDirectory
        };

        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(Path.Combine(tempDirectory, "token.txt"), _ => TestToken, _ => { })),
            new ServerBatValidator(),
            validateServerBat: false);

        StartupPreflightResult result = coordinator.Run(options);
        Assert.Equal(StartupPreflightState.Valid, result.State);
        Assert.Equal(localizationFile, result.ValidatedLocalizationFilePath);

        Application.BotSettings = settings;
        Localization.SetRuntimeLocalizationDirectory(result.LocalizationDirectory);
        Localization.LoadValidatedSelection(result.ValidatedLocalizationFilePath);
        Assert.Equal("Custom", Localization.Get("gen_enab_up"));
    }

    [Fact]
    public void StartupReporter_DoesNotLeakSensitiveExceptionContent()
    {
        StringWriter errorWriter = new StringWriter();
        string originalLogFile = Logger.LogFile;
        string logPath = Path.Combine(tempDirectory, "pzbot.log");
        Logger.LogFile = logPath;
        Console.SetError(errorWriter);

        try
        {
            StartupDiagnostic diagnostic = new StartupDiagnostic(
                StartupDiagnosticCategory.Settings,
                StartupDiagnosticSeverity.Error,
                "settings.json_malformed",
                "SettingsFile",
                "The settings file contains invalid JSON.",
                new JsonException("Secret payload " + SensitiveJsonValue));

            StartupReporter.ReportPreflight(new StartupPreflightResult(
                StartupPreflightState.Fatal,
                StartupExitCode.ConfigurationFatal,
                new[] { diagnostic },
                null,
                null,
                null,
                false,
                null,
                null));

            string consoleOutput = errorWriter.ToString();
            string logOutput = File.Exists(logPath) ? File.ReadAllText(logPath) : string.Empty;
            Assert.DoesNotContain(SensitiveJsonValue, consoleOutput);
            Assert.DoesNotContain(SensitiveJsonValue, logOutput);
        }
        finally
        {
            Logger.LogFile = originalLogFile;
        }
    }

    [Fact]
    public async Task ProductionHost_ReadyHandlerRegisteredBeforeStart()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ControllableReadyWaiter readyWaiter = new ControllableReadyWaiter(signalImmediately: true);
        FakeChannelCheckService channelCheck = new FakeChannelCheckService();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            readyWaiter,
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        await host.RunAsync(CreateOperationalPreflight(), cts.Token);

        int readyHandlerIndex = tracker.Steps.IndexOf("ready_handler_registered");
        int startIndex = tracker.Steps.IndexOf("discord_start_requested");
        int readyIndex = tracker.Steps.IndexOf("discord_ready");
        int schedulerIndex = tracker.Steps.IndexOf("scheduler_started");

        Assert.True(readyHandlerIndex >= 0);
        Assert.True(startIndex > readyHandlerIndex);
        Assert.True(readyIndex > startIndex);
        Assert.True(schedulerIndex > readyIndex);
        Assert.True(readyWaiter.Registered);
    }

    [Fact]
    public async Task ProductionHost_ReadyTimeout_DoesNotStartSchedules()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ControllableReadyWaiter readyWaiter = new ControllableReadyWaiter(signalImmediately: false);
        FakeChannelCheckService channelCheck = new FakeChannelCheckService();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            readyWaiter,
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromMilliseconds(20));

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), CancellationToken.None);

        Assert.Equal((int)StartupExitCode.DiscordReadyTimedOut, exitCode);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
        Assert.False(ApplicationStartupFlags.IsOperational);
    }

    [Fact]
    public async Task ProductionHost_MissingChannelDowngradesToSetupWithoutAvailability()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        FakeChannelCheckService channelCheck = new FakeChannelCheckService
        {
            Result = new ChannelCheckResult(ChannelCheckOutcome.SetupRequired, new[] { "command" })
        };

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        await host.RunAsync(CreateOperationalPreflight(), cts.Token);

        Assert.Contains("setup_mode", tracker.Steps);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
        Assert.Equal(0, channelCheck.AnnounceCalls);
    }

    [Fact]
    public async Task ProductionHost_AvailabilityFailureDoesNotChangeOperationalState()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        FakeChannelCheckService channelCheck = new FakeChannelCheckService
        {
            AnnounceResult = false
        };

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            channelCheck,
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        await host.RunAsync(CreateOperationalPreflight(), cts.Token);

        Assert.Contains("operational_mode", tracker.Steps);
        Assert.Contains("scheduler_started", tracker.Steps);
        Assert.Equal(1, channelCheck.AnnounceCalls);
        Assert.DoesNotContain("availability_announced", tracker.Steps);
    }

    [Fact]
    public async Task ProductionHost_AuthFailureWithLoggerFailureStillReturnsDiscordExitCode()
    {
        StartupSafeLogger.TechnicalLogSink = (_, _, _, _) => throw new InvalidOperationException("logger failed");

        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(shouldFail: true),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService());

        int exitCode = await host.RunAsync(CreateOperationalPreflight(), CancellationToken.None);
        Assert.Equal((int)StartupExitCode.DiscordAuthenticationFailed, exitCode);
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

internal sealed class ControllableReadyWaiter : IDiscordReadyWaiter
{
    private readonly bool signalImmediately;
    private TaskCompletionSource<DiscordReadyWaitOutcome> readySource;
    private DiscordSocketClient registeredClient;
    private Func<Task> readyHandler;
    private int readySignaled;

    public ControllableReadyWaiter(bool signalImmediately)
    {
        this.signalImmediately = signalImmediately;
    }

    public bool Registered { get; private set; }

    public bool Unregistered { get; private set; }

    public void Register(DiscordSocketClient client)
    {
        Registered = true;
        Unregistered = false;
        registeredClient = client;
        readySource = new TaskCompletionSource<DiscordReadyWaitOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        readyHandler = () =>
        {
            if (Interlocked.Exchange(ref readySignaled, 1) != 0)
                return Task.CompletedTask;

            readySource.TrySetResult(DiscordReadyWaitOutcome.Ready);
            return Task.CompletedTask;
        };

        client.Ready += readyHandler;
        if (signalImmediately)
            readySource.TrySetResult(DiscordReadyWaitOutcome.Ready);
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

internal sealed class FakeChannelCheckService : IChannelCheckService
{
    public ChannelCheckResult Result { get; set; } = new ChannelCheckResult(ChannelCheckOutcome.Complete);

    public bool AnnounceResult { get; set; } = true;

    public int AnnounceCalls { get; private set; }

    public Task<ChannelCheckResult> CheckChannelsAsync()
    {
        return Task.FromResult(Result);
    }

    public Task<bool> TryAnnounceOperationalAvailabilityAsync()
    {
        AnnounceCalls++;
        return Task.FromResult(AnnounceResult);
    }
}
