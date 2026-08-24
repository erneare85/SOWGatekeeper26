using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

public class R009C1ObservabilityCorrectionTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;

    public R009C1ObservabilityCorrectionTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-r009c1-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalLogFile = Logger.LogFile;
        originalAuditSink = OperationAuditLogger.AuditSink;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");
        LoggerCore.ResetForTests();
        OperationAuditLogger.AuditSink = null;
        PzServerCommandWriter.Current = new PzServerCommandWriter();
    }

    public void Dispose()
    {
        Logger.LogFile = originalLogFile;
        OperationAuditLogger.AuditSink = originalAuditSink;
        LoggerCore.ResetForTests();
        PzServerCommandWriter.Current = new PzServerCommandWriter();
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    [Fact]
    public void PzWriter_ProviderThrow_ReturnsUnexpectedFailure()
    {
        PzServerCommandWriter writer = new PzServerCommandWriter(() => throw new InvalidOperationException("provider failed"));
        PzServerCommandResult result = writer.WriteFormattedCommand("pz.test", "save");
        Assert.Equal(PzServerCommandOutcome.UnexpectedFailure, result.Outcome);
        Assert.NotNull(result.TechnicalException);
    }

    [Fact]
    public void PzWriter_HasExitedInspectionThrow_ReturnsUnexpectedFailure()
    {
        Process disposedProcess = Process.GetCurrentProcess();
        disposedProcess.Dispose();
        PzServerCommandWriter writer = new PzServerCommandWriter(() => disposedProcess);
        PzServerCommandResult result = writer.WriteFormattedCommand("pz.test", "save");
        Assert.Equal(PzServerCommandOutcome.UnexpectedFailure, result.Outcome);
    }

    [Fact]
    public void PzWriter_WriteLineThrow_ReturnsWriteFailed()
    {
        PzServerCommandWriter writer = new PzServerCommandWriter(
            () => null,
            _ => throw new IOException("write failed"),
            () => { });
        PzServerCommandResult result = writer.WriteFormattedCommand("pz.test", "save");
        Assert.Equal(PzServerCommandOutcome.WriteFailed, result.Outcome);
    }

    [Fact]
    public void PzWriter_FlushThrow_ReturnsWriteFailed()
    {
        PzServerCommandWriter writer = new PzServerCommandWriter(
            () => null,
            _ => { },
            () => throw new IOException("flush failed"));
        PzServerCommandResult result = writer.WriteFormattedCommand("pz.test", "save");
        Assert.Equal(PzServerCommandOutcome.WriteFailed, result.Outcome);
    }

    [Fact]
    public void PzWriter_PartialInjection_ThrowsOnConstruction()
    {
        Assert.Throws<ArgumentException>(() => new PzServerCommandWriter(null, _ => { }, null));
        Assert.Throws<ArgumentException>(() => new PzServerCommandWriter(null, null, () => { }));
    }

    [Fact]
    public void PzWriter_RejectsControlCharactersDirectly()
    {
        PzServerCommandWriter writer = new PzServerCommandWriter(() => null, _ => { }, () => { });
        Assert.Equal(PzServerCommandOutcome.InvalidInput, writer.WriteFormattedCommand("pz.test", "a\rb").Outcome);
        Assert.Equal(PzServerCommandOutcome.InvalidInput, writer.WriteFormattedCommand("pz.test", "a\0b").Outcome);
    }

    [Fact]
    public void PzExecutor_DelegateThrow_ReturnsUnexpectedFailure()
    {
        PzServerCommandResult result = PzServerCommandExecutor.ExecuteSafely(() => throw new InvalidOperationException("delegate"));
        Assert.Equal(PzServerCommandOutcome.UnexpectedFailure, result.Outcome);
        Assert.NotNull(result.TechnicalException);
    }

    [Fact]
    public void Logger_OversizedRecord_PreservesValidUtf8AndMarker()
    {
        UTF8Encoding strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        LoggerCore.ConfigureSnapshot(LoggerRuntimeSnapshot.CreateDefault().WithRotation(4096, 2));

        string twoByte = "\u00E9";
        string threeByte = "\u20AC";
        string fourByte = "\U0001F600";
        string payload = new string('a', 80) + twoByte + threeByte + fourByte + new string('b', 80);
        byte[] bytes = strictUtf8.GetBytes(payload);
        byte[] truncated = LoggerCore.EnforceOversizedPolicy(bytes, 120, strictUtf8);

        Assert.True(truncated.Length <= 120);
        string decoded = strictUtf8.GetString(truncated);
        Assert.Contains("[TRUNCATED: record exceeded max log size]", decoded);
        Assert.DoesNotContain("\uFFFD", decoded);
    }

    [Fact]
    public void Logger_ExceptionStackTrace_IsSanitizedInActiveAndRotatedFiles()
    {
        const string secret = "StackTraceSecretValue!";
        LoggerOptions options = LoggerOptions.CreateDefault().Configure(4096, 2);
        LoggerCore.Configure(options);

        SecretStackTraceException exception = new SecretStackTraceException(
            "safe message",
            "at SecretMethod() in C:\\secrets\\" + secret + "\\trace.cs:line 10");
        Logger.LogException(exception, "context " + secret, secret);

        for (int rotation = 0; rotation < 6; rotation++)
            Logger.WriteLog(new string('r', 200) + rotation);

        string active = File.ReadAllText(Logger.LogFile);
        IEnumerable<string> rotated = LoggerCore.GetRotatedFiles(Logger.LogFile, options)
            .Select(File.ReadAllText);
        string allContent = active + string.Concat(rotated);

        Assert.DoesNotContain(secret, allContent);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, allContent);
        Assert.Contains("Stack trace:", allContent);
    }

    [Fact]
    public void OperationAuditLogger_ProducesValidJsonWithTypesAndTimestamp()
    {
        DateTimeOffset fixedClock = new DateTimeOffset(2026, 8, 24, 12, 30, 45, TimeSpan.FromHours(-3));
        LoggerCore.Configure(LoggerOptions.CreateDefault(), () => fixedClock);

        StringBuilder actor = new StringBuilder();
        actor.Append("actor\"\\");
        for (int control = 0; control <= 0x1F; control++)
            actor.Append((char)control);

        string json = OperationAuditLogger.BuildJsonLine(
            "corr-1",
            "discord_command",
            "server_cmd",
            "succeeded",
            "WriteFailed",
            actor.ToString(),
            123456789012345678UL,
            987654321098765432UL,
            42);

        JObject parsed = JObject.Parse(json);
        DateTimeOffset timestamp = parsed["timestamp"]!.ToObject<DateTimeOffset>();
        Assert.Equal(fixedClock, timestamp);
        Assert.Equal("corr-1", parsed["correlation_id"]!.Value<string>());
        Assert.Equal(JTokenType.Integer, parsed["free_text_length"]!.Type);
        Assert.Equal(42, parsed["free_text_length"]!.Value<int>());
        Assert.Equal("123456789012345678", parsed["guild_id"]!.Value<string>());
        Assert.Equal("987654321098765432", parsed["channel_id"]!.Value<string>());
        Assert.Contains("actor", parsed["actor"]!.Value<string>());
    }

    [Fact]
    public async Task CorrelationScope_DisposedParent_IsInactiveInChildTask()
    {
        string parentId;
        string childObservation = null;
        using (OperationCorrelationContext.BeginScope("discord_command", "parent"))
        {
            parentId = OperationCorrelationContext.Current.CorrelationId;
            Task child = Task.Run(async () =>
            {
                await Task.Delay(50);
                childObservation = OperationCorrelationContext.Current?.CorrelationId;
            });

            await child;
            Assert.Equal(parentId, childObservation);
        }

        await Task.Delay(20);
        Assert.Null(OperationCorrelationContext.Current);
    }

    [Fact]
    public async Task CorrelationScope_ChildStartedBeforeDispose_LosesScopeAfterParentDispose()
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
    public void CorrelationScope_OutOfOrderDispose_DoesNotResurrectOlderScope()
    {
        OperationCorrelationScope outer;
        OperationCorrelationScope inner;
        using (outer = (OperationCorrelationScope)OperationCorrelationContext.BeginScope("startup", "outer"))
        {
            inner = (OperationCorrelationScope)OperationCorrelationContext.BeginScope("startup", "inner");
            string innerId = OperationCorrelationContext.Current.CorrelationId;
            inner.Dispose();
            Assert.Equal(outer.CorrelationId, OperationCorrelationContext.Current.CorrelationId);
            Assert.NotEqual(innerId, OperationCorrelationContext.Current.CorrelationId);
        }

        Assert.Null(OperationCorrelationContext.Current);
    }

    [Fact]
    public async Task CorrelationScope_ConcurrentOperations_UseDistinctIds()
    {
        ConcurrentBag<string> ids = new ConcurrentBag<string>();
        IEnumerable<Task> tasks = Enumerable.Range(0, 30).Select(index => Task.Run(async () =>
        {
            using (OperationCorrelationContext.BeginScope("discord_command", "op-" + index))
            {
                ids.Add(OperationCorrelationContext.Current.CorrelationId);
                await Task.Delay(5);
                ids.Add(OperationCorrelationContext.Current.CorrelationId);
            }
        }));
        await Task.WhenAll(tasks);
        Assert.Equal(60, ids.Count);
        Assert.Equal(30, ids.Distinct().Count());
    }


    [Fact]
    public void OperationAuditLogger_ConsecutiveOperations_ReceiveDifferentCorrelationIds()
    {
        List<string> lines = new List<string>();
        OperationAuditLogger.AuditSink = lines.Add;

        using (OperationCorrelationContext.BeginScope("discord_command", "first"))
            OperationAuditLogger.LogOperationOutcome("first", "succeeded");

        using (OperationCorrelationContext.BeginScope("discord_command", "second"))
            OperationAuditLogger.LogOperationOutcome("second", "succeeded");

        Assert.Equal(2, lines.Count);
        JObject first = JObject.Parse(lines[0]);
        JObject second = JObject.Parse(lines[1]);
        Assert.NotEqual(first["correlation_id"]!.Value<string>(), second["correlation_id"]!.Value<string>());
    }

    private sealed class SecretStackTraceException : Exception
    {
        private readonly string customStackTrace;

        public SecretStackTraceException(string message, string customStackTrace)
            : base(message)
        {
            this.customStackTrace = customStackTrace;
        }

        public override string StackTrace => customStackTrace;
    }
}
