using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Settings;
using Xunit;

public class R009C4ObservabilityCorrectionTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;
    private readonly BotSettings originalBotSettings;
    private readonly bool originalAbortNextTimedRestart;

    public R009C4ObservabilityCorrectionTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-r009c4-tests", Guid.NewGuid().ToString("N"));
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
    public void Logger_ExactMaxTruncatedRecordThenMinimalRecord_KeepsAllFilesWithinMaxAndSeparated()
    {
        const long maxBytes = 4096;
        LoggerCore.ConfigureSnapshot(LoggerRuntimeSnapshot.CreateDefault().WithRotation(maxBytes, 3));
        Logger.WriteLog(new string('o', 5000));

        byte[] firstBytes = File.ReadAllBytes(Logger.LogFile);
        Assert.Equal(maxBytes, firstBytes.LongLength);
        Assert.NotEqual((byte)'\n', firstBytes[firstBytes.Length - 1]);
        Assert.Contains("[TRUNCATED: record exceeded max log size]", StrictUtf8.GetString(firstBytes), StringComparison.Ordinal);

        Logger.WriteLog("minimal-marker");

        AssertAllFamilyFilesWithinMax(maxBytes);
        List<string> allLines = LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10)
            .SelectMany(File.ReadAllLines)
            .ToList();
        Assert.Contains(allLines, line => line.Contains("[TRUNCATED: record exceeded max log size]", StringComparison.Ordinal));
        Assert.Contains(allLines, line => line.Contains("minimal-marker", StringComparison.Ordinal));
        Assert.DoesNotContain(allLines, line =>
            line.Contains("[TRUNCATED: record exceeded max log size]", StringComparison.Ordinal)
            && line.Contains("minimal-marker", StringComparison.Ordinal));

        string archivePath = Logger.LogFile + ".1";
        Assert.True(File.Exists(archivePath));
        Assert.Equal(maxBytes, new FileInfo(archivePath).Length);
    }

    [Fact]
    public void Logger_OneByteFreeWithoutNewline_RotatesBeforeSeparatorWhenNewlineDoesNotFit()
    {
        const long maxBytes = 4096;
        LoggerCore.ConfigureSnapshot(LoggerRuntimeSnapshot.CreateDefault().WithRotation(maxBytes, 3));
        UTF8Encoding encoding = (UTF8Encoding)LoggerCore.Snapshot.Encoding;
        int newlineBytes = encoding.GetByteCount(Environment.NewLine);

        byte[] nearlyFull = new byte[maxBytes - 1];
        for (int index = 0; index < nearlyFull.Length; index++)
            nearlyFull[index] = (byte)'a';

        LoggerCore.AppendBytesForTests(Logger.LogFile, nearlyFull);
        Assert.Equal(maxBytes - 1, new FileInfo(Logger.LogFile).Length);

        Logger.WriteLog("edge-marker");

        AssertAllFamilyFilesWithinMax(maxBytes);
        List<string> allLines = LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 10)
            .SelectMany(File.ReadAllLines)
            .ToList();
        Assert.Contains(allLines, line => line.Contains("edge-marker", StringComparison.Ordinal));
        Assert.DoesNotContain(allLines, line => line.Trim() == "a" && line.Contains("edge-marker", StringComparison.Ordinal));

        if (newlineBytes > 1)
        {
            Assert.True(File.Exists(Logger.LogFile + ".1"));
            Assert.Equal(maxBytes - 1, new FileInfo(Logger.LogFile + ".1").Length);
            Assert.Contains("edge-marker", File.ReadAllText(Logger.LogFile), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Schedules_ServerRestart_SkippedViaAbortPath_EmitsSingleAuditWithoutFlow()
    {
        List<string> audits = new List<string>();
        bool flowExecuted = false;
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings(restartScheduleType: "time");
        ServerUtility.AbortNextTimedServerRestart = true;
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = _ =>
        {
            flowExecuted = true;
            return Task.FromResult<ServerLifecycleResult>(null);
        };

        await Schedules.ServerRestart(new List<object>());

        Assert.False(flowExecuted);
        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("server_restart", audit["operation"]!.Value<string>());
        Assert.Equal("skipped", audit["outcome"]!.Value<string>());
        Assert.Equal("schedule", audit["source"]!.Value<string>());
        Assert.False(audit.ContainsKey("failure_category"));
    }

    [Fact]
    public async Task Schedules_ServerRestart_SkippedViaNullResult_EmitsSingleAuditWithCorrelationLog()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "restart-skipped-internal";
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult<ServerLifecycleResult>(null);
        };

        await Schedules.ServerRestart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("skipped", audit["outcome"]!.Value<string>());
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_ServerRestart_Succeeded_EmitsSingleAuditWithCorrelationLog()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "restart-success-internal";
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult(ServerLifecycleResult.Success());
        };

        await Schedules.ServerRestart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("succeeded", audit["outcome"]!.Value<string>());
        Assert.False(audit.ContainsKey("failure_category"));
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_ServerRestart_Failed_EmitsSingleAuditWithFailureCategory()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "restart-failed-internal";
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult(new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout));
        };

        await Schedules.ServerRestart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("failed", audit["outcome"]!.Value<string>());
        Assert.Equal("StopTimeout", audit["failure_category"]!.Value<string>());
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_ServerRestart_DistinctInvocations_UseDistinctCorrelationIds()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        ScheduleObservabilityHooks.ServerRestartExecuteOverride = context =>
        {
            context.WriteLog("restart-distinct-" + audits.Count);
            return Task.FromResult(ServerLifecycleResult.Success());
        };

        await Schedules.ServerRestart(new List<object>());
        await Schedules.ServerRestart(new List<object>());

        Assert.Equal(2, audits.Count);
        string first = JObject.Parse(audits[0])["correlation_id"]!.Value<string>();
        string second = JObject.Parse(audits[1])["correlation_id"]!.Value<string>();
        Assert.NotEqual(first, second);
    }

#if !DEBUG
    [Fact]
    public async Task Schedules_AutoServerStart_Skipped_EmitsSingleAuditWithCorrelationLog()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "autostart-skipped-internal";
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult<ServerLifecycleResult>(null);
        };

        await Schedules.AutoServerStart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("auto_server_start", audit["operation"]!.Value<string>());
        Assert.Equal("skipped", audit["outcome"]!.Value<string>());
        Assert.Equal("schedule", audit["source"]!.Value<string>());
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_AutoServerStart_Succeeded_EmitsSingleAuditWithCorrelationLog()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "autostart-success-internal";
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult(ServerLifecycleResult.Success());
        };

        await Schedules.AutoServerStart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("succeeded", audit["outcome"]!.Value<string>());
        Assert.False(audit.ContainsKey("failure_category"));
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_AutoServerStart_Failed_EmitsSingleAuditWithFailureCategory()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        const string marker = "autostart-failed-internal";
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = context =>
        {
            context.WriteLog(marker);
            return Task.FromResult(new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed));
        };

        await Schedules.AutoServerStart(new List<object>());

        JObject audit = JObject.Parse(audits.Single());
        Assert.Equal("failed", audit["outcome"]!.Value<string>());
        Assert.Equal("StartFailed", audit["failure_category"]!.Value<string>());
        AssertCorrelationMatchesInternalLog(audit, marker);
    }

    [Fact]
    public async Task Schedules_AutoServerStart_DistinctInvocations_UseDistinctCorrelationIds()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = context =>
        {
            context.WriteLog("autostart-distinct-" + audits.Count);
            return Task.FromResult(ServerLifecycleResult.Success());
        };

        await Schedules.AutoServerStart(new List<object>());
        await Schedules.AutoServerStart(new List<object>());

        Assert.Equal(2, audits.Count);
        string first = JObject.Parse(audits[0])["correlation_id"]!.Value<string>();
        string second = JObject.Parse(audits[1])["correlation_id"]!.Value<string>();
        Assert.NotEqual(first, second);
    }
#else
    [Fact]
    public async Task Schedules_AutoServerStart_DebugBuild_DoesNotExecuteFlowOrEmitAudit()
    {
        List<string> audits = new List<string>();
        bool flowExecuted = false;
        OperationAuditLogger.AuditSink = audits.Add;
        Application.BotSettings = CreateScheduleSettings();
        ScheduleObservabilityHooks.AutoServerStartExecuteOverride = _ =>
        {
            flowExecuted = true;
            return Task.FromResult(ServerLifecycleResult.Success());
        };

        await Schedules.AutoServerStart(new List<object>());

        Assert.False(flowExecuted);
        Assert.Empty(audits);
    }
#endif

    private static BotSettings CreateScheduleSettings(string restartScheduleType = "interval")
    {
        return new BotSettings
        {
            GuildId = 1,
            CommandChannelId = 2,
            LogChannelId = 3,
            PublicChannelId = 4,
            ServerScheduleSettings = new ServerScheduleSettings { ServerRestartScheduleType = restartScheduleType },
            BotFeatureSettings = new BotFeatureSettings { AutoServerStart = true }
        };
    }

    private static void AssertCorrelationMatchesInternalLog(JObject audit, string internalMarker)
    {
        string correlationId = audit["correlation_id"]!.Value<string>();
        Assert.False(string.IsNullOrEmpty(correlationId));
        string log = File.ReadAllText(Logger.LogFile);
        Assert.Contains(internalMarker, log, StringComparison.Ordinal);
        Assert.Contains("correlation_id=" + correlationId, log, StringComparison.Ordinal);
    }

    private static void AssertAllFamilyFilesWithinMax(long maxBytes)
    {
        foreach (string file in LoggerCore.DiscoverLogFamilyFiles(Logger.LogFile, 20))
        {
            Assert.True(new FileInfo(file).Length <= maxBytes, file + " exceeded max bytes.");
            StrictUtf8.GetString(File.ReadAllBytes(file));
        }
    }
}
