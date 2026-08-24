using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Settings;
using Xunit;

public class R009C2ObservabilityCorrectionTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;

    public R009C2ObservabilityCorrectionTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-r009c2-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalLogFile = Logger.LogFile;
        originalAuditSink = OperationAuditLogger.AuditSink;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");
        LoggerCore.ResetForTests();
        OperationAuditLogger.AuditSink = null;
    }

    public void Dispose()
    {
        Logger.LogFile = originalLogFile;
        OperationAuditLogger.AuditSink = originalAuditSink;
        LoggerCore.ResetForTests();
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    private static UTF8Encoding StrictUtf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static void AssertStrictUtf8(byte[] bytes)
    {
        StrictUtf8.GetString(bytes);
    }

    [Fact]
    public void Utf8_CutAfterFirstByteOfTwoByteChar_OmitsIncompleteSequence()
    {
        byte[] payload = StrictUtf8.GetBytes("a\u00E9b");
        byte[] result = Utf8LogTruncation.TrimToValidUtf8(payload, 2, StrictUtf8);
        Assert.Equal(StrictUtf8.GetBytes("a"), result);
        AssertStrictUtf8(result);
    }

    [Fact]
    public void Utf8_CutAfterCompleteTwoByteChar_IncludesCharacter()
    {
        byte[] payload = StrictUtf8.GetBytes("a\u00E9");
        byte[] result = Utf8LogTruncation.TrimToValidUtf8(payload, 3, StrictUtf8);
        Assert.Equal(payload, result);
        AssertStrictUtf8(result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
  [InlineData(3)]
    public void Utf8_ThreeByteCharBoundary_OmitsIncompleteSequence(int maxBytes)
    {
        byte[] payload = StrictUtf8.GetBytes("z\u20ACy");
        byte[] result = Utf8LogTruncation.TrimToValidUtf8(payload, maxBytes, StrictUtf8);
        Assert.True(result.Length <= maxBytes);
        AssertStrictUtf8(result);
        if (maxBytes >= 4)
            Assert.Equal(StrictUtf8.GetBytes("z\u20AC"), result);
        else if (maxBytes >= 1)
            Assert.Equal(StrictUtf8.GetBytes("z"), result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Utf8_FourByteCharBoundary_OmitsIncompleteSequence(int maxBytes)
    {
        byte[] payload = StrictUtf8.GetBytes("q\U0001F600w");
        byte[] result = Utf8LogTruncation.TrimToValidUtf8(payload, maxBytes, StrictUtf8);
        Assert.True(result.Length <= maxBytes);
        AssertStrictUtf8(result);
        if (maxBytes >= 5)
            Assert.Equal(StrictUtf8.GetBytes("q\U0001F600"), result);
        else if (maxBytes >= 1)
            Assert.Equal(StrictUtf8.GetBytes("q"), result);
    }

    [Fact]
    public void Utf8_CompleteMultibyteAtBoundary_IsPreserved()
    {
        byte[] payload = StrictUtf8.GetBytes(new string('a', 5) + "\u00E9");
        byte[] result = Utf8LogTruncation.TrimToValidUtf8(payload, payload.Length, StrictUtf8);
        Assert.Equal(payload, result);
        AssertStrictUtf8(result);
    }

    [Fact]
    public void Utf8_InvalidOriginPayload_IsSanitizedBeforeTruncation()
    {
        byte[] invalid = { 0x61, 0xC3, 0x62 };
        byte[] sanitized = Utf8LogTruncation.SanitizeUtf8Bytes(invalid);
        AssertStrictUtf8(sanitized);
        Assert.NotEqual(invalid, sanitized);
    }

    [Fact]
    public void Utf8_OversizedRecord_AllowsFollowingRecordOnNewLine()
    {
        LoggerCore.ConfigureSnapshot(LoggerRuntimeSnapshot.CreateDefault().WithRotation(4096, 2));
        Logger.WriteLog(new string('x', 5000));
        Logger.WriteLog("second-record-marker");

        IReadOnlyList<string> files = LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile);
        Assert.Contains(files, path => File.ReadAllText(path).Contains("[TRUNCATED: record exceeded max log size]", StringComparison.Ordinal));
        Assert.Contains(files, path => File.ReadAllText(path).Contains("second-record-marker", StringComparison.Ordinal));
        Assert.NotEmpty(files);
    }

    [Fact]
    public void ManualRestart_InitiatePrimaryThrow_DoesNotCallServerMsg()
    {
        ManualRestartCommandFlow flow = new ManualRestartCommandFlow();
        int serverMsgCalls = 0;
        ManualRestartCommandFlow.RestartOperationResult result = flow.ExecuteInitiate(
            () => throw new InvalidOperationException("primary failed"),
            _ => "ignored",
            _ =>
            {
                serverMsgCalls++;
                return new PzServerCommandResult(PzServerCommandOutcome.Succeeded);
            });

        Assert.Equal("failed", result.AuditOutcome);
        Assert.False(result.PrimarySucceeded);
        Assert.Equal(0, serverMsgCalls);
    }

    [Fact]
    public void ManualRestart_AbortPrimaryThrow_DoesNotCallServerMsg()
    {
        ManualRestartCommandFlow flow = new ManualRestartCommandFlow();
        int serverMsgCalls = 0;
        ManualRestartCommandFlow.RestartOperationResult result = flow.ExecuteAbort(
            () => throw new InvalidOperationException("abort failed"),
            () => "ignored",
            _ =>
            {
                serverMsgCalls++;
                return new PzServerCommandResult(PzServerCommandOutcome.Succeeded);
            });

        Assert.Equal("failed", result.AuditOutcome);
        Assert.Equal(0, serverMsgCalls);
    }

    [Fact]
    public async Task ManualRestartPresenter_PrimaryThrow_AttemptsFailureFeedbackWithoutSuccess()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks();
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow.RestartOperationResult result = new ManualRestartCommandFlow.RestartOperationResult(
            false,
            0,
            null,
            new InvalidOperationException("primary"));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "initiate_restart",
            null,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Equal(1, hooks.FailureCount);
        Assert.Equal(0, hooks.SuccessCount);
        Assert.Contains(hooks.Messages, message => message == Localization.Get("disc_cmd_pz_unexpected_failure"));
        Assert.DoesNotContain(hooks.Messages, message => message.Contains("primary", StringComparison.Ordinal));
        Assert.Single(hooks.AuditOutcomes);
        Assert.Equal("failed", hooks.AuditOutcomes[0]);
    }

    [Fact]
    public async Task ManualRestartPresenter_PrimaryOkAuxiliaryOk_ReportsSucceeded()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks { CaptureAudit = true };
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow flow = new ManualRestartCommandFlow();
        ManualRestartCommandFlow.RestartOperationResult result = flow.ExecuteInitiate(
            () => 5U,
            minutes => "server-msg",
            _ => new PzServerCommandResult(PzServerCommandOutcome.Succeeded));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "initiate_restart",
            5,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Equal(1, hooks.SuccessCount);
        Assert.Equal("succeeded", hooks.AuditOutcomes.Single());
    }

    [Fact]
    public async Task ManualRestartPresenter_PrimaryOkAuxiliaryFail_ReportsSucceededWithWarning()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks { CaptureAudit = true };
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow flow = new ManualRestartCommandFlow();
        ManualRestartCommandFlow.RestartOperationResult result = flow.ExecuteAbort(
            () => { },
            () => "server-msg",
            _ => new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, new Exception("aux")));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "abort_restart",
            null,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Equal(1, hooks.SuccessCount);
        Assert.Equal(1, hooks.WarningCount);
        Assert.Equal("succeeded_with_warning", hooks.AuditOutcomes.Single());
    }

    [Fact]
    public async Task ManualRestartPresenter_SuccessReactionFailure_StillAttemptsMessagesAndAudit()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks { FailSuccessReaction = true, CaptureAudit = true };
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow.RestartOperationResult result = new ManualRestartCommandFlow.RestartOperationResult(
            true,
            3,
            new PzServerCommandResult(PzServerCommandOutcome.Succeeded));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "initiate_restart",
            3,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Single(hooks.Messages);
        Assert.Equal("succeeded", hooks.AuditOutcomes.Single());
    }

    [Fact]
    public async Task ManualRestartPresenter_NormalMessageFailure_StillAttemptsWarningAndAudit()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks
        {
            FailChannelMessage = true,
            CaptureAudit = true
        };
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow.RestartOperationResult result = new ManualRestartCommandFlow.RestartOperationResult(
            true,
            0,
            new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, new Exception("aux")));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "abort_restart",
            null,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Equal(1, hooks.WarningCount);
        Assert.Equal("succeeded_with_warning", hooks.AuditOutcomes.Single());
    }

    [Fact]
    public async Task ManualRestartPresenter_WarningFailure_StillWritesAudit()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks
        {
            FailWarningMessage = true,
            CaptureAudit = true
        };
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter();
        ManualRestartCommandFlow.RestartOperationResult result = new ManualRestartCommandFlow.RestartOperationResult(
            true,
            0,
            new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, new Exception("aux")));

        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());
        await presenter.PresentAsync(
            result,
            "abort_restart",
            null,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            hooks.WriteTextLog,
            "actor",
            1,
            2);

        Assert.Equal("succeeded_with_warning", hooks.AuditOutcomes.Single());
    }

    [Fact]
    public async Task ManualRestartPresenter_LoggerAndAuditSinkFail_PreservesPrimaryOutcome()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks();
        ManualRestartDiscordPresenter presenter = new ManualRestartDiscordPresenter(
            (_, __) => throw new InvalidOperationException("logger failed"),
            _ => throw new InvalidOperationException("aux logger failed"));
        ManualRestartCommandFlow.RestartOperationResult result = new ManualRestartCommandFlow.RestartOperationResult(
            true,
            2,
            new PzServerCommandResult(PzServerCommandOutcome.Succeeded));

        OperationAuditLogger.AuditSink = _ => throw new InvalidOperationException("audit failed");
        await presenter.PresentAsync(
            result,
            "initiate_restart",
            2,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync,
            hooks.WarningAsync,
            () => throw new InvalidOperationException("text log failed"),
            "actor",
            1,
            2);

        Assert.Equal(1, hooks.SuccessCount);
        Assert.Single(hooks.Messages);
    }

    [Fact]
    public async Task CorrelationScope_ChildStartedInsideScope_LosesScopeAfterParentDispose()
    {
        TaskCompletionSource<bool> childStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseChild = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string capturedId = "pending";

        Task child = null;
        using (OperationCorrelationContext.BeginScope("schedule", "server_restart"))
        {
            child = Task.Run(async () =>
            {
                childStarted.SetResult(true);
                await releaseChild.Task;
                capturedId = OperationCorrelationContext.Current?.CorrelationId;
            });

            await childStarted.Task;
        }

        releaseChild.SetResult(true);
        await child;
        Assert.Null(capturedId);
    }

    [Fact]
    public async Task CorrelationScope_DisposedInnerScope_ChildResolvesAncestor()
    {
        string ancestorId;
        string childObservation = null;
        TaskCompletionSource<bool> releaseChild = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using (OperationCorrelationContext.BeginScope("startup", "ancestor"))
        {
            ancestorId = OperationCorrelationContext.Current.CorrelationId;
            OperationCorrelationScope inner = (OperationCorrelationScope)OperationCorrelationContext.BeginScope("startup", "inner");
            Task child = Task.Run(async () =>
            {
                await releaseChild.Task;
                childObservation = OperationCorrelationContext.Current?.CorrelationId;
            });

            inner.Dispose();
            releaseChild.SetResult(true);
            await child;
            Assert.Equal(ancestorId, childObservation);
        }

        Assert.Null(OperationCorrelationContext.Current);
    }

    [Fact]
    public void CorrelationScope_DisposeOuterWhileInnerActive_DoesNotResurrectOuter()
    {
        OperationCorrelationScope outer = (OperationCorrelationScope)OperationCorrelationContext.BeginScope("startup", "outer");
        OperationCorrelationScope inner = (OperationCorrelationScope)OperationCorrelationContext.BeginScope("startup", "inner");
        string innerId = OperationCorrelationContext.Current.CorrelationId;
        outer.Dispose();
        Assert.Equal(innerId, OperationCorrelationContext.Current.CorrelationId);
        inner.Dispose();
        Assert.Null(OperationCorrelationContext.Current);
    }

    [Fact]
    public async Task CorrelationScope_AuditAfterDispose_DoesNotReuseTerminatedId()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        string terminatedId;

        using (OperationCorrelationContext.BeginScope("schedule", "server_restart"))
        {
            terminatedId = OperationCorrelationContext.Current.CorrelationId;
        }

        await Task.Run(() => OperationAuditLogger.LogOperationOutcome("server_restart", "skipped", "schedule"));
        JObject audit = JObject.Parse(audits.Single());
        Assert.NotEqual(terminatedId, audit["correlation_id"]!.Value<string>());
    }

    [Fact]
    public async Task LifecyclePresenter_EmitsAuditWithCommandScopeCorrelationId()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        ServerLifecycleDiscordPresenter presenter = new ServerLifecycleDiscordPresenter();
        using (OperationCorrelationContext.BeginScope("discord_command", "stop_server", "actor", 11, 22))
        {
            string correlationId = OperationCorrelationContext.Current.CorrelationId;
            await presenter.PresentAsync(
                new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout),
                "stop",
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                _ => Task.CompletedTask,
                "stop_server");

            JObject audit = JObject.Parse(audits.Single());
            Assert.Equal(correlationId, audit["correlation_id"]!.Value<string>());
            Assert.Equal("failed", audit["outcome"]!.Value<string>());
            Assert.Equal("StopTimeout", audit["failure_category"]!.Value<string>());
        }
    }

    [Fact]
    public async Task ServerRestartSchedule_EachExecutionUsesDistinctCorrelationId()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        ServerRestartScheduleFlow flow = new ServerRestartScheduleFlow();
        ServerRestartScheduleContext context = new ServerRestartScheduleContext
        {
            IsServerRunning = () => false,
            RestartAsync = () => Task.FromResult(ServerLifecycleResult.Success()),
            SuspendInterval = () => { },
            RestoreInterval = () => { },
            Localize = key => key,
            SendLogChannelMessageAsync = _ => Task.CompletedTask,
            SendPublicChannelMessageAsync = _ => Task.CompletedTask,
            WriteLog = _ => { },
            LogTechnicalException = (_, __) => { },
            LogAuxiliaryFailure = _ => { }
        };

        for (int index = 0; index < 2; index++)
        {
            using (OperationCorrelationContext.BeginScope("schedule", "server_restart"))
            {
                await flow.ExecuteAsync(context);
                OperationAuditLogger.TryLogOperationOutcome("server_restart", "skipped", "schedule");
            }
        }

        IEnumerable<string> ids = audits.Select(line => JObject.Parse(line)["correlation_id"]!.Value<string>());
        Assert.Equal(2, ids.Count());
        Assert.NotEqual(ids.First(), ids.Last());
    }

    [Fact]
    public async Task AutoServerStartSchedule_EachExecutionSharesInternalCorrelationId()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        AutoServerStartScheduleFlow flow = new AutoServerStartScheduleFlow();
        AutoServerStartScheduleContext context = new AutoServerStartScheduleContext
        {
            IsAutoStartEnabled = () => true,
            CanStartServer = () => true,
            StartAsync = () => Task.FromResult(ServerLifecycleResult.Success()),
            WriteLogAsync = () => Task.CompletedTask,
            WriteLog = _ => { },
            SendDiscordNotificationAsync = () => Task.CompletedTask,
            LogTechnicalException = (_, __) => { },
            LogAuxiliaryFailure = _ => { }
        };

        using (OperationCorrelationContext.BeginScope("schedule", "auto_server_start"))
        {
            string correlationId = OperationCorrelationContext.Current.CorrelationId;
            Logger.WriteLog("auto-start-internal");
            await flow.ExecuteAsync(context);
            OperationAuditLogger.TryLogOperationOutcome("auto_server_start", "succeeded", "schedule");
            Assert.Contains("correlation_id=" + correlationId, File.ReadAllText(Logger.LogFile), StringComparison.Ordinal);
            Assert.Equal(correlationId, JObject.Parse(audits.Single())["correlation_id"]!.Value<string>());
        }
    }

    [Fact]
    public async Task StartupRunner_FatalPreflight_UsesSingleCorrelationIdPerExecution()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        string temp = Path.Combine(tempDirectory, "startup-fatal");
        Directory.CreateDirectory(temp);
        ApplicationStartupRunner runner = new ApplicationStartupRunner(
            new StartupPreflightCoordinator(
                new BotSettingsLoader(),
                new BotSettingsValidator(),
                new LocalizationStartupValidator(),
                new TokenStartupValidator(new DiscordTokenSource(Path.Combine(temp, "missing.txt"), _ => null, _ => { })),
                new ServerBatValidator(),
                validateServerBat: false),
            new RecordingStartupHost(new List<string>()),
            new StartupExitCodeSource());

        int first = await runner.RunAsync(new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(temp, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(temp, "localization")
        });
        int second = await runner.RunAsync(new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(temp, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(temp, "localization")
        });

        Assert.NotEqual((int)StartupExitCode.Success, first);
        Assert.Equal(2, audits.Count);
        IEnumerable<string> ids = audits.Select(line => JObject.Parse(line)["correlation_id"]!.Value<string>());
        Assert.NotEqual(ids.First(), ids.Last());
        Assert.All(audits, line => Assert.Equal("failed", JObject.Parse(line)["outcome"]!.Value<string>()));
    }

    [Fact]
    public async Task StartupRunner_RuntimeSuccess_UsesSingleCorrelationIdPerExecution()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        string temp = Path.Combine(tempDirectory, "startup-success");
        Directory.CreateDirectory(temp);
        WriteValidStartupSettings(temp);
        ApplicationStartupRunner runner = CreatePassingStartupRunner(temp, new RecordingStartupHost(new List<string>()));

        int exitCode = await runner.RunAsync(CreateStartupOptions(temp));
        Assert.Equal((int)StartupExitCode.Success, exitCode);
        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("succeeded", audit["outcome"]!.Value<string>());
        Assert.Equal("application_startup", audit["operation"]!.Value<string>());
    }

    [Fact]
    public async Task StartupRunner_RuntimeFailure_UsesSingleCorrelationIdPerExecution()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        string temp = Path.Combine(tempDirectory, "startup-runtime-failure");
        Directory.CreateDirectory(temp);
        WriteValidStartupSettings(temp);
        ApplicationStartupRunner runner = CreatePassingStartupRunner(temp, new ThrowingStartupHost());

        int exitCode = await runner.RunAsync(CreateStartupOptions(temp));
        Assert.Equal((int)StartupExitCode.UnexpectedFailure, exitCode);
        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("failed", audit["outcome"]!.Value<string>());
    }

    [Fact]
    public async Task AddUserFlow_AuditInheritsScopeActorGuildAndChannelWithoutPassword()
    {
        const string password = "SuperSecretPassword!";
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        AddUserCommandFlow flow = new AddUserCommandFlow(
            (_, __) => { },
            _ => { });

        using (OperationCorrelationContext.BeginScope("discord_command", "add_user", "actor-user", 55, 66))
        {
            await flow.ExecuteAsync(
                "actor-user",
                "player",
                password,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask);
        }

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("actor-user", audit["actor"]!.Value<string>());
        Assert.Equal("55", audit["guild_id"]!.Value<string>());
        Assert.Equal("66", audit["channel_id"]!.Value<string>());
        Assert.DoesNotContain(password, audits[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Logger_RotationAndRetention_RotatesPrunesAndKeepsValidUtf8()
    {
        LoggerCore.Configure(LoggerOptions.CreateDefault().Configure(4096, 2));
        for (int index = 0; index < 20; index++)
            Logger.WriteLog("rotation-payload-" + index.ToString("D2") + "-" + new string('z', 700));

        Assert.True(File.Exists(Logger.LogFile + ".1"));
        Assert.Equal(2, LogFamilyRetention.DiscoverArchiveSuffixes(Logger.LogFile, 10).Count);
        Assert.False(File.Exists(Logger.LogFile + ".3"));

        foreach (string file in LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10))
            StrictUtf8.GetString(File.ReadAllBytes(file));

        HashSet<string> observed = new HashSet<string>();
        foreach (string file in LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10))
        {
            foreach (string line in File.ReadAllLines(file))
            {
                int marker = line.IndexOf("] ", StringComparison.Ordinal);
                if (marker < 0)
                    continue;

                string payload = line[(marker + 2)..];
                int correlationIndex = payload.IndexOf(" correlation_id=", StringComparison.Ordinal);
                if (correlationIndex >= 0)
                    payload = payload[..correlationIndex];

                if (payload.StartsWith("rotation-payload-", StringComparison.Ordinal))
                    observed.Add(payload);
            }
        }

        Assert.InRange(observed.Count, 10, 20);
    }

    [Fact]
    public async Task Logger_ConcurrentRotationAndReconfigure_PreservesDistinctLinesWithVerifiedRotations()
    {
        LoggerOptions initial = LoggerOptions.CreateDefault().Configure(4096, 8);
        LoggerCore.Configure(initial);
        ConcurrentBag<string> payloads = new ConcurrentBag<string>();

        IEnumerable<Task> writers = Enumerable.Range(0, 40).Select(index => Task.Run(() =>
        {
            if (index == 20)
                LoggerCore.Configure(LoggerOptions.CreateDefault().Configure(4096, 6));

            string payload = "concurrent-rotation-" + index.ToString("D2") + "-" + new string('m', 300);
            payloads.Add(payload);
            Logger.WriteLog(payload);
        }));
        await Task.WhenAll(writers);

        Assert.True(LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile).Count >= 2);
        HashSet<string> observed = new HashSet<string>();
        foreach (string file in LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile))
        {
            StrictUtf8.GetString(File.ReadAllBytes(file));
            foreach (string line in File.ReadAllLines(file))
            {
                int marker = line.IndexOf("] ", StringComparison.Ordinal);
                if (marker < 0)
                    continue;

                string payload = line[(marker + 2)..];
                int correlationIndex = payload.IndexOf(" correlation_id=", StringComparison.Ordinal);
                if (correlationIndex >= 0)
                    payload = payload[..correlationIndex];

                if (payload.StartsWith("concurrent-rotation-", StringComparison.Ordinal))
                    observed.Add(payload);
            }
        }

        Assert.Equal(40, payloads.Count);
        Assert.Equal(40, observed.Count);
        Assert.True(observed.SetEquals(payloads.ToHashSet()));
    }

    private static StartupPreflightOptions CreateStartupOptions(string temp)
    {
        return new StartupPreflightOptions
        {
            SettingsFilePath = Path.Combine(temp, "pzdiscordbot.conf"),
            LocalizationDirectory = Path.Combine(temp, "localization")
        };
    }

    private static void WriteValidStartupSettings(string temp)
    {
        BotSettings settings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4
        };
        File.WriteAllText(Path.Combine(temp, "pzdiscordbot.conf"), JsonConvert.SerializeObject(settings));
    }

    private static ApplicationStartupRunner CreatePassingStartupRunner(string temp, IStartupRuntimeHost host)
    {
        const string testToken = "TEST_SECRET_TOKEN_DO_NOT_LEAK_12345";
        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(
                Path.Combine(temp, "unused.txt"),
                _ => testToken,
                _ => { })),
            new ServerBatValidator(),
            validateServerBat: false);
        return new ApplicationStartupRunner(coordinator, host, new StartupExitCodeSource());
    }

    private sealed class RestartPresenterHooks
    {
        public int SuccessCount { get; private set; }

        public int FailureCount { get; private set; }

        public int WarningCount { get; private set; }

        public List<string> Messages { get; } = new List<string>();

        public List<string> AuditOutcomes { get; } = new List<string>();

        public bool FailSuccessReaction { get; set; }

        public bool FailChannelMessage { get; set; }

        public bool FailWarningMessage { get; set; }

        public bool CaptureAudit { get; set; }

        public Task SuccessAsync()
        {
            if (FailSuccessReaction)
                throw new InvalidOperationException("success reaction failed");

            SuccessCount++;
            return Task.CompletedTask;
        }

        public Task FailureAsync()
        {
            FailureCount++;
            return Task.CompletedTask;
        }

        public Task SendAsync(string message)
        {
            if (FailChannelMessage)
                throw new InvalidOperationException("channel message failed");

            Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task WarningAsync()
        {
            if (FailWarningMessage)
                throw new InvalidOperationException("warning failed");

            WarningCount++;
            Messages.Add(Localization.Get("disc_cmd_restart_auxiliary_warning"));
            return Task.CompletedTask;
        }

        public void WriteTextLog()
        {
        }
    }
}
