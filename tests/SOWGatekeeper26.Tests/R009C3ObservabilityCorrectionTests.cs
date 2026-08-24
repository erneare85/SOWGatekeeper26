using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Settings;
using Xunit;

public class R009C3ObservabilityCorrectionTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;
    private readonly BotSettings originalBotSettings;
    private readonly bool originalAbortNextTimedRestart;

    public R009C3ObservabilityCorrectionTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-r009c3-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalLogFile = Logger.LogFile;
        originalAuditSink = OperationAuditLogger.AuditSink;
        originalBotSettings = Application.BotSettings;
        originalAbortNextTimedRestart = ServerUtility.AbortNextTimedServerRestart;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");
        LoggerCore.ResetForTests();
        OperationAuditLogger.AuditSink = null;
        ScheduleObservabilityHooks.Reset();
    }

    public void Dispose()
    {
        Logger.LogFile = originalLogFile;
        OperationAuditLogger.AuditSink = originalAuditSink;
        Application.BotSettings = originalBotSettings;
        ServerUtility.AbortNextTimedServerRestart = originalAbortNextTimedRestart;
        ScheduleObservabilityHooks.Reset();
        LoggerCore.ResetForTests();
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    private static UTF8Encoding StrictUtf8 => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public void Retention_ReconfigureLowerLimit_PrunesLegacyArchivesOnRotation()
    {
        string logDirectory = Path.GetDirectoryName(Logger.LogFile);
        string decoySamePrefix = Path.Combine(logDirectory, "pzbot.log.backup");
        string decoyOtherFamily = Path.Combine(logDirectory, "other.log.7");
        File.WriteAllText(decoySamePrefix, "decoy-backup");
        File.WriteAllText(decoyOtherFamily, "decoy-other-family");

        LoggerCore.Configure(LoggerOptions.CreateDefault().Configure(4096, 8));
        for (int index = 0; index < 56; index++)
            Logger.WriteLog("retention-" + index.ToString("D2") + "-" + new string('r', 650));

        IReadOnlyList<int> suffixesBefore = LogFamilyRetention.DiscoverArchiveSuffixes(Logger.LogFile, 20);
        Assert.Contains(8, suffixesBefore);

        LoggerCore.Configure(LoggerOptions.CreateDefault().Configure(4096, 3));
        Logger.WriteLog("retention-trigger-" + new string('t', 3600));

        IReadOnlyList<int> suffixesAfter = LogFamilyRetention.DiscoverArchiveSuffixes(Logger.LogFile, 20);
        Assert.Equal(new[] { 1, 2, 3 }, suffixesAfter);
        Assert.False(File.Exists(Logger.LogFile + ".4"));
        Assert.False(File.Exists(Logger.LogFile + ".8"));
        Assert.True(File.Exists(decoySamePrefix));
        Assert.True(File.Exists(decoyOtherFamily));

        foreach (string file in LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 20))
            StrictUtf8.GetString(File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    public void Utf8_InvalidNearLimit_IsSanitizedThenTruncated(int invalidLength)
    {
        byte[] invalid = new byte[invalidLength];
        for (int index = 0; index < invalid.Length; index++)
            invalid[index] = 0xFF;

        byte[] result = LoggerCore.EnforceOversizedPolicy(invalid, 128, StrictUtf8);
        Assert.True(result.LongLength <= 128);
        StrictUtf8.GetString(result);
        if (Utf8LogTruncation.SanitizeUtf8Bytes(invalid).LongLength > 128)
            Assert.Contains("[TRUNCATED: record exceeded max log size]", StrictUtf8.GetString(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Utf8_ConsecutiveInvalidBytes_StayWithinMaxAfterExpansion()
    {
        byte[] invalid = new byte[] { 0xC0, 0xC1, 0xF5, 0xFF, 0xFE };
        byte[] expanded = Utf8LogTruncation.SanitizeUtf8Bytes(invalid);
        Assert.True(expanded.Length > invalid.Length);

        byte[] result = LoggerCore.EnforceOversizedPolicy(invalid, expanded.Length, StrictUtf8);
        Assert.True(result.LongLength <= expanded.Length);
        StrictUtf8.GetString(result);
    }

    [Fact]
    public void ExceptionFormatter_SurrogateAtBoundary_ProducesValidUtf8Log()
    {
        string emoji = "\U0001F600";
        string deepInner = new string('x', 7900) + emoji + emoji;
        Exception inner = new Exception("inner-" + deepInner, new Exception("nested-secret"));
        Exception outer = new Exception("outer-" + new string('y', 100), inner);

        Logger.LogException(outer, "context");

        string content = File.ReadAllText(Logger.LogFile);
        StrictUtf8.GetString(File.ReadAllBytes(Logger.LogFile));
        Assert.Contains("---------------", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\uD800", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Logger_ExceptionFollowedByTextLine_AreSeparateRecords()
    {
        Logger.LogException(new Exception("first-block"), "context");
        Logger.WriteLog("second-line-marker");

        string[] lines = File.ReadAllLines(Logger.LogFile);
        Assert.Contains(lines, line => line.Contains("second-line-marker", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("---------------", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("---------------second-line-marker", StringComparison.Ordinal));
    }

    [Fact]
    public void Logger_JsonAuditFollowedByException_AreSeparateRecords()
    {
        OperationAuditLogger.AuditSink = null;
        OperationAuditLogger.LogOperationOutcome("server_cmd", "succeeded", "discord_command", freeTextLength: 4);
        Logger.LogException(new Exception("audit-next"), "context");

        string[] lines = File.ReadAllLines(Logger.LogFile);
        Assert.StartsWith("{", lines[0].TrimStart());
        JObject.Parse(lines[0]);
        Assert.DoesNotContain(lines[0], "---------------", StringComparison.Ordinal);
        Assert.Contains(lines, line => line.Contains("---------------", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("\"outcome\"") && line.Contains("---------------", StringComparison.Ordinal));
    }

    [Fact]
    public void Logger_OversizedFollowedByMinimalRecord_DoNotShareLine()
    {
        LoggerCore.ConfigureSnapshot(LoggerRuntimeSnapshot.CreateDefault().WithRotation(4096, 2));
        Logger.WriteLog(new string('o', 5000));
        Logger.WriteLog("x");

        List<string> allLines = LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10)
            .SelectMany(File.ReadAllLines)
            .ToList();
        Assert.Contains(allLines, line => line.Contains("[TRUNCATED: record exceeded max log size]", StringComparison.Ordinal));
        Assert.Contains(allLines, line => line.Contains("] x", StringComparison.Ordinal));
        Assert.DoesNotContain(allLines, line =>
            line.Contains("[TRUNCATED: record exceeded max log size]", StringComparison.Ordinal)
            && line.Contains("] x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PzPresenter_ServerCmdWriteFailure_RedactsCommandTextFromLogs()
    {
        const string secretCommand = "server_cmd_secret_payload_value";
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        PzServerCommandPresenter presenter = new PzServerCommandPresenter();
        Exception technical = new Exception(
            "write failed with " + secretCommand,
            new Exception("inner " + secretCommand) { Source = secretCommand });

        await presenter.PresentAsync(
            new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, technical),
            "server_cmd",
            "actor",
            1,
            2,
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            message => Task.CompletedTask,
            freeTextLength: secretCommand.Length,
            knownSecrets: PzCommandSensitiveData.CollectKnownSecrets(secretCommand));

        for (int index = 0; index < 4; index++)
            Logger.WriteLog(new string('r', 900) + index);

        string allContent = string.Concat(LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10).Select(File.ReadAllText));
        Assert.DoesNotContain(secretCommand, allContent, StringComparison.Ordinal);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, allContent, StringComparison.Ordinal);

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal(secretCommand.Length, audit["free_text_length"]!.Value<int>());
        Assert.DoesNotContain(secretCommand, audits[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PzPresenter_ServerMsgWriteFailure_RedactsMessageFromLogsAndDiscord()
    {
        const string secretMessage = "broadcast_secret_message_value";
        List<string> audits = new List<string>();
        List<string> discordMessages = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        PzServerCommandPresenter presenter = new PzServerCommandPresenter();
        Exception technical = new Exception(secretMessage, new Exception(secretMessage));

        await presenter.PresentAsync(
            new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, technical),
            "server_msg",
            "actor",
            1,
            2,
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            message =>
            {
                discordMessages.Add(message);
                return Task.CompletedTask;
            },
            knownSecrets: PzCommandSensitiveData.CollectKnownSecrets(secretMessage));

        string content = File.ReadAllText(Logger.LogFile);
        Assert.DoesNotContain(secretMessage, content, StringComparison.Ordinal);
        Assert.DoesNotContain(secretMessage, string.Join('\n', discordMessages), StringComparison.Ordinal);
        Assert.Equal(Localization.Get("disc_cmd_pz_write_failed"), discordMessages.Single());
    }

    [Fact]
    public async Task ManualRestartPrecondition_InvalidMinutes_EmitsAuditAndIndependentAuxiliaries()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks();
        ManualRestartPreconditionPresenter presenter = new ManualRestartPreconditionPresenter();
        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());

        await presenter.PresentAsync(
            "initiate_restart",
            "invalid_input",
            "disc_cmd_initiate_restart_warn_min",
            hooks.FailureAsync,
            hooks.SendAsync,
            "actor",
            11,
            22);

        Assert.Single(hooks.AuditOutcomes);
        Assert.Equal("invalid_input", hooks.AuditOutcomes[0]);
        Assert.Single(hooks.Messages);
    }

    [Fact]
    public async Task ManualRestartPrecondition_ServerNotRunning_ReactionFailureStillAttemptsMessageAndAudit()
    {
        RestartPresenterHooks hooks = new RestartPresenterHooks { FailFailureReaction = true };
        ManualRestartPreconditionPresenter presenter = new ManualRestartPreconditionPresenter();
        OperationAuditLogger.AuditSink = line => hooks.AuditOutcomes.Add(JObject.Parse(line)["outcome"]!.Value<string>());

        await presenter.PresentAsync(
            "abort_restart",
            "server_not_running",
            "warn_server_not_running",
            hooks.FailureAsync,
            hooks.SendAsync,
            "actor",
            11,
            22);

        Assert.Single(hooks.AuditOutcomes);
        Assert.Equal("server_not_running", hooks.AuditOutcomes[0]);
        Assert.Single(hooks.Messages);
    }

    [Fact]
    public async Task Schedules_ServerRestartEntrypoint_CreatesScopeAndFinalAudit()
    {
        List<string> audits = new List<string>();
        List<string> internalLogs = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4,
            ServerScheduleSettings = new ServerScheduleSettings { ServerRestartScheduleType = "interval" }
        };
        ServerUtility.AbortNextTimedServerRestart = false;
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = context =>
        {
            context.WriteLog("internal-schedule-log");
            return Task.FromResult<ServerLifecycleResult>(null);
        };

        await Schedules.ServerRestart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("skipped", audit["outcome"]!.Value<string>());
        Assert.False(string.IsNullOrEmpty(audit["correlation_id"]!.Value<string>()));
        Assert.Contains("internal-schedule-log", File.ReadAllText(Logger.LogFile), StringComparison.Ordinal);
        Assert.Contains("correlation_id=" + audit["correlation_id"]!.Value<string>(), File.ReadAllText(Logger.LogFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schedules_ServerRestartEntrypoint_UsesDistinctCorrelationIdsPerInvocation()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4,
            ServerScheduleSettings = new ServerScheduleSettings { ServerRestartScheduleType = "interval" }
        };
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = _ => Task.FromResult<ServerLifecycleResult>(null);

        await Schedules.ServerRestart(new List<object>());
        await Schedules.ServerRestart(new List<object>());

        Assert.Equal(2, audits.Count);
        string first = JObject.Parse(audits[0])["correlation_id"]!.Value<string>();
        string second = JObject.Parse(audits[1])["correlation_id"]!.Value<string>();
        Assert.NotEqual(first, second);
    }

#if !DEBUG
    [Fact]
    public async Task Schedules_AutoServerStartEntrypoint_EmitsFinalAuditInReleaseBuild()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4,
            BotFeatureSettings = new BotFeatureSettings { AutoServerStart = true }
        };
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = _ => Task.FromResult<ServerLifecycleResult>(ServerLifecycleResult.Success());

        await Schedules.AutoServerStart(new List<object>());

        Assert.Single(audits);
    }
#else
    [Fact]
    public async Task Schedules_AutoServerStartEntrypoint_DoesNotEmitFlowAuditInDebugBuild()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4,
            BotFeatureSettings = new BotFeatureSettings { AutoServerStart = true }
        };
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = _ => Task.FromResult<ServerLifecycleResult>(ServerLifecycleResult.Success());

        await Schedules.AutoServerStart(new List<object>());

        Assert.Empty(audits);
    }
#endif

    private sealed class RestartPresenterHooks
    {
        public List<string> Messages { get; } = new List<string>();

        public List<string> AuditOutcomes { get; } = new List<string>();

        public bool FailFailureReaction { get; set; }

        public Task FailureAsync()
        {
            if (FailFailureReaction)
                throw new InvalidOperationException("failure reaction failed");

            return Task.CompletedTask;
        }

        public Task SendAsync(string message)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
