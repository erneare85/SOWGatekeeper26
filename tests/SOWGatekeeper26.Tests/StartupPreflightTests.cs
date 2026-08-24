using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;
using Newtonsoft.Json;
using Settings;
using Xunit;

public class StartupPreflightCoordinatorTests : IDisposable
{
    private const string TestToken = "TEST_SECRET_TOKEN_DO_NOT_LEAK_12345";
    private readonly string tempDirectory;

    public StartupPreflightCoordinatorTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    private StartupPreflightCoordinator CreateCoordinator(bool validateServerBat = true)
    {
        return new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(CreateTokenSource(TestToken)),
            new ServerBatValidator(),
            validateServerBat);
    }

    private StartupPreflightOptions CreateOptions(string settingsFileName = "pzdiscordbot.conf")
    {
        return new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(tempDirectory, settingsFileName),
            ServerBatPath = Path.Combine(tempDirectory, "server.bat"),
            LocalizationDirectory = Path.Combine(tempDirectory, "localization")
        };
    }

    private static DiscordTokenSource CreateTokenSource(string token)
    {
        return new DiscordTokenSource(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "unused.txt"),
            _ => token,
            _ => { });
    }

    private BotSettings CreateValidSettings()
    {
        return new BotSettings
        {
            GuildId = 100,
            CommandChannelId = 200,
            LogChannelId = 300,
            PublicChannelId = 400
        };
    }

    private void WriteSettings(BotSettings settings, string fileName = "pzdiscordbot.conf")
    {
        File.WriteAllText(Path.Combine(tempDirectory, fileName), JsonConvert.SerializeObject(settings, Formatting.Indented));
    }

    private void WriteServerBat(string userHome, bool includePause = false)
    {
        StringBuilder builder = new StringBuilder();
        builder.AppendLine("@echo off");
        builder.AppendLine($@".\jre64\bin\java.exe -Duser.home=""{userHome}"" -Xms2g -Xmx2g zomboid.steam");
        if (includePause)
            builder.AppendLine("pause");
        File.WriteAllText(Path.Combine(tempDirectory, "server.bat"), builder.ToString());
    }

    private void EnsureZomboidLayout(string userHome)
    {
        Directory.CreateDirectory(Path.Combine(userHome, "Zomboid"));
    }

    [Fact]
    public void Run_ValidSettings_ReturnsValidState()
    {
        WriteSettings(CreateValidSettings());
        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Valid, result.State);
        Assert.Equal(TestToken, result.ResolvedToken);
    }

    [Fact]
    public void Run_MissingServerBat_ReturnsFatalEnvironmentInvalid()
    {
        WriteSettings(CreateValidSettings());
        StartupPreflightResult result = CreateCoordinator().Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Equal(StartupExitCode.EnvironmentInvalid, result.ExitCode);
        Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.missing");
    }

    [Fact]
    public void Run_UnreadableServerBat_ReturnsSafeDiagnostic()
    {
        WriteSettings(CreateValidSettings());
        string batPath = Path.Combine(tempDirectory, "server.bat");
        File.WriteAllText(batPath, "content");
        using (FileStream lockStream = new FileStream(batPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            StartupPreflightResult result = CreateCoordinator().Run(CreateOptions());
            Assert.Equal(StartupPreflightState.Fatal, result.State);
            Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.unreadable");
            Assert.DoesNotContain(TestToken, string.Join(" ", result.Diagnostics.Select(d => d.SafeMessage)));
        }
    }

    [Fact]
    public void Run_ServerBatValidation_DoesNotModifyContentOrTimestamp()
    {
        WriteSettings(CreateValidSettings());
        string userHome = Path.Combine(tempDirectory, "pzhome");
        EnsureZomboidLayout(userHome);
        WriteServerBat(userHome, includePause: true);

        string batPath = Path.Combine(tempDirectory, "server.bat");
        byte[] before = File.ReadAllBytes(batPath);
        DateTime beforeWrite = File.GetLastWriteTimeUtc(batPath);

        ServerBatValidationResult batResult = new ServerBatValidator().Validate(batPath);
        byte[] after = File.ReadAllBytes(batPath);
        DateTime afterWrite = File.GetLastWriteTimeUtc(batPath);

        Assert.True(batResult.PauseFound);
        Assert.Equal(before, after);
        Assert.Equal(beforeWrite, afterWrite);
    }

    [Fact]
    public void Run_ServerBatPause_IsReportedWithoutRemoval()
    {
        WriteSettings(CreateValidSettings());
        string userHome = Path.Combine(tempDirectory, "pzhome");
        EnsureZomboidLayout(userHome);
        WriteServerBat(userHome, includePause: true);

        StartupPreflightResult result = CreateCoordinator().Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Valid, result.State);
        Assert.Contains(result.Diagnostics, d => d.Code == "server_bat.pause_present");
        Assert.Contains("pause", File.ReadAllText(Path.Combine(tempDirectory, "server.bat")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Run_ServerBatQuotedUserHomeWithSpaces_DerivesCanonicalPath()
    {
        WriteSettings(CreateValidSettings());
        string userHome = Path.Combine(tempDirectory, "my pz home");
        EnsureZomboidLayout(userHome);
        WriteServerBat(userHome);

        StartupPreflightResult result = CreateCoordinator().Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Valid, result.State);
        Assert.Equal(Path.Combine(userHome, "Zomboid") + "\\", result.ResolvedBasePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    public void Run_SettingsJsonInvalid_ReturnsConfigurationFatal(string json)
    {
        File.WriteAllText(Path.Combine(tempDirectory, "pzdiscordbot.conf"), json == "null" ? "null" : json);
        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Equal(StartupExitCode.ConfigurationFatal, result.ExitCode);
    }

    [Fact]
    public void Run_NestedNullObjects_IdentifyFields()
    {
        BotSettings settings = CreateValidSettings();
        settings.ServerScheduleSettings = null;
        settings.BotFeatureSettings = null;
        settings.ServerLifecycleSettings = null;
        settings.ServerLogParserSettings = null;
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Contains(result.Diagnostics, d => d.FieldOrComponent == "ServerScheduleSettings");
        Assert.Contains(result.Diagnostics, d => d.FieldOrComponent == "BotFeatureSettings");
        Assert.Contains(result.Diagnostics, d => d.FieldOrComponent == "ServerLifecycleSettings");
        Assert.Contains(result.Diagnostics, d => d.FieldOrComponent == "ServerLogParserSettings");
    }

    [Fact]
    public void Run_InvalidScheduleTypeAndLifecycle_IdentifyFieldAndReason()
    {
        BotSettings settings = CreateValidSettings();
        settings.ServerScheduleSettings.ServerRestartScheduleType = "daily";
        settings.ServerScheduleSettings.ServerRestartSchedule = 0;
        settings.ServerLifecycleSettings.GracefulStopTimeoutSeconds = 0;
        settings.ServerScheduleSettings.WorkshopItemUpdateRestartTimer = Convert.ToUInt32(TimeSpan.FromMinutes(15).TotalMilliseconds);
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Contains(result.Diagnostics, d => d.Code == "settings.restart_schedule_type.invalid");
        Assert.Contains(result.Diagnostics, d => d.Code == "settings.lifecycle.graceful_stop_timeout.out_of_range");
    }

    [Fact]
    public void Run_InitialConfigurationWithZeroIds_ReturnsSetupRequired()
    {
        WriteSettings(new BotSettings());
        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.SetupRequired, result.State);
        Assert.Null(result.ExitCode);
    }

    [Fact]
    public void Run_DuplicateChannelIds_ReturnsSpecificDiagnostic()
    {
        BotSettings settings = CreateValidSettings();
        settings.PublicChannelId = settings.CommandChannelId;
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Contains(result.Diagnostics, d => d.Code == "settings.channel_ids.duplicate");
    }

    [Fact]
    public void Run_MissingToken_ReturnsTokenExitCodeWithoutLeak()
    {
        WriteSettings(CreateValidSettings());
        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(Path.Combine(tempDirectory, "missing.txt"), _ => null, _ => { })),
            new ServerBatValidator(),
            validateServerBat: false);

        StartupPreflightResult result = coordinator.Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Equal(StartupExitCode.TokenMissingOrUnreadable, result.ExitCode);
        Assert.Null(result.ResolvedToken);
        Assert.DoesNotContain(TestToken, string.Join(" ", result.Diagnostics.Select(d => d.SafeMessage)));
    }

    [Fact]
    public void Run_EmptyToken_ReturnsTokenExitCode()
    {
        WriteSettings(CreateValidSettings());
        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(CreateTokenSource("   ")),
            new ServerBatValidator(),
            validateServerBat: false);

        StartupPreflightResult result = coordinator.Run(CreateOptions());
        Assert.Equal(StartupExitCode.TokenMissingOrUnreadable, result.ExitCode);
    }

    [Fact]
    public void Run_TokenReadFailure_ReturnsTokenExitCodeWithoutLeak()
    {
        WriteSettings(CreateValidSettings());
        string tokenPath = Path.Combine(tempDirectory, "bot_token.txt");
        File.WriteAllText(tokenPath, TestToken);
        using (FileStream lockStream = new FileStream(tokenPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
                new BotSettingsLoader(),
                new BotSettingsValidator(),
                new LocalizationStartupValidator(),
                new TokenStartupValidator(new DiscordTokenSource(tokenPath, _ => null, _ => { })),
                new ServerBatValidator(),
                validateServerBat: false);

            StartupPreflightResult result = coordinator.Run(CreateOptions());
            Assert.Equal(StartupExitCode.TokenMissingOrUnreadable, result.ExitCode);
            Assert.DoesNotContain(TestToken, string.Join(" ", result.Diagnostics.Select(d => d.SafeMessage)));
        }
    }

    [Fact]
    public void Run_DefaultLocalizationWorksWithoutNetworkOrFile()
    {
        BotSettings settings = CreateValidSettings();
        settings.LocalizationInfo = null;
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Valid, result.State);
        Assert.Equal("Enabled", Localization.Get("gen_enab_up"));
    }

    [Fact]
    public void Run_CustomLocalizationMissing_ReturnsLocalizationFatal()
    {
        BotSettings settings = CreateValidSettings();
        settings.LocalizationInfo = new Localization.LocalizationInfo("Spanish", "1.0.0", "desc", "missing.json");
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupPreflightState.Fatal, result.State);
        Assert.Equal(StartupExitCode.LocalizationInvalid, result.ExitCode);
    }

    [Fact]
    public void Run_CustomLocalizationCorrupt_ReturnsLocalizationFatal()
    {
        Directory.CreateDirectory(Path.Combine(tempDirectory, "localization"));
        File.WriteAllText(Path.Combine(tempDirectory, "localization", "bad.json"), "{");

        BotSettings settings = CreateValidSettings();
        settings.LocalizationInfo = new Localization.LocalizationInfo("Spanish", "1.0.0", "desc", "bad.json");
        WriteSettings(settings);

        StartupPreflightResult result = CreateCoordinator(validateServerBat: false).Run(CreateOptions());
        Assert.Equal(StartupExitCode.LocalizationInvalid, result.ExitCode);
    }
}

public class ApplicationStartupRunnerTests : IDisposable
{
    private const string TestToken = "TEST_SECRET_TOKEN_DO_NOT_LEAK_12345";
    private readonly string tempDirectory;
    private readonly List<string> hostEvents = new List<string>();

    public ApplicationStartupRunnerTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-runner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    private ApplicationStartupRunner CreateRunner(IStartupRuntimeHost host, StartupPreflightCoordinator coordinator)
    {
        return new ApplicationStartupRunner(coordinator, host, new StartupExitCodeSource());
    }

    private StartupPreflightCoordinator CreatePassingCoordinator()
    {
        return new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(
                Path.Combine(tempDirectory, "unused.txt"),
                _ => TestToken,
                _ => { })),
            new ServerBatValidator(),
            validateServerBat: false);
    }

    private void WriteValidSettings()
    {
        BotSettings settings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4
        };
        File.WriteAllText(Path.Combine(tempDirectory, "pzdiscordbot.conf"), JsonConvert.SerializeObject(settings));
    }

    [Fact]
    public async Task RunAsync_FatalPreflight_DoesNotInvokeRuntimeHost()
    {
        WriteValidSettings();
        RecordingStartupHost host = new RecordingStartupHost(hostEvents);
        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(Path.Combine(tempDirectory, "missing.txt"), _ => null, _ => { })),
            new ServerBatValidator(),
            validateServerBat: false);

        ApplicationStartupRunner runner = CreateRunner(host, coordinator);
        int exitCode = await runner.RunAsync(new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(tempDirectory, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(tempDirectory, "localization")
        });

        Assert.Equal((int)StartupExitCode.TokenMissingOrUnreadable, exitCode);
        Assert.Empty(hostEvents);
    }

    [Fact]
    public async Task RunAsync_ValidPreflight_InvokesRuntimeHost()
    {
        WriteValidSettings();
        RecordingStartupHost host = new RecordingStartupHost(hostEvents);
        ApplicationStartupRunner runner = CreateRunner(host, CreatePassingCoordinator());

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(50);
        int exitCode = await runner.RunAsync(new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(tempDirectory, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(tempDirectory, "localization")
        }, cts.Token);

        Assert.Contains("runtime_started", hostEvents);
        Assert.True(exitCode == (int)StartupExitCode.Success || exitCode == (int)StartupExitCode.DiscordAuthenticationFailed);
    }

    [Fact]
    public async Task RunAsync_UnexpectedHostFailure_ReturnsUnexpectedExitCode()
    {
        WriteValidSettings();
        ThrowingStartupHost host = new ThrowingStartupHost();
        ApplicationStartupRunner runner = CreateRunner(host, CreatePassingCoordinator());

        int exitCode = await runner.RunAsync(new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(tempDirectory, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(tempDirectory, "localization")
        });

        Assert.Equal((int)StartupExitCode.UnexpectedFailure, exitCode);
    }

    [Fact]
    public void RunAsync_FatalOutput_DoesNotContainTestToken()
    {
        StringWriter errorWriter = new StringWriter();
        TextWriter previousError = Console.Error;
        Console.SetError(errorWriter);
        try
        {
            StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
                new BotSettingsLoader(),
                new BotSettingsValidator(),
                new LocalizationStartupValidator(),
                new TokenStartupValidator(new DiscordTokenSource(Path.Combine(tempDirectory, "missing.txt"), _ => TestToken, _ => { })),
                new ServerBatValidator(),
                validateServerBat: false);

            File.WriteAllText(Path.Combine(tempDirectory, "pzdiscordbot.conf"), JsonConvert.SerializeObject(new BotSettings
            {
                GuildId = 1,
                CommandChannelId = 2,
                LogChannelId = 3,
                PublicChannelId = 4,
                ServerScheduleSettings = null
            }));

            StartupPreflightResult result = coordinator.Run(new StartupPreflightOptions
            {
                SettingsFilePath = Path.Combine(tempDirectory, "pzdiscordbot.conf"),
                LocalizationDirectory = Path.Combine(tempDirectory, "localization")
            });

            StartupReporter.ReportPreflight(result);
            string output = errorWriter.ToString();
            Assert.DoesNotContain(TestToken, output);
        }
        finally
        {
            Console.SetError(previousError);
        }
    }
}

public class ProductionStartupRuntimeHostTests
{
    [Fact]
    public async Task RunAsync_ValidState_RecordsReadyBeforeSchedules()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService(),
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        BotSettings settings = new BotSettings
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
        };

        StartupPreflightResult preflight = new StartupPreflightResult(
            StartupPreflightState.Valid,
            null,
            new StartupDiagnostic[0],
            settings,
            "token",
            null,
            false,
            null,
            null);

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(100);
        await host.RunAsync(preflight, cts.Token);

        int readyIndex = tracker.Steps.IndexOf("discord_ready");
        int schedulerIndex = tracker.Steps.IndexOf("scheduler_started");
        Assert.True(readyIndex >= 0);
        Assert.True(schedulerIndex > readyIndex);
        Assert.Contains("operational_mode", tracker.Steps);
    }

    [Fact]
    public async Task RunAsync_SetupRequired_DoesNotStartSchedules()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService(),
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        StartupPreflightResult preflight = new StartupPreflightResult(
            StartupPreflightState.SetupRequired,
            null,
            new StartupDiagnostic[0],
            new BotSettings(),
            "token",
            null,
            true,
            null,
            null);

        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.CancelAfter(50);
        await host.RunAsync(preflight, cts.Token);

        Assert.Contains("setup_mode", tracker.Steps);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
    }

    [Fact]
    public async Task RunAsync_DiscordAuthenticationFailure_ReturnsSpecificExitCode()
    {
        StartupRuntimeOrderTracker tracker = new StartupRuntimeOrderTracker();
        ProductionStartupRuntimeHost host = new ProductionStartupRuntimeHost(
            new FakeDiscordBootstrap(shouldFail: true),
            new ControllableReadyWaiter(signalImmediately: true),
            new FakeChannelCheckService(),
            orderTracker: tracker,
            readyTimeout: TimeSpan.FromSeconds(1));

        StartupPreflightResult preflight = new StartupPreflightResult(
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
            null,
            null);

        int exitCode = await host.RunAsync(preflight, CancellationToken.None);
        Assert.Equal((int)StartupExitCode.DiscordAuthenticationFailed, exitCode);
        Assert.DoesNotContain("scheduler_started", tracker.Steps);
    }
}

public class StartupSafetyTests
{
    [Fact]
    public void StartupSources_DoNotContainAsyncVoid()
    {
        Assembly assembly = typeof(ApplicationStartupRunner).Assembly;
        IEnumerable<MethodInfo> asyncVoidMethods = assembly.GetTypes()
            .Where(t => t.Namespace != null && t.Namespace.StartsWith("System", StringComparison.Ordinal) == false)
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(m => m.ReturnType == typeof(void)
                && m.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false).Any());

        Assert.Empty(asyncVoidMethods.Select(m => m.DeclaringType.FullName + "." + m.Name));
    }

    [Fact]
    public void StartupSources_DoNotUseInfiniteDelayOnErrorPaths()
    {
        string startupDirectory = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "src", "Startup");
        if (!Directory.Exists(startupDirectory))
            startupDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Startup"));

        if (!Directory.Exists(startupDirectory))
            return;

        IEnumerable<string> csharpFiles = Directory.GetFiles(startupDirectory, "*.cs", SearchOption.AllDirectories);
        foreach (string file in csharpFiles)
        {
            string content = File.ReadAllText(file);
            Assert.DoesNotContain("Task.Delay(-1)", content);
        }

        string programPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "src", "Program.cs"));
        if (File.Exists(programPath))
            Assert.DoesNotContain("Task.Delay(-1)", File.ReadAllText(programPath));
    }
}

internal sealed class RecordingStartupHost : IStartupRuntimeHost
{
    private readonly List<string> events;

    public RecordingStartupHost(List<string> events)
    {
        this.events = events;
    }

    public IList<string> Events => events;

    public Task<int> RunAsync(StartupPreflightResult preflight, CancellationToken cancellationToken)
    {
        events.Add("runtime_started");
        return Task.FromResult((int)StartupExitCode.Success);
    }
}

internal sealed class ThrowingStartupHost : IStartupRuntimeHost
{
    public IList<string> Events { get; } = new List<string>();

    public Task<int> RunAsync(StartupPreflightResult preflight, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("simulated startup failure");
    }
}

internal sealed class FakeDiscordBootstrap : IStartupDiscordBootstrap
{
    private readonly bool shouldFail;

    public FakeDiscordBootstrap(bool shouldFail = false)
    {
        this.shouldFail = shouldFail;
    }

    public Task LoginAsync(DiscordSocketClient client, string token, CancellationToken cancellationToken)
    {
        if (shouldFail)
            throw new InvalidOperationException("simulated auth failure");

        return Task.CompletedTask;
    }

    public Task StartAsync(DiscordSocketClient client, CancellationToken cancellationToken)
    {
        if (shouldFail)
            throw new InvalidOperationException("simulated auth failure");

        return Task.CompletedTask;
    }
}
